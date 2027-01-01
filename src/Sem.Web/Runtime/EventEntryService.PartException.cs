using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>兼務の例外の申請の入力。<c>SlotId</c> は追加したい演奏枠1つ。</summary>
public sealed record PartExceptionInput(string OperationId, string PhaseId, string SlotId, string Reason);

/// <summary>兼務の例外の申請1件の表示用。<c>Reason</c>・<c>DisplayName</c> は判断できる管理者にだけ返す。</summary>
public sealed record PartExceptionView(string Id, string SlotId, string Status, long CreatedAt, string? SongTitle = null, string? PartName = null, bool Mine = true, string? Reason = null, string? DisplayName = null);

/// <summary>
/// 兼務の例外の申請（F06・QRQ19）。同じ曲で通常の組み合わせ（1つ、または声1＋楽器1）を超えるパートを、本人が理由を書いて申請し、担当管理者（または全体管理者）が承認したときに初めて登録する。
/// 申請できるのは、本人が既にその曲へ登録していて、追加する枠が空いており、通常の登録では兼務の制限で断られる場合だけ（それ以外は通常の登録を使う＝409 notNeeded）。1申請＝1枠。
/// 申請中は枠を確保しない（先に登録した人が優先）。承認の時点でフェーズ・曲数・人数・空きを登録コア（<see cref="RegisterCoreAsync"/>）で判定し直し、外すのは兼務の判定だけ。条件を満たさなければ何も書かず、申請は確認待ちのまま残る。
/// 管理者は自分自身の申請を判断できない（409 selfDecision）。申請の理由は判断・取り下げのときに空文字へ消去し、判断の記録（<see cref="ApprovalRecordWriter"/>）にだけ写す。
/// 冪等性：申請Id＝<c>"per-" + H(本人|イベント|operationId)</c>。同じ operationId の再送は、内容が同じなら保存済みの申請を返す。
/// </summary>
public sealed partial class EventEntryService
{
    /// <summary>承認して登録するときの操作記録・監査・本人へのメールに載せる固定の理由。申請の自由記述は載せない。</summary>
    public const string PartExceptionApprovedReason = "兼務の例外の申請が承認されたため";
    public const string PartExceptionDecisionKind = "part-exception-decision";

    static string PartExceptionId(string me, string eventId, string operationId) => "per-" + H("partException\n" + me + "\n" + eventId + "\n" + operationId);

    public Task<EventEntryResult> RequestPartExceptionAsync(AccountPasskeySession s, string eventId, PartExceptionInput input, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var (status, e, _, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;
        var id = PartExceptionId(me, eventId, input.OperationId);
        // 再送：保存済みの申請をそのまま返す（判断・取り下げの後でも同じ）。枠が違えば別の内容。
        if (await db.PartExceptionRequests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) is { } saved)
            return saved.SlotId == input.SlotId ? new(EventEntryStatus.Ok, PartExceptions: [new(saved.Id, saved.SlotId, saved.Status, saved.CreatedAt)]) : throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
        // 判定は登録と同じコアで行い、書込みの前で止める（フェーズ・曲数・枠の状態。違反は登録と同じ409）。
        var check = await RegisterCoreAsync(s, me, eventId, new EventEntryInput(input.OperationId, input.PhaseId, [input.SlotId]), ct, partException: true, checkOnly: true);
        if (check.Results!.Length > 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "slotUnavailable", Results: check.Results));
        if (check.SongIds!.Length == 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "notNeeded"));
        if (await db.PartExceptionRequests.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me && x.SlotId == input.SlotId && x.Status == "Pending", ct))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "requestPending"));
        var at = now.ToUnixTimeSeconds();
        db.PartExceptionRequests.Add(new PartExceptionRequest { Id = id, EventId = eventId, UserId = me, SlotId = input.SlotId, Reason = input.Reason, Status = "Pending", CreatedAt = at });
        await db.SaveChangesAsync(ct);
        // 判断できる管理者（全体管理者と、そのイベントの担当管理者。申請した本人を除く）へ「承認が必要な項目がある」を1件につき1通。
        var admins = await db.Users.AsNoTracking().Where(u => u.Enabled && u.Id != me && (u.IsAdmin || db.EventAdmins.Any(a => a.EventId == eventId && a.UserId == u.Id))).Select(u => u.Id).ToListAsync(ct);
        if (admins.Count > 0)
        {
            var name = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? "";
            await InboxNotifications.AddAsync(db, AdminNotificationKinds.PartException, id, admins, "兼務の例外の申請が届きました",
                $"{name} さんが、イベント「{e!.Title}」で、同じ曲のパートを追加で兼ねる申請をしました。「承認待ちボックス」で理由を確認して、承認または却下してください。", at, ct);
            await AdminNotificationPlanner.AdmitAsync(db, AdminNotificationKinds.PartException, id, admins, at, ct);
        }
        return new(EventEntryStatus.Ok, PartExceptions: [new(id, input.SlotId, "Pending", at)]);
    }, ct);

    /// <summary>確認待ちの申請の一覧。管理者（全体／担当）はそのイベントのすべて（理由・表示名つき）、一般の参加者は本人の分だけ。</summary>
    public Task<EventEntryResult> ListPartExceptionsAsync(AccountPasskeySession s, string eventId, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var (status, _, _, manage) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        var rows = await db.PartExceptionRequests.AsNoTracking().Where(x => x.EventId == eventId && x.Status == "Pending" && (manage || x.UserId == s.UserId))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(500).ToListAsync(ct);
        var labels = await PartLabelsAsync(db, rows.Select(x => x.SlotId).ToArray(), ct);
        var users = rows.Select(x => x.UserId).Distinct().ToArray();
        var names = manage ? await db.Users.AsNoTracking().Where(u => users.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, StringComparer.Ordinal, ct) : [];
        return new(EventEntryStatus.Ok, PartExceptions: rows.Select(x =>
        {
            var (song, part) = labels.GetValueOrDefault(x.SlotId, ("", ""));
            return new PartExceptionView(x.Id, x.SlotId, x.Status, x.CreatedAt, song, part, x.UserId == s.UserId, manage ? x.Reason : null, manage ? names.GetValueOrDefault(x.UserId, "") : null);
        }).ToArray());
    }, ct);

    /// <summary>枠Id→（曲名, パート名）。承認待ちボックスと共通。</summary>
    internal static async Task<Dictionary<string, (string Song, string Part)>> PartLabelsAsync(ApplicationDbContext db, string[] slotIds, CancellationToken ct) => slotIds.Length == 0 ? [] :
        (await (from p in db.SongParts.AsNoTracking().Where(x => slotIds.Contains(x.Id))
                join sg in db.Songs.AsNoTracking() on p.SongId equals sg.Id
                join d in db.EventPartDefinitions.AsNoTracking() on p.PartDefinitionId equals d.Id
                select new { p.Id, Song = sg.Title, Part = d.Name }).ToListAsync(ct)).ToDictionary(x => x.Id, x => (x.Song, x.Part), StringComparer.Ordinal);

    /// <summary>取り下げ（申請した本人だけ。確認待ちのときだけ）。理由は消去する。</summary>
    public Task<EventEntryResult> CancelPartExceptionAsync(AccountPasskeySession s, string eventId, string requestId, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var (status, _, _, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        var at = now.ToUnixTimeSeconds();
        var rows = await db.PartExceptionRequests.Where(x => x.Id == requestId && x.EventId == eventId && x.UserId == s.UserId && x.Status == "Pending")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Cancelled").SetProperty(x => x.Reason, "").SetProperty(x => x.DecidedAt, at), ct);
        return rows == 1 ? new(EventEntryStatus.Ok) : throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
    }, ct);

    /// <summary>
    /// 判断。担当管理者（または全体管理者）だけで、自分自身の申請は不可。承認は管理者による代理登録と同じ経路で、兼務の判定だけを外して登録する（本人への登録の通知は1回だけ）。
    /// 却下は登録を変えず、本人の受信箱へ知らせる。枠が埋まった・手続き中・曲数などの条件に合わないときは409で何も書かない（申請は確認待ちのまま）。
    /// </summary>
    public Task<EventEntryResult> DecidePartExceptionAsync(AccountPasskeySession s, string eventId, string requestId, bool approve, string? decisionReason, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var now = clock.GetUtcNow();
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: true);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        var r = await db.PartExceptionRequests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestId && x.EventId == eventId, ct) ?? throw new Abort(new(EventEntryStatus.NotFound));
        if (r.UserId == s.UserId) throw new Abort(new(EventEntryStatus.Conflict, Code: "selfDecision"));
        if (r.Status != "Pending") throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
        if (approve)
        {
            if (phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
            EventEntryResult done;
            try { done = await RegisterCoreAsync(s, r.UserId, eventId, new EventEntryInput(r.Id, phase.Id, [r.SlotId]), ct, PartExceptionApprovedReason, partException: true); }
            catch (Abort a) when (a.Result is { Status: EventEntryStatus.Invalid, Code: "subjectId" }) { throw new Abort(new(EventEntryStatus.Conflict, Code: "applicantUnavailable")); }
            // 既に本人の登録になっている（管理者が先に代理登録した等）ときは、変更なしで申請だけを承認済みにする。
            if (done.Results!.Single().Status is not (Registered or Already)) throw new Abort(new(EventEntryStatus.Conflict, Code: "slotUnavailable", Results: done.Results));
        }
        var at = now.ToUnixTimeSeconds();
        var state = approve ? "Approved" : "Rejected";
        if (await db.PartExceptionRequests.Where(x => x.Id == requestId && x.Status == "Pending")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, state).SetProperty(x => x.Reason, "").SetProperty(x => x.DecidedAt, at).SetProperty(x => x.DecidedBy, s.UserId), ct) != 1)
            throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
        var (song, part) = (await PartLabelsAsync(db, [r.SlotId], ct)).GetValueOrDefault(r.SlotId, ("", ""));
        var what = song.Length > 0 ? "「" + AuditDetailText.Name(song, "曲") + "：" + AuditDetailText.Name(part, "パート") + "」" : "演奏パート";
        ApprovalRecordWriter.Add(db, ApprovalRecordWriter.PartException, r.Id, eventId, r.UserId, s.UserId, approve, r.CreatedAt, at,
            "イベント「" + AuditDetailText.Name(e!.Title, "イベント") + "」の" + what + "の兼務の例外", r.Reason, decisionReason);
        await db.SaveChangesAsync(ct);
        if (!approve)
            await InboxNotifications.AddAsync(db, PartExceptionDecisionKind, r.Id, [r.UserId], RegistrationNotices.QuotedTitle(e.Title) + "の兼務の例外の申請が却下されました",
                $"イベント「{e.Title}」の{what}を追加で兼ねる申請は却下されました。いまの登録はそのままです。詳しくは運営へご相談ください。", at, ct);
        return new(EventEntryStatus.Ok, PartExceptions: [new(r.Id, r.SlotId, state, r.CreatedAt)]);
    }, ct);
}
