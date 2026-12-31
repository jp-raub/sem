using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// フェーズの変更通知（QNT37・38）。公開・募集開始・フェーズ変更・募集終了を、有効でメール確認済みの全登録ユーザー（管理者を含む）へ受信箱＋Push・メールの設定どおりに送る。
/// 有効なフェーズは時刻から計算するため切り替えの瞬間が記録されない。通知ワーカーが毎周期、イベントごとの「最後に見た状態」（<c>EventPhaseNotices</c>）と現在の有効フェーズを比べ、変わったときだけ送る。
/// <list type="bullet">
/// <item>行が無いイベント（適用前から存在したもの）は、通知を送らず現在の状態だけを記録する（適用の直後に通知が飛ばない）。新しいイベントは作成時に行（非表示・未公開）を作るので、ワーカーが見る前に公開しても「公開」は抜けない。</item>
/// <item>自動の切り替え（時刻による）はまとめず、見つけたその周期に送る。手動の切り替え（<c>ManualPhaseOverride</c>）は最後の切り替えから <see cref="DelaySeconds"/>（10分）たつと1通にまとめて送り、待つ前の状態へ戻っていたら送らない。</item>
/// <item>種類の決め方（待つ前→現在）：募集フェーズが有効になった＝募集開始（優先）／募集フェーズが終わった＝募集終了／まだ公開していないイベントが非表示から見えるようになった＝公開（1イベント1回）／それ以外で有効フェーズが変わった＝フェーズの変更。現在が非表示なら送らない。</item>
/// <item>状態の更新は受信箱への追加と同じトランザクション（BEGIN IMMEDIATE）。再起動・複数ワーカーでも二重に送らない。個人情報・メールアドレスは載せず、Pushは固定の文面。</item>
/// </list>
/// </summary>
public static class EventPhaseNotices
{
    public const int DelaySeconds = 600, BatchMax = 50, WindowDays = 14;
    public const string Published = "event-published", RegistrationOpen = "registration-open", PhaseChange = "phase-change", RegistrationClosed = "registration-closed";
    public const string ClassHidden = "Hidden", ClassRegistration = "Registration", ClassOther = "Other";

    /// <summary>有効フェーズの区分：非表示／募集（回数制限が0でないカスタム）／それ以外。</summary>
    public static string Classify(EventPhase p) => p.Kind == "Hidden" ? ClassHidden : p.Kind == "Custom" && p.MaxPicks != 0 ? ClassRegistration : ClassOther;

    /// <summary>新しいイベントの作成時に足す行（非表示・未公開）。</summary>
    public static EventPhaseNotice ForNew(string eventId, long now) => new() { EventId = eventId, ObservedClass = ClassHidden, ObservedPhaseId = eventId + ":hidden", Published = false, UpdatedAt = now };

    /// <summary>待つ前の状態と現在の状態から送る種類を決める。送らないなら null。</summary>
    public static string? Decide(string baseClass, string? basePhase, string curClass, string? curPhase, bool alreadyPublished)
    {
        if (curClass == ClassHidden) return null;
        if (curClass == ClassRegistration && baseClass != ClassRegistration) return RegistrationOpen;
        if (baseClass == ClassRegistration && curClass != ClassRegistration) return RegistrationClosed;
        if (!alreadyPublished && baseClass == ClassHidden) return Published;
        if (baseClass != curClass || basePhase != curPhase) return PhaseChange;
        return null;
    }

    public static (string Title, string Body) Compose(string kind, string eventTitle, string phaseName)
    {
        var name = "「" + eventTitle + "」";
        return kind switch
        {
            Published => (name + "が公開されました", "イベント" + name + "が公開されました。"),
            RegistrationOpen => (name + "の募集が始まりました", "イベント" + name + "の募集（" + phaseName + "）が始まりました。"),
            RegistrationClosed => (name + "の募集が終わりました", "イベント" + name + "の募集が終わりました。"),
            _ => (name + "のフェーズが変わりました", "イベント" + name + "のフェーズが「" + phaseName + "」に変わりました。")
        };
    }

    /// <summary>1周期の処理。対象のイベントごとに1トランザクション。戻り値は通知を送ったイベント数（記録だけの更新は数えない）。</summary>
    public static async Task<int> RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        var nowAt = clock.GetUtcNow();
        var now = nowAt.ToUnixTimeSeconds();
        List<string> targets;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var events = await db.SessionEvents.AsNoTracking().Select(e => new { e.Id, e.ScheduledDate }).ToListAsync(ct);
            var rows = await db.EventPhaseNotices.AsNoTracking().Select(n => new { n.EventId, n.PendingAt }).ToDictionaryAsync(n => n.EventId, n => n.PendingAt, StringComparer.Ordinal, ct);
            var cutoff = nowAt.AddDays(-WindowDays);
            targets = events.Where(e => !rows.TryGetValue(e.Id, out var pending) || pending is not null || EventListReader.Instant(e.ScheduledDate) is { } at && at >= cutoff)
                .Select(e => e.Id).OrderBy(i => i, StringComparer.Ordinal).Take(BatchMax).ToList();
        }
        var done = 0;
        foreach (var eventId in targets)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
                await using var tx = await db.Database.UseTransactionAsync(transaction, ct);
                try { if (await CoreAsync(db, eventId, nowAt, ct)) done++; await transaction.CommitAsync(ct); }
                catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); }
            }
            finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
        }
        return done;
    }

    /// <summary>1イベントの比較（状態の記録・待ちの開始と解消もここで行う）。戻り値は通知を送ったときだけ true（周期の処理件数に数える）。</summary>
    internal static async Task<bool> CoreAsync(ApplicationDbContext db, string eventId, DateTimeOffset nowAt, CancellationToken ct)
    {
        var now = nowAt.ToUnixTimeSeconds();
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || EventListReader.Effective(e, nowAt) is not { } eff) return false; // 判定できない状態では何もしない（推測しない）
        var curClass = Classify(eff);
        var row = await db.EventPhaseNotices.AsNoTracking().SingleOrDefaultAsync(n => n.EventId == eventId, ct);
        if (row is null)
        {
            // 適用前から存在したイベント：通知は送らず、現在の状態だけを記録する。
            db.EventPhaseNotices.Add(new EventPhaseNotice { EventId = eventId, ObservedClass = curClass, ObservedPhaseId = eff.Id, Published = curClass != ClassHidden, UpdatedAt = now });
            await db.SaveChangesAsync(ct);
            return false;
        }
        var changed = row.ObservedClass != curClass || row.ObservedPhaseId != eff.Id;
        var published = row.Published || curClass != ClassHidden;
        var hasPending = row.PendingAt is not null;
        var (baseClass, basePhase) = hasPending ? (row.PendingBaseClass!, row.PendingBasePhaseId) : (row.ObservedClass, row.ObservedPhaseId);
        if (changed && e.ManualPhaseOverride)
        {
            // 手動の切り替え：最後から10分たってからまとめて判断する。待ち始めの状態は最初の1回だけ残す。
            await db.EventPhaseNotices.Where(n => n.EventId == eventId).ExecuteUpdateAsync(u => u
                .SetProperty(n => n.ObservedClass, curClass).SetProperty(n => n.ObservedPhaseId, eff.Id).SetProperty(n => n.Published, published)
                .SetProperty(n => n.PendingBaseClass, baseClass).SetProperty(n => n.PendingBasePhaseId, basePhase).SetProperty(n => n.PendingAt, now).SetProperty(n => n.UpdatedAt, now), ct);
            return false;
        }
        if (!changed && hasPending && row.PendingAt > now - DelaySeconds) return false; // まだ待つ
        if (!changed && !hasPending) return false;
        // ここから先は：自動の切り替え（すぐ送る）、または手動の待ちが明けた。
        var kind = Decide(baseClass, basePhase, curClass, eff.Id, row.Published);
        var sent = kind is not null && !(baseClass == curClass && basePhase == eff.Id);
        if (sent)
        {
            var recipients = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync(ct);
            var (title, body) = Compose(kind!, e.Title, eff.Name);
            var business = eventId + ":" + eff.Id + ":" + now;
            for (var i = 0; i < recipients.Count; i += InboxNotifications.RecipientMax)
            {
                var chunk = recipients.Skip(i).Take(InboxNotifications.RecipientMax).ToList();
                await InboxNotifications.AddAsync(db, kind!, business, chunk, title, body, now, ct);
                await NoticeDeliveryPlanner.AdmitAsync(db, kind!, kind!, business, chunk, now, null, ct);
            }
        }
        await db.EventPhaseNotices.Where(n => n.EventId == eventId).ExecuteUpdateAsync(u => u
            .SetProperty(n => n.ObservedClass, curClass).SetProperty(n => n.ObservedPhaseId, eff.Id).SetProperty(n => n.Published, published)
            .SetProperty(n => n.PendingBaseClass, (string?)null).SetProperty(n => n.PendingBasePhaseId, (string?)null).SetProperty(n => n.PendingAt, (long?)null).SetProperty(n => n.UpdatedAt, now), ct);
        return sent;
    }
}
