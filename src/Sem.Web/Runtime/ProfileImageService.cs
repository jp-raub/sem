using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ProfileImageStatus { Ok, Unauthorized, Conflict, Failed }
public sealed record ProfileImageResult(ProfileImageStatus Status, long Version = 0, int Width = 0, int Height = 0, long CurrentVersion = 0);

/// <summary>
/// 本人プロフィール画像の保存・削除（WP06 PR②）。対象は常に本人の行だけで、IDを受け取らない。
/// BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → <c>ProfileImages.RowVersion</c>の照合 → 条件付き更新（行数1を確認）／行が無ければ作成（版1）。
/// 版は文面（<c>UserProfiles.RowVersion</c>）と独立。削除は行を消さず、空のデータ（Data=空・寸法0）にして版を+1する
/// （旧実装・既存CHECK制約と同じ。行を消すと版が0へ戻り、古い画面からの上書きを検出できなくなるため）。
/// 監査テーブル・ログへは何も書かない（画像バイト・ファイル名を扱わない）。
/// </summary>
public sealed class ProfileImageService(ApplicationDbContext db)
{
    sealed class Abort(ProfileImageResult result) : Exception { public ProfileImageResult Result { get; } = result; }

    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    public Task<ProfileImageResult> SaveAsync(AccountPasskeySession s, long expected, ProfileImageOutput image, CancellationToken ct) =>
        RunAsync(() => SaveCoreAsync(s, expected, image, ct), ct);

    public Task<ProfileImageResult> DeleteAsync(AccountPasskeySession s, long expected, CancellationToken ct) =>
        RunAsync(() => DeleteCoreAsync(s, expected, ct), ct);

    async Task<ProfileImageResult> RunAsync(Func<Task<ProfileImageResult>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ版と更新の間に他の保存が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await body();
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProfileImageStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProfileImageResult> SaveCoreAsync(AccountPasskeySession s, long expected, ProfileImageOutput image, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(ProfileImageStatus.Unauthorized));
        var row = await db.ProfileImages.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == s.UserId, ct);
        var current = row?.RowVersion ?? 0;
        if (current != expected)
        {
            // 再送：版が期待値+1で、保存済みの画像が今回の出力とバイト一致するときだけ、書き込まずに同じ結果を返す。
            if (current == expected + 1 && row is not null && row.Data.AsSpan().SequenceEqual(image.Png))
                return new(ProfileImageStatus.Ok, current, row.Width, row.Height);
            throw new Abort(new(ProfileImageStatus.Conflict, CurrentVersion: current));
        }
        if (row is null)
        {
            db.ProfileImages.Add(new ProfileImage { UserId = s.UserId, Data = image.Png, Width = image.Width, Height = image.Height, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(ProfileImageStatus.Failed));
            db.ChangeTracker.Clear();
            return new(ProfileImageStatus.Ok, 1, image.Width, image.Height);
        }
        var next = expected + 1;
        var rows = await db.ProfileImages.Where(p => p.UserId == s.UserId && p.RowVersion == expected).ExecuteUpdateAsync(u => u
            .SetProperty(p => p.Data, image.Png).SetProperty(p => p.Width, image.Width).SetProperty(p => p.Height, image.Height).SetProperty(p => p.RowVersion, next), ct);
        if (rows != 1) throw new Abort(new(ProfileImageStatus.Conflict, CurrentVersion: current));
        return new(ProfileImageStatus.Ok, next, image.Width, image.Height);
    }

    async Task<ProfileImageResult> DeleteCoreAsync(AccountPasskeySession s, long expected, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(ProfileImageStatus.Unauthorized));
        var row = await db.ProfileImages.AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new { p.RowVersion, Empty = p.Data.Length == 0 }).SingleOrDefaultAsync(ct);
        var current = row?.RowVersion ?? 0;
        if (current != expected)
        {
            // 再送：版が期待値+1で、既に空（削除済み）なら同じ結果を返す。
            if (current == expected + 1 && row is { Empty: true }) return new(ProfileImageStatus.Ok, current);
            throw new Abort(new(ProfileImageStatus.Conflict, CurrentVersion: current));
        }
        if (row is null || row.Empty) return new(ProfileImageStatus.Ok, current); // 画像が無い（版0／削除済み）。何も書かない。
        var next = expected + 1;
        var rows = await db.ProfileImages.Where(p => p.UserId == s.UserId && p.RowVersion == expected).ExecuteUpdateAsync(u => u
            .SetProperty(p => p.Data, Array.Empty<byte>()).SetProperty(p => p.Width, 0).SetProperty(p => p.Height, 0).SetProperty(p => p.RowVersion, next), ct);
        if (rows != 1) throw new Abort(new(ProfileImageStatus.Conflict, CurrentVersion: current));
        return new(ProfileImageStatus.Ok, next);
    }
}
