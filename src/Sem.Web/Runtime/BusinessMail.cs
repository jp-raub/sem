using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// 登録・解除メール（本人への連絡。WP25 PR⑩）の outbox。<c>BusinessNotifications</c>（<c>Id</c>＝<c>RegistrationOperation.Id</c> の1:1）を積む経路はここだけ。
/// 呼び出し側（<see cref="EventEntryService"/>／<see cref="EventReleaseService"/>）の BEGIN IMMEDIATE のトランザクション内で、操作記録と同じ <c>SaveChanges</c> に載せる（確定しなければ消える）。
/// 積むのは「実際に状態が変わった本人の登録（Register）・解除（Release）」だけ（冪等な再送・already・全件拒否・観覧の申込み／削除は積まない）。宛先は有効かつメール確認済みの本人だけ。
/// 宛先・イベント名・開催日時・解除理由・曲名とパートは Data Protection（<see cref="ProtectorPurpose"/>）で保護した <c>ProtectedPayload</c> にだけ置き、DB列・監査・ログへ平文で出さない。
/// 送信は <c>NotificationWorker</c>（<c>NotificationWorker.Mail.cs</c>）。
/// 管理者による代理登録（代理登録の設計書 PR③）は <c>Kind=Register</c> のまま、payload の <c>Op</c>（<see cref="ProxyRegister"/>）と <c>By</c>（操作した管理者の表示名。積込み時の値で固定）で文面を分岐する。
/// 管理者による代理の回答更新（PR④）は <c>Kind=Answers</c>（操作記録の Kind と同じ語。migration <c>AddProxyAnswersNotificationKind</c> で許可）・<c>Op</c>＝<see cref="ProxyAnswers"/>。回答更新の通知は代理だけで、本人の回答更新は積まない。
/// </summary>
public static class BusinessMailOutbox
{
    public const string ProtectorPurpose = "SEM.BusinessMail.v1", Register = "Register", Release = "Release", ProxyRegister = "ProxyRegister", Answers = "Answers", ProxyAnswers = "ProxyAnswers";

    /// <summary>1通に載せる曲の行の上限と、1行に並べるパートの上限。超えた分は件数を本文へ示す。曲名・パート名は <see cref="AuditDetailText.Name"/>（制御文字・改行を除き40字）。</summary>
    public const int SongLinesMax = 50, PartsPerLineMax = 10;

    /// <summary>保護して保存する素材。件名・本文は送信時に固定文言から組み立てる（<see cref="BusinessMailComposer"/>）。
    /// <c>By</c>・<c>Op</c>・<c>On</c> は後方互換の任意項目（無い＝本人の通常メール。無いときは保存もしない）。代理の種別は <c>Op</c>、操作した管理者の表示名は <c>By</c>（制御文字除去・40字）、操作の確定時刻は <c>On</c>（UTCのISO。いずれも積込み時の値で固定）。
    /// <c>Songs</c>（この操作で登録・解除した本人の枠を曲ごとに1行「曲名：パート、パート」。積込み時の値で固定）と <c>More</c>（上限で省略した曲数）も後方互換の任意項目（無い＝曲の節を出さない）。</summary>
    public sealed record Payload(int V, string To, string Title, string At, string Reason,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? By = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Op = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? On = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? Songs = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int More = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? SlotIds = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? Extra = null);

    /// <summary>集約（QNT32〜35）：同じイベント・同じ本人・同じグループ（本人／代理）の操作は、最後の操作から <see cref="AggregateWaitSeconds"/>（5分）たってから、最初の操作から最長 <see cref="AggregateCapSeconds"/>（10分）までに1通へまとめて送る。</summary>
    public const int AggregateWaitSeconds = 300, AggregateCapSeconds = 600;

    /// <summary>集約のグループ：代理（管理者による代理登録・代理の回答更新）か、本人（確定・解除。管理者による解除を含む）か。</summary>
    public static bool IsProxyGroup(string kind, Payload p) => kind == Answers || p.Op is ProxyRegister or ProxyAnswers;

    internal static long CreatedUnix(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeSeconds() : 0;

    /// <summary>
    /// 通知を1件、コンテキストへ追加する（保存は呼び出し側の <c>SaveChanges</c>）。宛先が無効・メール未確認・メールなしなら何も積まず false。
    /// <paramref name="proxyBy"/> を渡すと代理の通知（<see cref="Register"/> は <c>Op=ProxyRegister</c>、<see cref="Answers"/> は <c>Op=ProxyAnswers</c>。<c>By</c>＝その表示名）になる（<see cref="Register"/> の代理だけ、管理者が入力した理由の本文を <c>Reason</c> へ積む。回答更新は積まない）。
    /// <see cref="Answers"/> は代理の回答更新の通知だけで、<paramref name="proxyBy"/> が無ければ積まない（false）。
    /// <paramref name="slotIds"/> はこの操作で実際に登録・解除した本人の演奏枠（呼び出し側が選ぶ）。曲名・パート名を今の値で payload に固定する。
    /// </summary>
    public static async Task<bool> AddAsync(ApplicationDbContext db, IDataProtector protector, SessionEvent e, string kind, string operationId, string userId, string reason, DateTimeOffset now, CancellationToken ct, string? proxyBy = null, IReadOnlyCollection<string>? slotIds = null)
    {
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId && u.Enabled && u.EmailConfirmed && u.Email != null).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsControl)) return false;
        var op = proxyBy is null ? null : kind == Register ? ProxyRegister : kind == Answers ? ProxyAnswers : null;
        if (kind == Answers && op is null) return false; // 回答更新の通知は代理だけ
        var (songs, more) = await SongLinesAsync(db, e.Id, slotIds, ct);
        var payload = new Payload(1, email, Clean(e.Title), e.ScheduledDate, kind == Release || op == ProxyRegister ? reason : "", op is null ? null : AuditDetailText.Name(proxyBy, "管理者"), op, op is null ? null : ProfileQrService.Format(now), songs, more, slotIds is { Count: > 0 } ? slotIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : null);
        var due = await BusinessMailAggregation.ExtendGroupAsync(db, protector, e.Id, userId, IsProxyGroup(kind, payload), now.ToUnixTimeSeconds(), ct);
        db.BusinessNotifications.Add(new BusinessNotification
        {
            Id = operationId, EventId = e.Id, UserId = userId, Kind = kind, CreatedAt = ProfileQrService.Format(now), Due = due, Status = "Pending",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(payload))
        });
        return true;
    }

    // 曲ごとに1行。曲の順はタイムテーブル（曲のタイムパートの並び）、パートの順は列（パート定義の並び）。
    internal static async Task<(string[]? Lines, int More)> SongLinesAsync(ApplicationDbContext db, string eventId, IReadOnlyCollection<string>? slotIds, CancellationToken ct)
    {
        if (slotIds is null || slotIds.Count == 0) return (null, 0);
        var slots = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && slotIds.Contains(x.Id)).Select(x => new { x.SongId, x.PartDefinitionId }).ToListAsync(ct);
        var songIds = slots.Select(x => x.SongId).Distinct().ToArray();
        var titles = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && songIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Title, StringComparer.Ordinal, ct);
        var order = (await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null && x.Kind == "Song").OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.SongId).ToListAsync(ct))
            .Select((id, i) => (id, i)).Where(x => x.id is not null).ToDictionary(x => x.id!, x => x.i, StringComparer.Ordinal);
        var parts = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        var lines = slots.GroupBy(x => x.SongId, StringComparer.Ordinal).OrderBy(g => order.GetValueOrDefault(g.Key, int.MaxValue)).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var held = g.Select(x => x.PartDefinitionId).ToHashSet(StringComparer.Ordinal);
            var names = parts.Where(p => held.Contains(p.Id)).Select(p => AuditDetailText.Name(p.Name, "（名称なし）")).ToArray();
            var text = string.Join("、", names.Take(PartsPerLineMax));
            if (names.Length > PartsPerLineMax) text += "、ほか" + (names.Length - PartsPerLineMax).ToString(CultureInfo.InvariantCulture) + "件";
            return AuditDetailText.Name(titles.GetValueOrDefault(g.Key)) + "：" + text;
        }).ToArray();
        return (lines.Take(SongLinesMax).ToArray(), Math.Max(0, lines.Length - SongLinesMax));
    }

    /// <summary>件名へ入るため、制御文字（改行を含む）を空白へ置き換える。</summary>
    public static string Clean(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();

    /// <summary>復号。壊れている・形が違うときは null（内容は例外へ出さない）。</summary>
    public static Payload? Open(IDataProtector protector, string protectedPayload)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(protector.Unprotect(protectedPayload));
            // Op は無い（通常）か既知の代理の種別だけ。代理のときは By（表示名）が必須。
            var opValid = payload is not null && (payload.Op is null && payload.By is null || payload.Op is ProxyRegister or ProxyAnswers && !string.IsNullOrWhiteSpace(payload.By));
            return payload is { V: 1 } && !string.IsNullOrWhiteSpace(payload.To) && payload.Title is not null && payload.At is not null && payload.Reason is not null && opValid && SongsValid(payload) ? payload : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or ArgumentException) { return null; }
    }

    // 曲の行は1行ずつ（改行・制御文字を持たない）。件数は負でない。
    static bool SongsValid(Payload p) => (p.Extra is null || p.Extra.Length <= 20 && p.Extra.All(x => x is not null && x.Length <= 300 && !x.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))) && p.More >= 0 && (p.SlotIds is null || p.SlotIds.All(x => !string.IsNullOrEmpty(x) && x.Length <= 128)) && (p.Songs is null || p.Songs.All(x => x is not null && !x.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')));
}

/// <summary>登録・解除メールの文面。固定の日本語文言＋イベント名＋開催日時（日本時間）＋その操作で登録・解除した本人の曲とパート＋（解除は理由）だけ。氏名・他の利用者・URLは含めない。
/// 例外として代理登録・代理の回答更新（payload の <c>Op</c>）は、変更者（操作した管理者）の表示名と操作日時を示す。理由の本文は代理登録だけ出す（管理者入力の本文をそのまま。解除メールと同じ流儀）。曲とパートは登録・解除だけ（回答更新には無い）。回答の値・代理の回答更新の理由は出さない。
/// 通知の Kind と payload の <c>Op</c> の組（Register＋なし／Release＋なし／Register＋ProxyRegister／Answers＋ProxyAnswers）が合わなければ <see cref="ArgumentException"/>（送信側は Failed にする）。</summary>
public static class BusinessMailComposer
{
    public const string MessagePurpose = "sem-business-mail";

    /// <summary>既定文面（<paramref name="template"/>＝null）または渡された編集文面をレンダラー（T30）で展開する。展開できなければ既定文面→現行の直書き文面へ安全側に倒す（送信は止めない）。</summary>
    public static OutgoingEmail Compose(string notificationId, string kind, BusinessMailOutbox.Payload p, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        if (p.Extra is { Length: > 0 }) return ComposeMixed(notificationId, p, LeaderLine(kind, p), template, common); // 種類の違う通知を1通にまとめたもの：どちらにも当てはまる件名・書き出しにする
        var (id, values) = MailTemplateValues.ForBusiness(kind, p); // 種別と代理の印の組が合わなければ ArgumentException（現行どおり）
        var (subject, body) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(notificationId, kind, p, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, subject, body);
    }

    /// <summary>1通にまとめた先頭の通知（残した行）の要点の1行。登録・解除は曲とパートを添える。</summary>
    public static string LeaderLine(string kind, BusinessMailOutbox.Payload p)
    {
        var head = kind == BusinessMailOutbox.Release ? "演奏登録を解除しました" : "演奏登録を受け付けました";
        var line = p.Songs is { Length: > 0 } ? head + "：" + string.Join(" / ", p.Songs) : head;
        return line.Length <= 280 ? line : line[..280];
    }

    /// <summary>
    /// 種類の違う通知（登録・解除・観覧の確定・取り消し・キャンセル待ち・取り消し申請の受付）を1通にまとめたメール（QNT32〜35）。どれか1つの種類の件名だと他に気づきにくいので、
    /// 「申し込み内容の変更のお知らせ」と、どちらにも当てはまる書き出しにし、本文で1件ずつ並べる（残した1通の要点＋<see cref="BusinessMailOutbox.Payload.Extra"/>）。固定文でテンプレート編集の対象外。
    /// </summary>
    internal static OutgoingEmail ComposeMixed(string notificationId, BusinessMailOutbox.Payload p, string leaderLine, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        var (id, values) = MailTemplateValues.ForItem("", p, leaderLine); // 件名と前後の文だけ編集できる（QNT42）。変更の内容の並びはシステムが入れる
        var (subject, body) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeMixedLegacy(notificationId, p, leaderLine, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, subject, body);
    }

    /// <summary>1通にまとめたメールの現行の直書き文面（退避先・既定文面の同一出力の基準）。</summary>
    public static OutgoingEmail ComposeMixedLegacy(string notificationId, BusinessMailOutbox.Payload p, string leaderLine, string service = ServiceName.Default)
    {
        var body = new StringBuilder();
        body.Append(service).Append(" です。\n\n次のイベントの申し込み内容に、次の変更がありました。\n\nイベント：").Append(p.Title).Append('\n');
        if (When(p.At) is { } when) body.Append("開催日時：").Append(when).Append('\n');
        body.Append("\n変更の内容：\n・").Append(leaderLine).Append('\n');
        foreach (var line in p.Extra ?? []) body.Append('・').Append(line).Append('\n');
        body.Append("\n現在の状況は ").Append(service).Append(" のイベントページで確認できます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, "【" + service + "】申し込み内容の変更のお知らせ：" + p.Title, body.ToString());
    }

    /// <summary>現行の直書き文面（レンダラーが使えないときの退避先、および既定文面の同一出力を確かめる検査の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string notificationId, string kind, BusinessMailOutbox.Payload p, string service = ServiceName.Default)
    {
        if (kind == BusinessMailOutbox.Register && p.Op == BusinessMailOutbox.ProxyRegister) return ComposeProxy(notificationId, p, "演奏登録を行いました", "演奏登録を行いました", "代理による演奏登録", "現在の登録状況は " + service + " のイベントページで確認できます。", service);
        if (kind == BusinessMailOutbox.Answers && p.Op == BusinessMailOutbox.ProxyAnswers) return ComposeProxy(notificationId, p, "回答を更新しました", "設問への回答を更新しました", "代理による回答の更新", "回答の内容は " + service + " のイベントページで確認できます。", service);
        if (p.Op is not null || kind == BusinessMailOutbox.Answers) throw new ArgumentException("kind"); // 種別と代理の印の組が合わない（誤った文面を送らない）
        var release = kind == BusinessMailOutbox.Release;
        var subject = release ? $"【{service}】演奏登録を解除しました：{p.Title}" : $"【{service}】演奏登録を受け付けました：{p.Title}";
        var body = new StringBuilder();
        body.Append(service).Append(" です。\n\n")
            .Append(release ? "次のイベントの演奏登録が解除されました。\n\n" : "次のイベントへの演奏登録を受け付けました。\n\n")
            .Append("イベント：").Append(p.Title).Append('\n');
        if (When(p.At) is { } when) body.Append("開催日時：").Append(when).Append('\n');
        AppendSongs(body, p, release ? "解除された曲とパート：" : "登録した曲とパート：");
        if (release && p.Reason.Length > 0) body.Append("\n解除の理由：\n").Append(p.Reason).Append('\n');
        body.Append("\n現在の登録状況は ").Append(service).Append(" のイベントページで確認できます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, subject, body.ToString());
    }

    // 代理登録・代理の回答更新：管理者が本人に代わって変更したことを、操作した管理者の表示名・種別・操作日時で示す。理由は代理登録だけ出す。曲名・パートは代理登録だけ。回答値は出さない。
    static OutgoingEmail ComposeProxy(string notificationId, BusinessMailOutbox.Payload p, string subjectPhrase, string did, string kindLabel, string where, string service)
    {
        var body = new StringBuilder();
        body.Append(service).Append(" です。\n\n")
            .Append(p.By).Append(" さん（管理者）が、あなたの代わりに").Append(did).Append("。\n\n")
            .Append("種類：").Append(kindLabel).Append('\n')
            .Append("イベント：").Append(p.Title).Append('\n');
        if (When(p.At) is { } when) body.Append("開催日時：").Append(when).Append('\n');
        if (p.On is not null && When(p.On) is { } done) body.Append("操作日時：").Append(done).Append('\n');
        if (p.Op == BusinessMailOutbox.ProxyRegister) AppendSongs(body, p, "登録した曲とパート：");
        // 理由は代理登録だけ。本文（プレーンテキスト）にだけ置き、件名・ヘッダーへは入れない。改行は \n へ揃える。
        if (p.Op == BusinessMailOutbox.ProxyRegister && p.Reason.Length > 0) body.Append("\n管理者が入力した理由：\n").Append(p.Reason.Replace("\r\n", "\n").Replace('\r', '\n')).Append('\n');
        body.Append('\n').Append(where).Append("\nこの操作に心当たりがない場合は、イベントの主催者へご連絡ください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, $"【{service}】管理者があなたの{subjectPhrase}：{p.Title}", body.ToString());
    }

    static void AppendSongs(StringBuilder body, BusinessMailOutbox.Payload p, string heading)
    {
        if (p.Songs is not { Length: > 0 }) return;
        body.Append('\n').Append(heading).Append('\n');
        foreach (var line in p.Songs) body.Append(line).Append('\n');
        if (p.More > 0) body.Append("ほか").Append(p.More.ToString(CultureInfo.InvariantCulture)).Append("曲は省略しました。\n");
    }

    static string? When(string at)
    {
        if (EventListReader.Instant(at) is not { } instant) return null;
        var jst = instant.ToOffset(TimeSpan.FromHours(9));
        return jst.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)jst.DayOfWeek] + "）" + jst.ToString("HH:mm", CultureInfo.InvariantCulture) + "（日本時間）";
    }
}
