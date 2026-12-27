using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ServiceRestoreStatus { Ok, Unauthorized, Forbidden, Invalid, NotRestorable, ReauthFailed, Reserved, Disabled, Locked, Throttled, NotFound, Failed }
public sealed record ServiceRestoreResult<T>(ServiceRestoreStatus Status, T? Value = default, string? Code = null);
/// <summary>復旧の候補1件。<see cref="Name"/>は全体管理者にだけ返す（復旧元の指定とバックアップ名の入力確認に使う）。<see cref="Migrations"/>は match／mismatch／unreadable。</summary>
public sealed record RestoreCandidate(string Name, string Kind, long At, string Migrations);
public sealed record RestoreReservationView(string Name, long RequestedAt, long ExpiresAt);
/// <summary>最後の復旧の結果（バックアップ保存先の状態ファイル。DBを戻しても残る）。<see cref="Result"/>は固定語。</summary>
public sealed record RestoreLastView(string Result, string? Source, long? At, string? Stage, int Erased);
public sealed record ServiceRestoreView(string State, IReadOnlyList<RestoreCandidate> Candidates, RestoreReservationView? Reservation, RestoreLastView? Last, int PreRestoreCount, int PreRestoreLimit);

/// <summary>
/// サービス全体の復旧（全体管理者だけ。設計 docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）。画面からできるのは<b>予約</b>までで、実際の復元は次の起動時
/// （<see cref="RestoreStartup"/>）に運用者コマンドと同じ復元コアで行う。予約の前に、復元元の検証（<see cref="BackupRestorer.CheckAsync"/>）・バックアップ名の入力一致・
/// パスキーの再認証（UV必須。復旧元の名前と検証ファイルのSHA-256に束縛した一度きりのchallenge）を通す。予約は常に1件・期限15分・取り消せる。
/// 監査は DB（<c>BackupRestoreRequested</c>／<c>BackupRestoreCancelled</c>）と、DBの外の状態ファイル（復元でDBが戻っても残る）の両方へ書く。
/// </summary>
public sealed class ServiceRestoreService(ApplicationDbContext db, TimeProvider clock, IServiceProvider services)
{
    public const string RequestedAction = "BackupRestoreRequested", CancelledAction = "BackupRestoreCancelled";
    public const int ListMax = 100;
    static readonly string[] ResultWords = ["ok", "partial", "rolled-back", "rollback-failed", "failed", "refused", "expired", "invalid", "changed", "requested", "cancelled"];

    ProductSettings? Product => services.GetService<ProductSettings>();
    BackupSettings? Backup => services.GetService<BackupSettings>();
    RestoreBackupHooks? Hooks => services.GetService<RestoreBackupHooks>(); // 検査だけが登録する（製品は登録しない）
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>全体管理者だけ（毎回DBで確認）。限定セッション・失効・削除済み・権限なしは区別して返す。</summary>
    public async Task<ServiceRestoreStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == s.UserId && x.Enabled && x.EmailConfirmed && x.SecurityStamp == s.Stamp).Select(x => new { x.IsAdmin }).SingleOrDefaultAsync(ct);
        if (u is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ServiceRestoreStatus.Unauthorized;
        if (await db.DeletedAccounts.AsNoTracking().AnyAsync(d => d.UserId == s.UserId, ct)) return ServiceRestoreStatus.Unauthorized;
        return u.IsAdmin ? ServiceRestoreStatus.Ok : ServiceRestoreStatus.Forbidden;
    }

    static string Binding(string name, string markerSha) => JsonSerializer.Serialize(new[] { name, markerSha });

    // ---- 読取 -----------------------------------------------------------------------------------

    public async Task<ServiceRestoreResult<ServiceRestoreView>> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, ct);
        if (auth != ServiceRestoreStatus.Ok) return new(auth);
        if (Product is not { } product || Backup is not { } backup || !OperatingSystem.IsLinux()) return new(ServiceRestoreStatus.Ok, Empty("disabled"));
        var listed = BackupRestorer.List(product, backup, Hooks);
        if (listed.Outcome != RestoreOutcome.Listed) return new(ServiceRestoreStatus.Ok, Empty("unavailable"));
        var items = listed.Items!.Take(ListMax).Select(i => new RestoreCandidate(i.Name, i.Kind, ParseAt(i.CreatedAtUtc), i.Migrations)).ToArray();
        var reservation = RestoreReservation.Read(product, backup, clock.GetUtcNow(), out var data) == ReservationState.Valid && data is not null
            ? new RestoreReservationView(data.Name, data.RequestedAt, data.ExpiresAt) : null;
        return new(ServiceRestoreStatus.Ok, new ServiceRestoreView("ready", items, reservation, ReadLast(backup.Directory),
            listed.Items!.Count(i => i.Kind == "pre-restore"), BackupRunner.PreRestoreLimit));
    }

    static ServiceRestoreView Empty(string state) => new(state, [], null, null, 0, BackupRunner.PreRestoreLimit);

    static long ParseAt(string iso) => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeSeconds() : 0;

    // 状態ファイルの lastRestore だけを、固定語・名前・時刻・件数に絞って読む。読めない・大きすぎる・リンクは null（成功に見せない）。
    static RestoreLastView? ReadLast(string root)
    {
        try
        {
            var file = new FileInfo(Path.Combine(root, BackupRunner.StatusFileName));
            if (!file.Exists || file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 64 * 1024) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("lastRestore", out var r) || r.ValueKind != JsonValueKind.Object) return null;
            string? Text(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var result = Text("result");
            if (result is null) return null;
            if (!ResultWords.Contains(result)) result = "failed";
            var source = Text("source"); if (source is not null && !BackupNames.IsRestorableName(source)) source = null;
            var stage = Text("stage"); if (stage is not null && !(stage.Length <= 32 && stage.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) stage = null;
            long? at = Text("at") is { } t && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed.ToUnixTimeSeconds() : null;
            var erased = r.TryGetProperty("erasedAccounts", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? Math.Clamp(n, 0, 1_000_000) : 0;
            return new(result, source, at, stage, erased);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // ---- 再認証のoptions ------------------------------------------------------------------------

    public async Task<(ServiceRestoreStatus Status, string? OptionsJson, DateTimeOffset ExpiresAt, string? Code)> ReauthOptionsAsync(AccountPasskeySession s, string name, Func<bool> locked, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, ct);
        if (auth != ServiceRestoreStatus.Ok) return (auth, null, default, null);
        if (Product is not { } product || Backup is not { } backup || !OperatingSystem.IsLinux()) return (ServiceRestoreStatus.Disabled, null, default, null);
        if (locked()) return (ServiceRestoreStatus.Locked, null, default, "reauth-locked");
        var (why, sha) = await CheckAsync(product, backup, name, ct);
        if (why is not null) return (ServiceRestoreStatus.NotRestorable, null, default, why);
        try
        {
            var issued = await services.GetRequiredService<BoundActionReauthentication>().IssueAsync(s, BoundActionReauthentication.ServiceRestorePurpose, Binding(name, sha!), ct,
                async c => await AuthorizeAsync(s, c) == ServiceRestoreStatus.Ok);
            return issued.Status switch
            {
                BoundReauthStatus.Ok => (ServiceRestoreStatus.Ok, issued.OptionsJson, issued.ExpiresAt, null),
                BoundReauthStatus.Throttled => (ServiceRestoreStatus.Throttled, null, default, "throttled"),
                _ => (ServiceRestoreStatus.Unauthorized, null, default, null)
            };
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or JsonException) { return (ServiceRestoreStatus.Failed, null, default, null); }
    }

    // 復元元の検証（何も書き換えない）と、復元前の退避の枠。外れたら固定語の理由（なければnull）と、検証ファイルのSHA-256。
    async Task<(string? Why, string? Sha)> CheckAsync(ProductSettings product, BackupSettings backup, string name, CancellationToken ct)
    {
        if (!BackupNames.IsRestorableName(name)) return ("invalid-name", null);
        var checkedResult = await BackupRestorer.CheckAsync(product, backup, name, Hooks, ct);
        if (checkedResult.Outcome != RestoreOutcome.Checked) return (checkedResult.Reason ?? "not-restorable", null);
        var listed = BackupRestorer.List(product, backup, Hooks);
        if (listed.Outcome == RestoreOutcome.Listed && listed.Items!.Count(i => i.Kind == "pre-restore") >= BackupRunner.PreRestoreLimit) return ("pre-restore-limit", null);
        var sha = RestoreReservation.MarkerSha(backup, name);
        return sha is null ? ("not-verified", null) : (null, sha);
    }

    // ---- 予約 -----------------------------------------------------------------------------------

    /// <summary>復旧の予約。成功したら予約の中身を返す。再認証の失敗は <paramref name="onReauthFailed"/> で失敗ロックに数える。</summary>
    public async Task<ServiceRestoreResult<RestoreReservationView>> RequestAsync(AccountPasskeySession s, string name, string confirmName, string credential, Func<bool> locked, Action onReauthFailed, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, ct);
        if (auth != ServiceRestoreStatus.Ok) return new(auth);
        if (Product is not { } product || Backup is not { } backup || !OperatingSystem.IsLinux()) return new(ServiceRestoreStatus.Disabled);
        if (!BackupNames.IsRestorableName(name) || !string.Equals(name, confirmName, StringComparison.Ordinal)) return new(ServiceRestoreStatus.Invalid, Code: "confirm");
        if (locked()) return new(ServiceRestoreStatus.Locked, Code: "reauth-locked");
        var (why, sha) = await CheckAsync(product, backup, name, ct);
        if (why is not null) return new(ServiceRestoreStatus.NotRestorable, Code: why);
        if (RestoreReservation.Read(product, backup, clock.GetUtcNow(), out _) == ReservationState.Valid) return new(ServiceRestoreStatus.Reserved);
        bool reauthed;
        try { reauthed = await services.GetRequiredService<BoundActionReauthentication>().ConsumeAsync(s, BoundActionReauthentication.ServiceRestorePurpose, Binding(name, sha!), credential, ct); }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or JsonException) { return new(ServiceRestoreStatus.Failed); }
        if (!reauthed) { onReauthFailed(); return new(ServiceRestoreStatus.ReauthFailed); }
        // 再認証の消費後に権限と検証をもう一度確かめる（待ち時間の間の変化）。
        if (await AuthorizeAsync(s, ct) != ServiceRestoreStatus.Ok) return new(ServiceRestoreStatus.Unauthorized);
        if (RestoreReservation.MarkerSha(backup, name) != sha) return new(ServiceRestoreStatus.NotRestorable, Code: "changed");
        var now = clock.GetUtcNow();
        var created = RestoreReservation.Create(product, backup, name, sha!, s.UserId, now, out var data);
        if (created == ReservationCreate.Conflict) return new(ServiceRestoreStatus.Reserved);
        if (created != ReservationCreate.Created || data is null) return new(ServiceRestoreStatus.Failed);
        try
        {
            db.Audits.Add(new Audit { Id = "brr:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, Action = RequestedAction, EntityId = "backup", At = Now, Detail = "サービス全体の復旧を予約（次の起動で適用）" });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is DbUpdateException or SqliteException)
        {
            RestoreReservation.Cancel(backup); // 記録できなければ予約しない
            return new(ServiceRestoreStatus.Failed);
        }
        BackupRestorer.RecordStatus(backup.Directory, clock, "requested", name, null, "reservation"); // DBを戻すと上の監査も戻るため、DBの外にも残す
        return new(ServiceRestoreStatus.Ok, new RestoreReservationView(data.Name, data.RequestedAt, data.ExpiresAt));
    }

    public async Task<ServiceRestoreStatus> CancelAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, ct);
        if (auth != ServiceRestoreStatus.Ok) return auth;
        if (Product is not { } product || Backup is not { } backup || !OperatingSystem.IsLinux()) return ServiceRestoreStatus.NotFound; // 未構成なら取り消す予約も無い
        if (RestoreReservation.Read(product, backup, clock.GetUtcNow(), out var data) != ReservationState.Valid) return ServiceRestoreStatus.NotFound;
        if (!RestoreReservation.Cancel(backup)) return ServiceRestoreStatus.Failed;
        try
        {
            db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = s.UserId, Action = CancelledAction, EntityId = "backup", At = Now, Detail = "サービス全体の復旧の予約を取り消し" });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is DbUpdateException or SqliteException) { return ServiceRestoreStatus.Failed; }
        BackupRestorer.RecordStatus(backup.Directory, clock, "cancelled", data!.Name, null, "reservation");
        return ServiceRestoreStatus.Ok;
    }

    /// <summary>予約がまだ有効か（停止の直前の確認用）。</summary>
    public bool ReservationActive() =>
        Product is { } p && Backup is { } b && OperatingSystem.IsLinux() && RestoreReservation.Read(p, b, clock.GetUtcNow(), out _) == ReservationState.Valid;
}
