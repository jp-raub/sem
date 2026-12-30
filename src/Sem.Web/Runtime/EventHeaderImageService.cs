using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record EventHeaderImageResult(EventOverviewSaveStatus Status, bool Changed = false, int Width = 0, int Height = 0);

/// <summary>
/// 担当管理者（または全体管理者）によるイベントのヘッダー画像の保存・削除。権限は毎回DBで確認し、claimを信用しない（概要保存と同じ <c>AuthorizeCoreAsync</c>）。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 権限・対象の再確認（非担当・不明は区別しない） → 画像行の置換／削除 → Audits。
/// 変えるのは <c>EventHeaderImages</c>（イベントごとに1行・全置換）と <c>Audits</c>（画像のバイト・ファイル名は書かない）だけで、
/// <c>SessionEvents.RowVersion</c>・概要・配色は変えない（画像は概要の保存と独立。画像の版は持たず、最後の操作が残る）。
/// 同じ画像を再送しても結果は同じ（保存済みとバイト一致なら書かず、監査も増やさない）。画像が無いときの削除も成功（変更なし）。
/// </summary>
public sealed class EventHeaderImageService(EventOverviewEditService overview, ApplicationDbContext db, TimeProvider clock)
{
    public const string SavedAction = "EventHeaderImageSaved", DeletedAction = "EventHeaderImageDeleted";

    sealed class Abort(EventHeaderImageResult result) : Exception { public EventHeaderImageResult Result { get; } = result; }

    public Task<EventOverviewSaveStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct) => overview.AuthorizeAsync(s, eventId, ct);

    public Task<EventHeaderImageResult> SaveAsync(AccountPasskeySession s, string eventId, EventHeaderImageOutput image, CancellationToken ct) =>
        RunAsync(() => SaveCoreAsync(s, eventId, image, ct), ct);

    public Task<EventHeaderImageResult> DeleteAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        RunAsync(() => DeleteCoreAsync(s, eventId, ct), ct);

    async Task<EventHeaderImageResult> RunAsync(Func<Task<EventHeaderImageResult>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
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
                await transaction.RollbackAsync(ct);
                return new(EventOverviewSaveStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task Authorize(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var (status, _) = await overview.AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventOverviewSaveStatus.Ok) throw new Abort(new(status));
    }

    void Audit(AccountPasskeySession s, string eventId, string action, string detail, string? stateBefore, string? stateAfter) =>
        db.Audits.Add(new Audit { ActorId = s.UserId, Action = action, EntityId = eventId, Detail = AuditDetailText.Summary(detail), At = clock.GetUtcNow().ToUnixTimeSeconds(), BeforeState = stateBefore, AfterState = stateAfter });

    async Task<EventHeaderImageResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventHeaderImageOutput image, CancellationToken ct)
    {
        await Authorize(s, eventId, ct);
        var row = await db.EventHeaderImages.AsNoTracking().Where(x => x.EventId == eventId).Select(x => new { x.Data, x.Width, x.Height }).SingleOrDefaultAsync(ct);
        if (row is not null && row.Data.AsSpan().SequenceEqual(image.Png)) return new(EventOverviewSaveStatus.Ok, false, row.Width, row.Height);
        if (row is null) db.EventHeaderImages.Add(new EventHeaderImage { EventId = eventId, Data = image.Png, Width = image.Width, Height = image.Height });
        else if (await db.EventHeaderImages.Where(x => x.EventId == eventId)
                     .ExecuteUpdateAsync(u => u.SetProperty(x => x.Data, image.Png).SetProperty(x => x.Width, image.Width).SetProperty(x => x.Height, image.Height), ct) != 1)
            throw new Abort(new(EventOverviewSaveStatus.Failed));
        Audit(s, eventId, SavedAction, row is null ? "ヘッダー画像を設定" : "ヘッダー画像を変更",
            row is null ? AuditState.Build(("ヘッダー画像", "なし")) : AuditState.Build(("ヘッダー画像", "あり"), ("幅", row.Width), ("高さ", row.Height)),
            AuditState.Build(("ヘッダー画像", "あり"), ("幅", image.Width), ("高さ", image.Height)));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return new(EventOverviewSaveStatus.Ok, true, image.Width, image.Height);
    }

    async Task<EventHeaderImageResult> DeleteCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await Authorize(s, eventId, ct);
        var removed = await db.EventHeaderImages.Where(x => x.EventId == eventId).ExecuteDeleteAsync(ct);
        if (removed == 0) return new(EventOverviewSaveStatus.Ok, false);
        Audit(s, eventId, DeletedAction, "ヘッダー画像を削除", AuditState.Build(("ヘッダー画像", "あり")), AuditState.Build(("ヘッダー画像", "なし")));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return new(EventOverviewSaveStatus.Ok, true);
    }
}
