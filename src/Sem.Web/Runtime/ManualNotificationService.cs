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

public enum ManualNotificationStatus { Ok, Unauthorized, NotFound, NoRecipients, Conflict, Failed }

/// <summary>検証済みの送信入力。件名・本文は正規化済み（前後の空白除去・CRLF→LF）。</summary>
public sealed record ManualNotificationInput(string RequestId, string Title, string Body);
public sealed record ManualNotificationSent(string Id, int RecipientCount, string SentAt);
public sealed record ManualNotificationHistoryItem(string Id, string Title, string Body, int RecipientCount, string SentAt);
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
    public const int TitleMax = 80, BodyMax = 2000;
    static readonly string[] SendFields = ["title", "body", "requestId"];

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
    public static void ParsePreview(JsonElement root) => Exact(root, []);

    public static ManualNotificationInput ParseSend(JsonElement root)
    {
        var properties = Exact(root, SendFields);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var id = P("requestId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } idText || !Guid.TryParseExact(idText, "D", out var guid) || guid == Guid.Empty)
            throw new ManualNotificationInputException("requestId");
        return new ManualNotificationInput(guid.ToString("D"), Text(P("title"), "title", TitleMax, false), Text(P("body"), "body", BodyMax, true));
    }
}

/// <summary>
/// 管理者の任意通知（WP25 PR③。受信箱のみ・Pushなし・UIは未接続）。<c>ManualNotificationOperation</c>／<c>ManualNotificationRecipient</c> を書く経路はこのサービスだけ。
/// 権限：全体管理者、またはそのイベントの担当管理者（毎回DBで確認し、claimを信用しない。非担当・不明イベントは区別せず404）。
/// 宛先＝そのイベントの現在の参加登録者（削除されていない曲・パート定義の演奏登録者、または観覧者）のうち、有効（Enabled）・メール確認済みの利用者。送信者本人が参加登録者なら含める（仮判断：mockも含める）。
/// 送信は BEGIN IMMEDIATE の1トランザクション：操作者・担当権限の再確認 → 冪等照合 → 宛先の確定（0人は <c>NoRecipients</c>、上限超は409 recipientLimit）→
/// 操作1行＋Audits1行 → 受信箱（<see cref="InboxNotifications"/> 経由・Id決定的）→ 宛先ごとの記録 → コミット。途中失敗は全体を巻き戻し、何も残らない。
/// 冪等性（migrationなし）：<c>Audits.Id = "mnt:" + H(操作者|イベント|requestId) + ":" + H(要求の正規形)</c>、操作Id＝<c>"mno:" + H(同上)</c>。同じ requestId・同じ内容の再送は保存済みの結果を返し（再作成しない）、内容違いは409 requestId。
/// 監査 <c>ManualNotificationSent</c> は種別とイベントIDだけ（件名・本文・宛先は書かない）。メール・宛先個人情報は応答・ログへ出さない。Push配信の受付は <see cref="ManualPushPlanner"/> に任せる（同じトランザクション。Activation がOFFなら何も作らない。<c>PushState</c> は <c>Pending</c> のまま）。
/// </summary>
public sealed class ManualNotificationService(ApplicationDbContext db, TimeProvider clock)
{
    public const string SentAction = "ManualNotificationSent", NotificationKind = "ManualNotification";
    public const int HistoryMax = 50;
    const string KeyPrefix = "mnt:", OperationPrefix = "mno:";

    sealed class Abort(ManualNotificationResult result) : Exception { public ManualNotificationResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Full(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    static string Canonical(string eventId, ManualNotificationInput i) => JsonSerializer.Serialize(new object[] { eventId, i.Title, i.Body });

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<ManualNotificationStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ManualNotificationStatus.Unauthorized;
        var manages = await db.SessionEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => new { Admin = e.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        return manages is null || !user.IsAdmin && !manages.Admin ? ManualNotificationStatus.NotFound : ManualNotificationStatus.Ok;
    }

    // 宛先：現在の参加登録者のうち有効・メール確認済み（順序固定）。読取だけ。
    async Task<string[]> RecipientsAsync(string eventId, CancellationToken ct)
    {
        var performers = await db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId != null &&
                db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null))
            .Select(p => p.AssignedUserId!).Distinct().ToListAsync(ct);
        var spectators = await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct);
        var people = performers.Concat(spectators).Distinct(StringComparer.Ordinal).ToArray();
        var active = await db.Users.AsNoTracking().Where(u => people.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync(ct);
        return active.Order(StringComparer.Ordinal).ToArray();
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
    public Task<ManualNotificationResult> PreviewAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadAsync(s, eventId, async () => new ManualNotificationResult(ManualNotificationStatus.Ok, (await RecipientsAsync(eventId, ct)).Length), ct);

    /// <summary>送信履歴：新しい順に上限まで。件名・本文・宛先人数・日時だけ（宛先・メール・操作者は返さない）。</summary>
    public Task<ManualNotificationResult> HistoryAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadAsync(s, eventId, async () =>
        {
            var rows = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.EventId == eventId)
                .OrderByDescending(o => o.AcceptedAt).ThenByDescending(o => o.Id).Take(HistoryMax + 1)
                .Select(o => new { o.Id, o.Subject, o.Body, o.RecipientCount, o.AcceptedAt }).ToListAsync(ct);
            var items = rows.Take(HistoryMax).Select(o => new ManualNotificationHistoryItem(o.Id, o.Subject, o.Body, o.RecipientCount, Iso(o.AcceptedAt))).ToArray();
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
                .Select(o => new { o.Id, o.RecipientCount, o.AcceptedAt }).SingleOrDefaultAsync(ct);
            if (stored is null) throw new Abort(new(ManualNotificationStatus.Failed));
            return new(ManualNotificationStatus.Ok, stored.RecipientCount, new ManualNotificationSent(stored.Id, stored.RecipientCount, Iso(stored.AcceptedAt)));
        }

        var recipients = await RecipientsAsync(eventId, ct);
        if (recipients.Length == 0) throw new Abort(new(ManualNotificationStatus.NoRecipients));
        if (recipients.Length > InboxNotifications.ManualRecipientMax) throw new Abort(new(ManualNotificationStatus.Conflict, Code: "recipientLimit"));

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        db.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation
        {
            Id = operationId, EventId = eventId, ActorId = s.UserId, RequestHash = Full(Canonical(eventId, input)), PreviewFingerprint = Full(string.Join("\n", recipients)),
            Subject = input.Title, Body = input.Body, RecipientCount = recipients.Length, AcceptedAt = now
        });
        // ---- 監査：種別とイベントIDだけ（件名・本文・宛先は書かない）。同じコミット。
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = SentAction, EntityId = eventId, At = now });
        if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(ManualNotificationStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- 受信箱（Messages。決定的Id）→ 宛先の記録（Idは受信箱のメッセージIdと同じ）。同じトランザクション。
        await InboxNotifications.AddAsync(db, NotificationKind, operationId, recipients, input.Title, input.Body, now, ct, InboxNotifications.ManualRecipientMax);
        db.ChangeTracker.Clear();
        foreach (var userId in recipients)
            db.Set<ManualNotificationRecipient>().Add(new ManualNotificationRecipient { Id = InboxNotifications.Id(NotificationKind, operationId, userId), OperationId = operationId, EventId = eventId, UserId = userId });
        if (await db.SaveChangesAsync(ct) != recipients.Length) throw new Abort(new(ManualNotificationStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- Push配信の受付（WP25 PR⑤）：Activation が ON のときだけ、同じトランザクション内で Admission・Preparation・Delivery を作る（OFFなら何も作らない）。
        await ManualPushPlanner.AdmitAsync(db, operationId, recipients, now, ct);
        return new(ManualNotificationStatus.Ok, recipients.Length, new ManualNotificationSent(operationId, recipients.Length, Iso(now)));
    }
}
