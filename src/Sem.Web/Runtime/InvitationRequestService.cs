using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みの招待依頼の入力。理由は改行をLFへ統一し、前後の空白を除いた値。</summary>
public sealed record InvitationRequestInput(string OperationId, string Reason, int Count, int Days);
public sealed record InvitationRequestReceipt(string Id, string Status, int Count, int Days, string CreatedAt);
public sealed record InvitationRequestResult(EventAdminStatus Status, InvitationRequestReceipt? View = null, string? Code = null);

public sealed class InvitationRequestInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 招待依頼の入力検査（WP23 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 理由は改行（CRLF→LF）を許し、LF以外の制御・書式文字・孤立サロゲートは不可。前後の空白を除いて1〜500（UTF-16の長さ）。人数1〜5、日数1〜7（暫定値）。
/// </summary>
public static class InvitationRequestRules
{
    public const int ReasonMax = 500, CountMax = 5, DaysMax = 7;
    static readonly string[] Fields = ["operationId", "reason", "count", "days"];

    /// <summary>自由記述の正規化（理由・コメント・目的で共通）。CRLF→LF、LF以外の制御・書式文字・孤立サロゲートは不可、前後の空白を除いて上限500（UTF-16の長さ）。孤立サロゲートは <c>body</c>。</summary>
    internal static string Text(JsonElement element, string code, bool allowEmpty)
    {
        if (element.ValueKind != JsonValueKind.String) throw new InvitationRequestInputException(code);
        string text;
        try { text = element.GetString()!; }
        catch (InvalidOperationException) { throw new InvitationRequestInputException("body"); } // 変換できない文字列（孤立サロゲート等）
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.Split('\n').All(SiteSettingsEditRules.Clean)) throw new InvitationRequestInputException(code);
        text = text.Trim();
        if ((text.Length == 0 && !allowEmpty) || text.Length > ReasonMax) throw new InvitationRequestInputException(code);
        return text;
    }

    public static InvitationRequestInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvitationRequestInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new InvitationRequestInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new InvitationRequestInputException("operationId");
        var reason = Text(P("reason"), "reason", allowEmpty: false);
        var count = P("count");
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var countValue) || countValue is < 1 or > CountMax) throw new InvitationRequestInputException("count");
        var days = P("days");
        if (days.ValueKind != JsonValueKind.Number || !days.TryGetInt32(out var daysValue) || daysValue is < 1 or > DaysMax) throw new InvitationRequestInputException("days");
        return new InvitationRequestInput(opGuid.ToString("D"), reason, countValue, daysValue);
    }
}

/// <summary>
/// 招待依頼の送信（WP23 PR①。UIは未接続）。<c>InvitationRequests</c> を作る経路はこのサービスだけ。通常セッション（有効・メール確認済み・SecurityStamp一致・未失効）の全員が送れる。
/// 書込みは BEGIN IMMEDIATE の1トランザクション：操作者を再確認 → 冪等照合 → 確認待ち1件の確認 → 依頼1行＋Audits1行 → コミット。途中失敗は全体を巻き戻す。
/// 冪等性（migrationなし）：<c>Audits.Id = "ivq:" + H(actor|operationId) + ":" + H(要求の正規形)</c>、<c>EntityId</c> は依頼ID。同じ操作番号・同じ内容の再送は既存の依頼を200で返し、内容違いは409 operationId。
/// 監査は操作の事実（<c>InvitationRequested</c>・EntityId=依頼ID）だけで、理由は書かない。理由は依頼の業務列だけに保存する。
/// 受信箱通知（WP25 PR①）：新規作成時だけ、同じトランザクション内でその時点の全体管理者（有効・メール確認済み・依頼者本人を除く）へ固定文言で書く（<see cref="InboxNotifications"/>）。冪等再送・409・入力エラーでは書かない。
/// </summary>
public sealed class InvitationRequestService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "InvitationRequested", StatusPending = "Pending";
    public const string NotificationKind = "InvitationRequested";
    public const string NotificationTitle = "招待リンクの依頼が届きました";
    public const string NotificationBody = "招待リンクの依頼が届いています。メニューの「承認待ちボックス」で内容を確認し、許可または見送りを判断してください。";
    const string KeyPrefix = "ivq:";

    sealed class Abort(InvitationRequestResult result) : Exception { public InvitationRequestResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Canonical(InvitationRequestInput i) => JsonSerializer.Serialize(new object[] { i.Reason, i.Count, i.Days });
    static InvitationRequestReceipt ViewOf(string id, string status, int count, int days, long created) =>
        new(id, status, count, days, DateTimeOffset.FromUnixTimeSeconds(created).ToString("O"));

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）。
    async Task<EventAdminStatus> SessionCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var ok = await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct);
        return !ok || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct) ? EventAdminStatus.Unauthorized : EventAdminStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶセッション確認（401の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var result = await SessionCoreAsync(s, ct);
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<InvitationRequestResult> SubmitAsync(AccountPasskeySession s, InvitationRequestInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、確認待ちの確認と作成の間に他の送信が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SubmitCoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<InvitationRequestResult> SubmitCoreAsync(AccountPasskeySession s, InvitationRequestInput input, CancellationToken ct)
    {
        var auth = await SessionCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ既存の依頼を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            var same = previous.FirstOrDefault(a => a.Id == key);
            if (same is null) throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
            var row = await db.InvitationRequests.AsNoTracking().Where(r => r.Id == same.EntityId && r.UserId == s.UserId)
                .Select(r => new { r.Id, r.Status, r.Count, r.Days, r.Created }).SingleOrDefaultAsync(ct);
            if (row is null) throw new Abort(new(EventAdminStatus.Failed));
            return new(EventAdminStatus.Ok, ViewOf(row.Id, row.Status, row.Count, row.Days, row.Created));
        }

        // 確認待ちは1人1件（同じトランザクション内で確認する）。
        if (await db.InvitationRequests.AsNoTracking().AnyAsync(r => r.UserId == s.UserId && r.Status == StatusPending, ct))
            throw new Abort(new(EventAdminStatus.Conflict, Code: "pendingExists"));

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var id = Guid.NewGuid().ToString();
        db.InvitationRequests.Add(new InvitationRequest { Id = id, UserId = s.UserId, Reason = input.Reason, Count = input.Count, Days = input.Days, Status = StatusPending, Created = now });
        // ---- 監査：操作の事実だけ（理由は書かない）。同じコミット。
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = AuditAction, EntityId = id, At = now });
        if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- 受信箱通知：全体管理者（本人を除く）へ。固定文言のみ（理由・人数・メール・トークンは含めない）。同じトランザクション。
        var admins = await db.Users.AsNoTracking().Where(u => u.IsAdmin && u.Enabled && u.EmailConfirmed && u.Id != s.UserId).Select(u => u.Id).ToListAsync(ct);
        await InboxNotifications.AddAsync(db, NotificationKind, id, admins, NotificationTitle, NotificationBody, now, ct);
        await AdminNotificationPlanner.AdmitAsync(db, NotificationKind, id, admins, now, ct); // 管理者が選んだ受け取り方法（メール・Push）。受信箱は上で常に届く
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, ViewOf(id, StatusPending, input.Count, input.Days, now));
    }
}
