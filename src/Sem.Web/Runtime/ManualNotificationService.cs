using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

public enum ManualNotificationStatus { Ok, Unauthorized, NotFound, NoRecipients, Conflict, Failed, ForceLimited }

/// <summary>検証済みの送信入力。件名・本文は正規化済み（前後の空白除去・CRLF→LF）。</summary>
/// <param name="PushMode">"Off"／"On"（既定）／"Forced"。保存値と同じ綴り。</param>
/// <param name="ForceReason">Forced のときだけ（前後の空白除去後1〜200字）。他は null。</param>
/// <param name="Mail">メールでも送るか（T58 PR-3。省略＝false＝従来と同じ）。応答・履歴の <c>mail</c>（メールを受け付けたか）は T58 PR-4 で画面と同時に足した。</param>
public sealed record ManualNotificationInput(string RequestId, string Title, string Body, string PushMode = ManualNotificationRules.ModeOn, string? ForceReason = null, bool Mail = false, string Confirm = ManualNotificationRules.ConfirmNone, string? QuestionSetId = null, ManualAudience? Audience = null);
public sealed record ManualNotificationSent(string Id, int RecipientCount, string SentAt, string PushMode, bool PushAdmitted, bool Mail);
public sealed record ManualNotificationHistoryItem(string Id, string Title, string Body, int RecipientCount, string SentAt, string PushMode, bool PushAdmitted, bool Mail, string Confirm, int ConfirmedCount);
public sealed record ManualNotificationResult(ManualNotificationStatus Status, int RecipientCount = 0, ManualNotificationSent? Sent = null,
    ManualNotificationHistoryItem[]? History = null, bool Truncated = false, string? Code = null);

public sealed class ManualNotificationInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 管理者の任意通知の入力検査（WP25 PR③）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 件名1〜80・本文1〜2000（前後の空白を除いたUnicodeコードポイント数。DBのCHECKと同じ上限）。件名は改行不可、本文はCRLF→LFで改行可。LF以外の制御・書式文字・孤立サロゲートは不可。
/// <c>requestId</c> はGUID標準形（36字・空GUID不可）の冪等キー。
/// </summary>
public static class ManualNotificationRules
{
    public const int TitleMax = 80, BodyMax = 2000, ForceReasonMax = 200;
    public const string ModeOff = "Off", ModeOn = "On", ModeForced = "Forced";
    /// <summary>要確認通知の確認方法（保存値）。None＝要確認でない／View＝受信箱で表示して既読になったとき／Button＝「確認した」ボタン。</summary>
    public const string ConfirmNone = "None", ConfirmView = "View", ConfirmButton = "Button", ConfirmQuestion = "Question";
    public static string ConfirmWire(string stored) => stored switch { ConfirmView => "view", ConfirmButton => "button", ConfirmQuestion => "question", _ => "none" };
    static readonly string[] SendFields = ["title", "body", "requestId"];

    /// <summary>保存値（Off／On／Forced）を応答の語彙（off／on／force）へ。</summary>
    public static string ModeWire(string stored) => stored switch { ModeOff => "off", ModeForced => "force", _ => "on" };

    static JsonProperty[] Exact(JsonElement root, string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ManualNotificationInputException("body");
        try
        {
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
                !fields.All(f => properties.Any(p => p.Name == f))) throw new ManualNotificationInputException("body");
            return properties;
        }
        catch (InvalidOperationException) { throw new ManualNotificationInputException("body"); } // 孤立サロゲートの項目名
    }

    static string Text(JsonElement element, string code, int max, bool multiline)
    {
        if (element.ValueKind != JsonValueKind.String) throw new ManualNotificationInputException(code);
        string text;
        try { text = element.GetString()!; }
        catch (InvalidOperationException) { throw new ManualNotificationInputException("body"); } // 変換できない文字列（孤立サロゲート等）
        if (multiline) text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!(multiline ? text.Split('\n') : [text]).All(SiteSettingsEditRules.Clean)) throw new ManualNotificationInputException(code);
        text = text.Trim();
        var points = text.EnumerateRunes().Count();
        if (points < 1 || points > max) throw new ManualNotificationInputException(code);
        return text;
    }

    /// <summary>プレビューの本文は空のオブジェクト <c>{}</c> だけ。</summary>
    public static ManualAudience? ParsePreview(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ManualNotificationInputException("body");
        JsonProperty[] p;
        try { p = root.EnumerateObject().ToArray(); } catch (InvalidOperationException) { throw new ManualNotificationInputException("body"); }
        if (p.Length == 0) return null;
        if (p.Length != 1 || p[0].Name != "audience") throw new ManualNotificationInputException("body");
        return ManualAudience.Parse(p[0].Value);
    }

    public static ManualNotificationInput ParseSend(JsonElement root)
    {
        // 必須は title／body／requestId。pushMode は省略可（省略＝on）。forceReason は pushMode が force のときだけ必須で、他では不可。
        if (root.ValueKind != JsonValueKind.Object) throw new ManualNotificationInputException("body");
        JsonProperty[] properties;
        try { properties = root.EnumerateObject().ToArray(); }
        catch (InvalidOperationException) { throw new ManualNotificationInputException("body"); } // 孤立サロゲートの項目名
        var names = properties.Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || !SendFields.All(names.Contains) || names.Any(n => !SendFields.Contains(n) && n != "pushMode" && n != "forceReason" && n != "mail" && n != "confirm" && n != "questionSetId" && n != "audience"))
            throw new ManualNotificationInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var mode = ModeOn;
        if (names.Contains("pushMode"))
        {
            var m = P("pushMode");
            mode = m.ValueKind == JsonValueKind.String ? m.GetString() switch { "off" => ModeOff, "on" => ModeOn, "force" => ModeForced, _ => throw new ManualNotificationInputException("pushMode") } : throw new ManualNotificationInputException("pushMode");
        }
        string? reason = null;
        if (mode == ModeForced)
        {
            if (!names.Contains("forceReason")) throw new ManualNotificationInputException("forceReason");
            reason = Text(P("forceReason"), "forceReason", ForceReasonMax, false);
        }
        else if (names.Contains("forceReason")) throw new ManualNotificationInputException("body");
        var mail = false;
        if (names.Contains("mail"))
        {
            var m = P("mail");
            if (m.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ManualNotificationInputException("mail");
            mail = m.GetBoolean();
        }
        var confirm = ConfirmNone;
        if (names.Contains("confirm"))
        {
            var c = P("confirm");
            confirm = c.ValueKind == JsonValueKind.String ? c.GetString() switch { "none" => ConfirmNone, "view" => ConfirmView, "button" => ConfirmButton, "question" => ConfirmQuestion, _ => throw new ManualNotificationInputException("confirm") } : throw new ManualNotificationInputException("confirm");
        }
        string? setId = null;
        if (confirm == ConfirmQuestion)
        {
            // 確認方法が question のときだけ設問セットのIDが必須（他では不可）。
            if (!names.Contains("questionSetId")) throw new ManualNotificationInputException("questionSetId");
            var q = P("questionSetId");
            setId = q.ValueKind == JsonValueKind.String && q.GetString() is { Length: >= 1 and <= 128 } qs ? qs : throw new ManualNotificationInputException("questionSetId");
        }
        else if (names.Contains("questionSetId")) throw new ManualNotificationInputException("body");
        var audience = names.Contains("audience") ? ManualAudience.Parse(P("audience")) : null;
        var id = P("requestId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } idText || !Guid.TryParseExact(idText, "D", out var guid) || guid == Guid.Empty)
            throw new ManualNotificationInputException("requestId");
        return new ManualNotificationInput(guid.ToString("D"), Text(P("title"), "title", TitleMax, false), Text(P("body"), "body", BodyMax, true), mode, reason, mail, confirm, setId, audience);
    }
}

/// <summary>
/// 管理者の任意通知（WP25 PR③。受信箱のみ・Pushなし・UIは未接続）。<c>ManualNotificationOperation</c>／<c>ManualNotificationRecipient</c> を書く経路はこのサービスだけ。
/// 権限：全体管理者、またはそのイベントの担当管理者（毎回DBで確認し、claimを信用しない。非担当・不明イベントは区別せず404）。
/// 宛先＝そのイベントの現在の参加登録者（削除されていない曲・パート定義の演奏登録者、または観覧者）のうち、有効（Enabled）・メール確認済みの利用者。送信者本人が参加登録者なら含める（仮判断：mockも含める）。
/// 送信は BEGIN IMMEDIATE の1トランザクション：操作者・担当権限の再確認 → 冪等照合 → 宛先の確定（0人は <c>NoRecipients</c>、上限超は409 recipientLimit）→
/// 操作1行＋Audits1行 → 受信箱（<see cref="InboxNotifications"/> 経由・Id決定的）→ 宛先ごとの記録 → コミット。途中失敗は全体を巻き戻し、何も残らない。
/// 冪等性（migrationなし）：<c>Audits.Id = "mnt:" + H(操作者|イベント|requestId) + ":" + H(要求の正規形)</c>、操作Id＝<c>"mno:" + H(同上)</c>。同じ requestId・同じ内容の再送は保存済みの結果を返し（再作成しない）、内容違いは409 requestId。
/// 監査 <c>ManualNotificationSent</c> は種別とイベントIDだけ（件名・本文・宛先は書かない）。メール・宛先個人情報は応答・ログへ出さない。Push配信の受付は <see cref="ManualPushPlanner"/> に任せる（同じトランザクション。Activation がOFF、または Push指定が Off なら何も作らない。<c>PushState</c> は <c>Pending</c> のまま）。Push指定（pushMode）と強制の理由（forceReason）は操作行へ保存し、監査には種別とイベントIDだけを書く（理由は入れない）。強制送信は1管理者あたり24時間に3回まで（<see cref="ForceLimit"/>）。
/// </summary>
public sealed class ManualNotificationService(ApplicationDbContext db, TimeProvider clock, IPushSender? pushSender = null)
{
    public const string SentAction = "ManualNotificationSent", NotificationKind = "ManualNotification";
    public const int HistoryMax = 50;
    // 履歴の生SQLの取得結果（列名＝プロパティ名）。
    sealed record HistoryRaw(string Id, string Subject, string Body, int RecipientCount, long AcceptedAt, string PushMode, string ConfirmMode, int ConfirmedCount);
    /// <summary>強制送信の流量制限：1管理者あたり24時間に最大3回（暫定値。ここだけで定義する）。</summary>
    public const int ForceLimit = 3, ForceWindowSeconds = 24 * 60 * 60;
    const string KeyPrefix = "mnt:", OperationPrefix = "mno:";

    sealed class Abort(ManualNotificationResult result) : Exception { public ManualNotificationResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Full(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    // Push指定が "On"（旧形式・省略時）のときは従来の3要素のまま（旧キーと互換）。Off／Forced は4要素目に指定を足し、Forced は理由も足す（理由違いの再送を別内容として409にする）。
    // mail が false（省略）のときは従来の正規形のまま（旧キーと互換）。true のときだけ末尾に "mail" を足す（On は4要素目に "on" も足して要素数・並びを変える。T58）。
    // confirm が None（省略）のときは従来の正規形のまま（旧キーと互換）。それ以外は末尾に "confirm:view|button" を足す。
    static string Canonical(string eventId, ManualNotificationInput i)
    {
        var json = CanonicalBase(eventId, i);
        if (i.Confirm != ManualNotificationRules.ConfirmNone) json = json[..^1] + "," + JsonSerializer.Serialize("confirm:" + ManualNotificationRules.ConfirmWire(i.Confirm) + (i.QuestionSetId is null ? "" : ":" + i.QuestionSetId)) + "]";
        // 送付先の条件が省略（従来どおり全員）のときは正規形を変えない（旧キーと互換）。
        return i.Audience is null ? json : json[..^1] + "," + JsonSerializer.Serialize("aud:" + i.Audience.Canonical()) + "]";
    }
    static string CanonicalBase(string eventId, ManualNotificationInput i) => JsonSerializer.Serialize(i.PushMode switch
    {
        ManualNotificationRules.ModeOff => i.Mail ? new object[] { eventId, i.Title, i.Body, "off", "mail" } : new object[] { eventId, i.Title, i.Body, "off" },
        ManualNotificationRules.ModeForced => i.Mail ? new object[] { eventId, i.Title, i.Body, "force", i.ForceReason ?? "", "mail" } : new object[] { eventId, i.Title, i.Body, "force", i.ForceReason ?? "" },
        _ => i.Mail ? new object[] { eventId, i.Title, i.Body, "on", "mail" } : new object[] { eventId, i.Title, i.Body }
    });

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<ManualNotificationStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ManualNotificationStatus.Unauthorized;
        var manages = await db.SessionEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => new { Admin = e.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        return manages is null || !user.IsAdmin && !manages.Admin ? ManualNotificationStatus.NotFound : ManualNotificationStatus.Ok;
    }

    // 宛先：条件（省略なら現在の参加登録者すべて）に合う、有効・メール確認済みの利用者（順序固定）。読取だけ。null＝条件が使えない（全体管理者でない、前の通知がない等）。
    async Task<string[]?> RecipientsAsync(AccountPasskeySession s, string eventId, ManualAudience? audience, CancellationToken ct)
    {
        var isAdmin = await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.IsAdmin, ct);
        return await ManualAudience.ResolveAsync(db, eventId, audience, isAdmin, ct);
    }

    public sealed record AudiencePart(string Id, string Name);
    public sealed record AudienceOperation(string Id, string Title, string SentAt, string Confirm, int RecipientCount);
    public sealed record AudiencePerson(string Id, string Name, string Role);
    public sealed record AudienceOptions(AudiencePart[] Parts, AudienceOperation[] Operations, AudiencePerson[] People, bool CanAll, AudiencePerson[]? AllUsers, bool Truncated);
    public sealed record AudienceOptionsResult(ManualNotificationStatus Status, AudienceOptions? Options = null);
    public const int PeopleMax = 500;

    /// <summary>送付先の条件の選択肢を返す（読取だけ）。人の名前は表示名だけ（メール・IDの他の属性は返さない）。</summary>
    public async Task<AudienceOptionsResult> AudienceOptionsAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        AudienceOptions? options = null;
        var r = await ReadAsync(s, eventId, async () =>
        {
            var isAdmin = await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.IsAdmin, ct);
            var parts = await db.EventPartDefinitions.AsNoTracking().Where(d => d.EventId == eventId && d.DeletedAt == null).OrderBy(d => d.SortOrder).ThenBy(d => d.Name).Select(d => new AudiencePart(d.Id, d.Name)).ToArrayAsync(ct);
            var ops = (await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.EventId == eventId && o.ConfirmMode != ManualNotificationRules.ConfirmNone).OrderByDescending(o => o.AcceptedAt).Take(HistoryMax)
                .Select(o => new { o.Id, o.Subject, o.AcceptedAt, o.ConfirmMode, o.RecipientCount }).ToListAsync(ct))
                .Select(o => new AudienceOperation(o.Id, o.Subject, Iso(o.AcceptedAt), ManualNotificationRules.ConfirmWire(o.ConfirmMode), o.RecipientCount)).ToArray();
            var performers = await ManualAudience.ResolveAsync(db, eventId, new ManualAudience(false, ManualAudience.RolePerformer, [], null, null, []), false, ct) ?? [];
            var everyone = await ManualAudience.ResolveAsync(db, eventId, null, false, ct) ?? [];
            var names = await db.Users.AsNoTracking().Where(u => everyone.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
            var perf = performers.ToHashSet(StringComparer.Ordinal);
            var people = names.OrderBy(u => u.DisplayName, StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal).Take(PeopleMax).Select(u => new AudiencePerson(u.Id, u.DisplayName, perf.Contains(u.Id) ? "performer" : "spectator")).ToArray();
            AudiencePerson[]? all = null; var truncated = names.Count > PeopleMax;
            if (isAdmin)
            {
                var list = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).OrderBy(u => u.DisplayName).ThenBy(u => u.Id).Take(PeopleMax + 1).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
                truncated |= list.Count > PeopleMax;
                all = list.Take(PeopleMax).Select(u => new AudiencePerson(u.Id, u.DisplayName, "")).ToArray();
            }
            options = new AudienceOptions(parts, ops, people, isAdmin, all, truncated);
            return new ManualNotificationResult(ManualNotificationStatus.Ok);
        }, ct);
        return new(r.Status, options);
    }

    async Task<ManualNotificationResult> ReadAsync(AccountPasskeySession s, string eventId, Func<Task<ManualNotificationResult>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != ManualNotificationStatus.Ok) { await snapshot.CommitAsync(ct); return new(status); }
            var result = await body();
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ManualNotificationStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ManualNotificationStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        (await ReadAsync(s, eventId, () => Task.FromResult(new ManualNotificationResult(ManualNotificationStatus.Ok)), ct)).Status;

    /// <summary>プレビュー：宛先人数だけ（個人を特定する値は返さない）。何も書かない。</summary>
    public Task<ManualNotificationResult> PreviewAsync(AccountPasskeySession s, string eventId, ManualAudience? audience, CancellationToken ct) =>
        ReadAsync(s, eventId, async () => await RecipientsAsync(s, eventId, audience, ct) is { } r ? new ManualNotificationResult(ManualNotificationStatus.Ok, r.Length) : new ManualNotificationResult(ManualNotificationStatus.Conflict, Code: "audience"), ct);

    /// <summary>送信履歴：新しい順に上限まで。件名・本文・宛先人数・日時だけ（宛先・メール・操作者は返さない）。</summary>
    public Task<ManualNotificationResult> HistoryAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadAsync(s, eventId, async () =>
        {
            // 並びは「AcceptedAt の降順 → rowid の降順」（同じ秒なら後に書かれた行が先）。AcceptedAt は秒精度で Id は要求由来のため、Id では決定的な順序にならない。
            // LINQ では rowid を並べ替えに使えないため生SQL（値はすべて補間文字列のパラメーター。LIKE・文字列連結は使わない。宛先・メール・操作者は選ばない。保存モデル・migrationは変えない）。
            // 将来のプロバイダー切替（PostgreSQL等）では、ここを挿入順の列（identity／sequence）での並びへ置き換える（docs/ui/MANUAL-NOTIFICATION-CONNECTION.ja.md）。
            var take = HistoryMax + 1;
            var rows = await db.Database.SqlQuery<HistoryRaw>($"""
                SELECT o."Id" AS "Id", o."Subject" AS "Subject", o."Body" AS "Body", o."RecipientCount" AS "RecipientCount", o."AcceptedAt" AS "AcceptedAt", o."PushMode" AS "PushMode", o."ConfirmMode" AS "ConfirmMode",
                    (SELECT count(*) FROM "ManualNotificationRecipients" AS r WHERE r."OperationId" = o."Id" AND r."ConfirmedAt" IS NOT NULL) AS "ConfirmedCount"
                FROM "ManualNotificationOperations" AS o
                WHERE o."EventId" = {eventId} AND substr(o."Id", 1, 4) <> 'mrb:'
                ORDER BY o."AcceptedAt" DESC, o.rowid DESC
                LIMIT {take}
                """).ToListAsync(ct);
            var ids = rows.Select(o => o.Id).ToArray();
            var admitted = await ManualPushPlanner.AdmittedAsync(db, ids, ct);
            var mailAdmitted = await ManualMailPlanner.AdmittedAsync(db, ids, ct);
            var items = rows.Take(HistoryMax).Select(o => new ManualNotificationHistoryItem(o.Id, o.Subject, o.Body, o.RecipientCount, Iso(o.AcceptedAt), ManualNotificationRules.ModeWire(o.PushMode), admitted.Contains(o.Id), mailAdmitted.Contains(o.Id), ManualNotificationRules.ConfirmWire(o.ConfirmMode), o.ConfirmedCount)).ToArray();
            return new ManualNotificationResult(ManualNotificationStatus.Ok, History: items, Truncated: rows.Count > HistoryMax);
        }, ct);

    public async Task<ManualNotificationResult> SendAsync(AccountPasskeySession s, string eventId, ManualNotificationInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、同じ requestId の並行送信が二重に作られない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SendCoreAsync(s, eventId, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ManualNotificationStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ManualNotificationResult> SendCoreAsync(AccountPasskeySession s, string eventId, ManualNotificationInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, eventId, ct);
        if (auth != ManualNotificationStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, イベント, requestId）の記録があれば、要求の正規形が一致するときだけ保存済みの結果を返す。
        var scopeKey = H(s.UserId + "|" + eventId + "|" + input.RequestId);
        var prefix = KeyPrefix + scopeKey + ":";
        var key = prefix + H(Canonical(eventId, input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        var operationId = OperationPrefix + scopeKey;
        if (previous.Count > 0)
        {
            if (!previous.Contains(key)) throw new Abort(new(ManualNotificationStatus.Conflict, Code: "requestId"));
            var stored = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.Id == operationId && o.EventId == eventId && o.ActorId == s.UserId)
                .Select(o => new { o.Id, o.RecipientCount, o.AcceptedAt, o.PushMode }).SingleOrDefaultAsync(ct);
            if (stored is null) throw new Abort(new(ManualNotificationStatus.Failed));
            return new(ManualNotificationStatus.Ok, stored.RecipientCount, new ManualNotificationSent(stored.Id, stored.RecipientCount, Iso(stored.AcceptedAt), ManualNotificationRules.ModeWire(stored.PushMode), (await ManualPushPlanner.AdmittedAsync(db, [stored.Id], ct)).Contains(stored.Id), (await ManualMailPlanner.AdmittedAsync(db, [stored.Id], ct)).Contains(stored.Id)));
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (input.PushMode == ManualNotificationRules.ModeForced)
        {
            // 強制送信：権限（全体管理者または担当管理者。上の AuthorizeCoreAsync と同じ規則を保存トランザクション内で確認済み）。理由は入力検査済みだが、サービスを直接呼ぶ経路でも1〜200字（前後の空白なし）を必須とする。
            if (input.ForceReason is not { } reason || reason != reason.Trim() || reason.EnumerateRunes().Count() is < 1 or > ManualNotificationRules.ForceReasonMax) throw new Abort(new(ManualNotificationStatus.Failed));
            // 流量制限：同じ操作者の直近24時間の強制送信（再送で返した分は数えない。上で返している）。ロールバックの知らせ（T57 PR⑤。操作Idが mrb:）は数えない。
            var since = now - ManualNotificationService.ForceWindowSeconds;
            if (await db.Set<ManualNotificationOperation>().AsNoTracking().CountAsync(o => o.ActorId == s.UserId && o.PushMode == ManualNotificationRules.ModeForced && o.AcceptedAt > since && !o.Id.StartsWith(EventRollbackNotice.OperationPrefix), ct) >= ManualNotificationService.ForceLimit)
                throw new Abort(new(ManualNotificationStatus.ForceLimited));
        }

        var recipients = await RecipientsAsync(s, eventId, input.Audience, ct) ?? throw new Abort(new(ManualNotificationStatus.Conflict, Code: "audience"));
        if (recipients.Length == 0) throw new Abort(new(ManualNotificationStatus.NoRecipients));
        if (recipients.Length > InboxNotifications.ManualRecipientMax) throw new Abort(new(ManualNotificationStatus.Conflict, Code: "recipientLimit"));

        db.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation
        {
            Id = operationId, EventId = eventId, ActorId = s.UserId, RequestHash = Full(Canonical(eventId, input)), PreviewFingerprint = Full(string.Join("\n", recipients)),
            Subject = input.Title, Body = input.Body, RecipientCount = recipients.Length, AcceptedAt = now,
            PushMode = input.PushMode, ForceReason = input.PushMode == ManualNotificationRules.ModeForced ? input.ForceReason : null, ConfirmMode = input.Confirm
        });
        // ---- 監査：種別とイベントIDだけ（件名・本文・宛先は書かない）。同じコミット。
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = SentAction, EntityId = eventId, At = now });
        if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(ManualNotificationStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- 確認方法 Question：セットの設問を操作へ写して固定する（見られないセット・設問なしは 409 questionSet。全体を巻き戻す）。
        if (input.Confirm == ManualNotificationRules.ConfirmQuestion)
        {
            if (input.QuestionSetId is null || !await NoticeQuestionService.SnapshotAsync(db, s.UserId, input.QuestionSetId, operationId, ct)) throw new Abort(new(ManualNotificationStatus.Conflict, Code: "questionSet"));
            if (await db.SaveChangesAsync(ct) < 1) throw new Abort(new(ManualNotificationStatus.Failed));
            db.ChangeTracker.Clear();
        }
        // ---- 受信箱（Messages。決定的Id）→ 宛先の記録（Idは受信箱のメッセージIdと同じ）。同じトランザクション。
        await InboxNotifications.AddAsync(db, NotificationKind, operationId, recipients, input.Title, input.Body, now, ct, InboxNotifications.ManualRecipientMax);
        db.ChangeTracker.Clear();
        foreach (var userId in recipients)
            db.Set<ManualNotificationRecipient>().Add(new ManualNotificationRecipient { Id = InboxNotifications.Id(NotificationKind, operationId, userId), OperationId = operationId, EventId = eventId, UserId = userId });
        if (await db.SaveChangesAsync(ct) != recipients.Length) throw new Abort(new(ManualNotificationStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- Push配信の受付（WP25 PR⑤）：サービス全体のPush配信が有効（VAPID設定あり）のときだけ、同じトランザクション内で Admission・Preparation・Delivery を作る（無効なら何も作らない）。
        await ManualPushPlanner.AdmitAsync(db, operationId, recipients, input.PushMode, PushAvailability.IsConfigured(pushSender), now, ct);
        // ---- メール配信の受付（T58 PR-3）：mail が true のときだけ、同じトランザクション内で Admission と宛先ごとの配信行を作る（応答には出さない）。
        await ManualMailPlanner.AdmitAsync(db, operationId, recipients, input.Mail, now, ct);
        var admitted = (await ManualPushPlanner.AdmittedAsync(db, [operationId], ct)).Contains(operationId);
        return new(ManualNotificationStatus.Ok, recipients.Length, new ManualNotificationSent(operationId, recipients.Length, Iso(now), ManualNotificationRules.ModeWire(input.PushMode), admitted, (await ManualMailPlanner.AdmittedAsync(db, [operationId], ct)).Contains(operationId)));
    }
}
