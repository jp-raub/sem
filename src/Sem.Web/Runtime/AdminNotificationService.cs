using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

public enum AdminNotificationStatus { Ok, Unauthorized, Forbidden, Conflict, Invalid, Failed }

/// <summary>通知の種類1つの、管理者本人の現在の選択。<c>Version</c> 0＝行なし（既定をそのまま返している）。</summary>
public sealed record AdminNotificationItem(string Kind, string Label, string Description, bool Mail, bool Push, long Version, bool IsDefault);
/// <summary>画面に出す全体。<c>MailAvailable</c>＝サービスのメール送信が使える／<c>PushAvailable</c>＝VAPID設定があり送信器が有効／<c>HasEmail</c>＝本人にメールアドレスがある／<c>HasDevice</c>＝本人がPush用の端末を登録している。</summary>
public sealed record AdminNotificationView(IReadOnlyList<AdminNotificationItem> Items, bool MailAvailable, bool PushAvailable, bool HasEmail, bool HasDevice, bool DefaultMail, bool DefaultPush);
public sealed record AdminNotificationChange(string Kind, bool Mail, bool Push, long ExpectedVersion);
public sealed record AdminNotificationResult(AdminNotificationStatus Status, AdminNotificationView? View = null, string? Code = null);

/// <summary>
/// 管理者向け通知の受け取り方法（<c>AdminNotificationPreferences</c>）の読取と保存。全体管理者本人だけ（通常セッション・毎回DBで確認）。キーは常にセッションの利用者で、他人の設定は読み書きしない。
/// 保存は BEGIN IMMEDIATE の1トランザクション：管理者の再確認 → 種類ごとに版の照合（行なしは期待版0→INSERT〔版1〕、行ありは <c>UPDATE ... WHERE Version = 期待版</c> の行数確認〔版+1〕。不一致は409 version）→ 監査（種別と self だけ。選択の内容は書かない）。
/// 途中失敗は全体を巻き戻す。値の変わらない項目は版を上げない（同じ値の保存は何も書かない）。応答は保存後の全体（画面の再描画用）。受信箱の通知は常に届き、ここでは変えない。
/// </summary>
public sealed class AdminNotificationService(ApplicationDbContext db, TimeProvider clock, ISemEmailSender? mail = null, IPushSender? push = null)
{
    public const string ChangedAction = "AdminNotificationPreferencesChanged", AuditEntity = "self", KeyPrefix = "anp:";

    sealed class Abort(AdminNotificationResult result) : Exception { public AdminNotificationResult Result { get; } = result; }

    async Task<bool?> AdminAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return null;
        return user.IsAdmin;
    }

    /// <summary>入力検査の前に呼ぶ確認（401・403を400より優先する）。通れば Ok。</summary>
    public async Task<AdminNotificationStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        try { var admin = await AdminAsync(s, ct); return admin is null ? AdminNotificationStatus.Unauthorized : admin is false ? AdminNotificationStatus.Forbidden : AdminNotificationStatus.Ok; }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return AdminNotificationStatus.Failed; }
        finally { db.ChangeTracker.Clear(); }
    }

    public async Task<AdminNotificationResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        try
        {
            var admin = await AdminAsync(s, ct);
            if (admin is null) return new(AdminNotificationStatus.Unauthorized);
            if (admin is false) return new(AdminNotificationStatus.Forbidden);
            return new(AdminNotificationStatus.Ok, await ViewAsync(s.UserId, ct));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(AdminNotificationStatus.Failed); }
        finally { db.ChangeTracker.Clear(); }
    }

    async Task<AdminNotificationView> ViewAsync(string userId, CancellationToken ct)
    {
        var rows = await db.AdminNotificationPreferences.AsNoTracking().Where(p => p.UserId == userId).ToDictionaryAsync(p => p.Kind, StringComparer.Ordinal, ct);
        var items = AdminNotificationKinds.All.Select(k =>
        {
            rows.TryGetValue(k.Kind, out var row);
            var (m, p) = AdminNotificationPlanner.Effective(row);
            return new AdminNotificationItem(k.Kind, k.Label, k.Description, m, p, row?.Version ?? 0, row is null);
        }).ToArray();
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        var hasDevice = await db.PushDevices.AsNoTracking().AnyAsync(d => d.UserId == userId, ct);
        return new(items, SemMail.IsAvailable(mail), PushAvailability.IsConfigured(push), AdminNotificationPlanner.UsableAddress(email), hasDevice, AdminNotificationKinds.DefaultMail, AdminNotificationKinds.DefaultPush);
    }

    static string Label(bool mail, bool push) => mail && push ? "メール・プッシュ" : mail ? "メール" : push ? "プッシュ" : "なし";

    public async Task<AdminNotificationResult> SaveAsync(AccountPasskeySession s, IReadOnlyList<AdminNotificationChange> changes, CancellationToken ct)
    {
        if (changes.Count is 0 or > 50 || changes.Select(c => c.Kind).Distinct(StringComparer.Ordinal).Count() != changes.Count || changes.Any(c => !AdminNotificationKinds.IsScreenKind(c.Kind) || c.ExpectedVersion is < 0 or > (1L << 53) || !c.Mail && !c.Push)) // どちらも選ばない保存は受け付けない（QNT2。少なくとも1つは必須）
            return new(AdminNotificationStatus.Invalid);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var admin = await AdminAsync(s, ct);
                if (admin is null) throw new Abort(new(AdminNotificationStatus.Unauthorized));
                if (admin is false) throw new Abort(new(AdminNotificationStatus.Forbidden));
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var kinds = changes.Select(c => c.Kind).ToArray();
                var current = await db.AdminNotificationPreferences.AsNoTracking().Where(p => p.UserId == s.UserId && kinds.Contains(p.Kind)).ToDictionaryAsync(p => p.Kind, StringComparer.Ordinal, ct);
                var wrote = 0;
                var beforeFields = new List<(string, object?)>(); var afterFields = new List<(string, object?)>();
                foreach (var c in changes)
                {
                    current.TryGetValue(c.Kind, out var row);
                    if ((row?.Version ?? 0) != c.ExpectedVersion) throw new Abort(new(AdminNotificationStatus.Conflict, Code: "version")); // 現在値は返さない（再読込を促す）
                    var (m, p) = AdminNotificationPlanner.Effective(row);
                    if (m == c.Mail && p == c.Push) continue; // 値が同じなら版を上げない（行なしで既定と同じ選択も行を作らない）
                    if (row is null) { db.AdminNotificationPreferences.Add(new AdminNotificationPreference { UserId = s.UserId, Kind = c.Kind, MailEnabled = c.Mail, PushEnabled = c.Push, Version = 1, ChangedAt = now }); wrote++; beforeFields.Add((c.Kind, Label(m, p))); afterFields.Add((c.Kind, Label(c.Mail, c.Push))); continue; }
                    var userId = s.UserId; var kind = c.Kind; var expected = c.ExpectedVersion; var mail1 = c.Mail; var push1 = c.Push;
                    var rows = await db.AdminNotificationPreferences.Where(x => x.UserId == userId && x.Kind == kind && x.Version == expected)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.MailEnabled, mail1).SetProperty(x => x.PushEnabled, push1).SetProperty(x => x.Version, expected + 1).SetProperty(x => x.ChangedAt, now), ct);
                    if (rows != 1) throw new Abort(new(AdminNotificationStatus.Conflict, Code: "version"));
                    wrote++;
                    beforeFields.Add((c.Kind, Label(m, p))); afterFields.Add((c.Kind, Label(c.Mail, c.Push)));
                }
                if (wrote > 0)
                {
                    var notifyBefore = AuditState.Build(beforeFields.ToArray());
                    var notifyAfter = AuditState.Build(afterFields.ToArray());
                    db.Audits.Add(new Audit { Id = KeyPrefix + Guid.NewGuid().ToString("N"), ActorId = s.UserId, Action = ChangedAction, EntityId = AuditEntity, At = now, Detail = "管理者向け通知の受け取り方法を変更", BeforeState = notifyBefore, AfterState = notifyAfter });
                    await db.SaveChangesAsync(ct); // 追加分（行・監査）。更新分は上の条件付きUPDATEで書き済み
                }
                db.ChangeTracker.Clear();
                var view = await ViewAsync(s.UserId, ct);
                await transaction.CommitAsync(ct);
                return new(AdminNotificationStatus.Ok, view);
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); return new(AdminNotificationStatus.Failed); }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
