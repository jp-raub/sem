using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>取り消しの申請1件の表示用。<c>Reason</c>・<c>DisplayName</c>・曲名・パート名は担当管理者（または全体管理者）にだけ返す。</summary>
public sealed record SelfReleaseRequestView(string Id, string Target, string Status, long CreatedAt, string? Reason = null, string? DisplayName = null, string? SongTitle = null, string? PartName = null, bool Mine = false, bool SelfApprovable = false)
{
    /// <summary>応答の形。管理権限があるときだけ、理由・表示名・曲名・パート名を含める。</summary>
    public object ToJson(bool manage) => manage
        ? new { id = Id, target = Target, status = Status, createdAt = CreatedAt, reason = Reason, displayName = DisplayName, songTitle = SongTitle, partName = PartName, mine = Mine, selfApprovable = SelfApprovable }
        : new { id = Id, target = Target, status = Status, createdAt = CreatedAt };
}

/// <summary>
/// 本人による登録の取り消し（申請→承認）。参加者は自分の演奏枠・観覧のみの申込みの取り消しを、<b>理由を書いて申請</b>する（<c>POST /api/ui/events/{id}/my-releases</c>）。
/// 演奏パートの取り消しは、そのイベントの担当管理者（または全体管理者）が承認したとき（<see cref="DecideSelfReleaseAsync"/>）に初めて確定する。申請しただけでは登録は何も変わらない。観覧のみの取り消しは承認不要で、申請と同時に即時に確定する（承認待ちに残らない）。
/// 申請できる条件：①イベントごとの設定（<c>SessionEvents.SelfReleaseAllowed</c>。イベント概要で設定。既定は許可しない＝409 selfReleaseDisabled）②受付フェーズ（Custom）の間だけ（画面のフェーズと違えば phaseChanged、Custom以外は phaseClosed）
/// ③対象は常に操作者本人の登録だけ（他人の枠・存在しない枠・削除済みの枠が1つでも含まれれば全件拒否＝409 assignmentChanged）。対象ごとに1申請（<c>SelfReleaseRequests</c>。確認待ちは本人×イベント×対象で1件まで＝重複は409 requestPending）。
/// 冪等性（migrationなし）：申請Id＝<c>"srr:" + H(本人|イベント|operationId|対象)</c>。同じ operationId の再送は保存済みの申請をそのまま返す。
/// 確定は <see cref="ConfirmSelfReleaseAsync"/>（取り消しが実際に確定する唯一の場所。管理者の解除と同じ <see cref="EventReleaseService.ApplyAsync"/> を通り、枠・観覧の削除・操作記録・解除メール・参加状態・監査を同じトランザクションで書く）。
/// 空いた枠・観覧の繰り上げ（キャンセル待ち）は <see cref="EventReleaseService.ApplyAsync"/> の末尾から呼ばれるので、ここで足すことはない。
/// 申請の理由は判断（承認・却下）または取り下げのときに空文字へ消去する。申請・判断の通知：申請→担当管理者（受信箱・Push・メール。担当管理者がいなければ全体管理者）、判断→申請した本人の受信箱。
/// </summary>
public sealed partial class EventEntryService
{
    public const string SelfReleaseTargetSpectator = "spectator";

    static string SelfReleaseRequestId(string me, string eventId, string operationId, string target) => "srr:" + H("selfReleaseRequest\n" + me + "\n" + eventId + "\n" + operationId + "\n" + target);

    public Task<EventEntryResult> SelfReleaseAsync(AccountPasskeySession s, string eventId, EventSelfReleaseInput input, CancellationToken ct) =>
        InTransactionAsync(() => SelfReleaseCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> SelfReleaseCoreAsync(AccountPasskeySession s, string eventId, EventSelfReleaseInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 本人・イベント・閲覧権限の再確認と保存データの判定
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;
        var targets = input.SlotIds.Order(StringComparer.Ordinal).Concat(input.Spectator ? [SelfReleaseTargetSpectator] : []).ToArray();
        var ids = targets.ToDictionary(t => t, t => SelfReleaseRequestId(me, eventId, input.OperationId, t), StringComparer.Ordinal);

        // 3 冪等：同じ（本人, イベント, operationId, 対象）の申請があれば保存済みの結果を返す（許可やフェーズが後で変わっても同じ結果）。
        var idList = ids.Values.ToArray();
        var existing = await db.SelfReleaseRequests.AsNoTracking().Where(x => idList.Contains(x.Id)).ToListAsync(ct);
        if (existing.Count > 0)
        {
            if (existing.Count != targets.Length || existing.Any(x => x.UserId != me || x.EventId != eventId)) throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, SelfRequests: existing.Select(x => new SelfReleaseRequestView(x.Id, x.Target, x.Status, x.CreatedAt)).ToArray());
        }

        // 3b イベントごとの設定（管理者がイベント概要で設定。既定は許可しない＝運営へ相談）。閲覧権限の確認（不明・Hiddenは404）より後、保存済みの結果の再送より後。
        if (!e!.SelfReleaseAllowed) throw new Abort(new(EventEntryStatus.Conflict, Code: "selfReleaseDisabled"));

        // 4 フェーズ：画面が見ていた有効フェーズと現在が違えば phaseChanged。申請は受付フェーズ（Custom）の間だけ（曲数上限MaxPicksは問わない）。
        if (phase.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom") throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 5 対象照合：本人の枠・観覧だけ。他人の枠・空き・存在しない・他イベント・削除済みの曲／定義は全件拒否（どれかを区別して返さない）。
        if (input.SlotIds.Length > 0)
        {
            var songIds = (await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var definitionIds = (await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var rows = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && input.SlotIds.Contains(x.Id))
                .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
            var rejected = input.SlotIds.Where(id => !rows.TryGetValue(id, out var row) || !songIds.Contains(row.SongId) || !definitionIds.Contains(row.PartDefinitionId) || row.AssignedUserId != me).ToList();
            if (rejected.Count > 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: rejected.Order(StringComparer.Ordinal).ToArray()));
        }
        if (input.Spectator && !await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: []));

        // 6 確認待ちの重複（同じ本人×イベント×対象）は申請できない。
        if (await db.SelfReleaseRequests.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me && x.Status == "Pending" && targets.Contains(x.Target), ct))
            throw new Abort(new(EventEntryStatus.Conflict, Code: "requestPending"));

        // 7 申請を書く。観覧のみの取り消しは承認なしで即時に確定する（申請は承認済みとして記録し、理由は消去）。演奏パートの取り消しは確認待ちにして登録は変えない。
        var at = now.ToUnixTimeSeconds();
        var views = new List<SelfReleaseRequestView>();
        var pendingSlots = 0;
        string? firstPendingId = null;
        foreach (var t in targets)
        {
            // 観覧のみの取り消しで理由が空のときは、操作記録・解除メール用の固定の文を使う（即時に確定し、申請の理由は消去する）。
            var req = new SelfReleaseRequest { Id = ids[t], EventId = eventId, UserId = me, Target = t, Reason = t == SelfReleaseTargetSpectator && input.Reason.Length == 0 ? "本人による観覧の取り消し" : input.Reason, Status = "Pending", CreatedAt = at };
            if (t == SelfReleaseTargetSpectator)
            {
                var applied = await ConfirmSelfReleaseAsync(db, protection, e, phase, req, me, now, ct, s.SessionHash);
                if (applied.Status == EventReleaseStatus.Conflict) throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: applied.SlotIds));
                if (applied.Status != EventReleaseStatus.Ok) throw new Abort(new(EventEntryStatus.Failed));
                req.Status = "Approved"; req.Reason = ""; req.DecidedAt = at; req.DecidedBy = me;
            }
            else { pendingSlots++; firstPendingId ??= ids[t]; }
            db.SelfReleaseRequests.Add(req);
            views.Add(new(ids[t], t, req.Status, at));
        }
        await db.SaveChangesAsync(ct);
        if (pendingSlots > 0)
        {
            await NotifyEventAdminsAsync(e, me, pendingSlots, false, now, firstPendingId!, ct);
            await RegistrationNotices.AddSimpleAsync(db, protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), e, RegistrationNotices.ReleaseRequestedKind, firstPendingId!, null, me, now, s.SessionHash, ct);
            await db.SaveChangesAsync(ct); // メールの送信待ち（RegistrationMailItems）は追加だけで保存しないため、ここで同じコミットへ入れる
            db.ChangeTracker.Clear(); // 本人へ申請の受付（受信箱とPush。操作した端末を除く）
        }
        return new(EventEntryStatus.Ok, SelfRequests: views.ToArray());
    }

    /// <summary>申請の通知：そのイベントの担当管理者と全体管理者（申請した本人を除く）。担当管理者がいても全体管理者へ届ける（承認待ちボックスから判断できるため）。受信箱へは常に、Push・メールは既定（Pushのみ）。</summary>
    async Task NotifyEventAdminsAsync(SessionEvent e, string me, int slots, bool spectator, DateTimeOffset now, string businessId, CancellationToken ct)
    {
        var admins = await db.Users.AsNoTracking().Where(u => u.Enabled && u.Id != me && (u.IsAdmin || db.EventAdmins.Any(a => a.EventId == e.Id && a.UserId == u.Id))).Select(u => u.Id).ToListAsync(ct);
        if (admins.Count == 0) return;
        var name = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? "";
        var what = string.Join("・", new[] { slots > 0 ? $"演奏パート{slots}件" : null, spectator ? "観覧の申込み" : null }.Where(x => x is not null));
        var at = now.ToUnixTimeSeconds();
        await InboxNotifications.AddAsync(db, AdminNotificationKinds.SelfRelease, businessId, admins, "登録の取り消しの申請が届きました",
            $"{name} さんが、イベント「{e.Title}」の{what}の取り消しを申請しました。「承認待ちボックス」（担当管理者はイベントの画面）で理由を確認して、承認または却下してください。", at, ct);
        await AdminNotificationPlanner.AdmitAsync(db, AdminNotificationKinds.SelfRelease, businessId, admins, at, ct);
    }

    /// <summary>
    /// 取り消しの確定（承認したときの書込み。<b>取り消しが実際に確定する唯一の場所</b>）。申請の対象が今も申請者の登録のときだけ変える（枠が別の人に変わっている・観覧が既に無い場合は変更なし＝<c>already</c>）。
    /// 管理者による解除と同じ <see cref="EventReleaseService.ApplyAsync"/> を通る（操作者＝承認した管理者、対象者＝申請者、理由＝申請の理由。解除メールは申請者へ）。呼び出し側のBEGIN IMMEDIATEのトランザクション内で呼ぶ。
    /// </summary>
    internal static async Task<EventReleaseResult> ConfirmSelfReleaseAsync(ApplicationDbContext db, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, SessionEvent e, EventPhase phase, SelfReleaseRequest r, string approverId, DateTimeOffset now, CancellationToken ct, string? actorSessionHash = null)
    {
        var slotOutcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var spectatorOutcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var songOf = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r.Target == SelfReleaseTargetSpectator)
            spectatorOutcome[r.UserId] = await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == e.Id && x.UserId == r.UserId, ct) ? "removed" : "already";
        else
        {
            var row = await db.SongParts.AsNoTracking().Where(x => x.Id == r.Target && x.EventId == e.Id).Select(x => new { x.SongId, x.AssignedUserId }).SingleOrDefaultAsync(ct);
            slotOutcome[r.Target] = row is not null && row.AssignedUserId == r.UserId ? "released" : "already";
            songOf[r.Target] = row?.SongId ?? e.Id;
        }
        var items = slotOutcome.Select(x => new EventReleaseItem("slot", x.Key, null, x.Value)).Concat(spectatorOutcome.Select(x => new EventReleaseItem("spectator", null, x.Key, x.Value))).ToArray();
        if (!slotOutcome.Values.Contains("released") && !spectatorOutcome.Values.Contains("removed")) return new(EventReleaseStatus.Ok, items);
        var batch = new ReleaseBatch(r.Reason, slotOutcome.Keys.Select(id => new ReleaseSlot(id, r.UserId)).ToArray(), spectatorOutcome.Keys.ToArray());
        var prefix = SelfReleaseKeyPrefix + H("approve|" + r.Id);
        return await EventReleaseService.ApplyAsync(db, protection, e, phase, approverId, prefix, H("selfReleaseApprove\n" + r.Id), now, new EventReleaseInput(r.Id, [batch]), slotOutcome, spectatorOutcome, songOf,
            "本人の申請による取り消し（承認）", ct, actorSessionHash: actorSessionHash);
    }

    const string SelfReleaseKeyPrefix = "slf:";

    /// <summary>申請の一覧。担当管理者・全体管理者はそのイベントの確認待ちすべて（理由・表示名・曲名・パート名つき）、一般の参加者は本人の確認待ちだけ（理由・名前なし）。</summary>
    public async Task<EventEntryResult> ListSelfReleaseRequestsAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, e, _, manage) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
            if (status != EventEntryStatus.Ok) return new(status);
            var q = db.SelfReleaseRequests.AsNoTracking().Where(x => x.EventId == eventId && x.Status == "Pending");
            if (!manage) q = q.Where(x => x.UserId == s.UserId);
            var rows = await q.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(500).ToListAsync(ct);
            var views = new List<SelfReleaseRequestView>();
            if (!manage) views = rows.Select(x => new SelfReleaseRequestView(x.Id, x.Target, x.Status, x.CreatedAt)).ToList();
            else
            {
                var userIds = rows.Select(x => x.UserId).Distinct().ToArray();
                var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, StringComparer.Ordinal, ct);
                var slotIds = rows.Where(x => x.Target != SelfReleaseTargetSpectator).Select(x => x.Target).ToArray();
                var parts = await (from p in db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && slotIds.Contains(x.Id))
                                   join sg in db.Songs.AsNoTracking() on p.SongId equals sg.Id
                                   join d in db.EventPartDefinitions.AsNoTracking() on p.PartDefinitionId equals d.Id
                                   select new { p.Id, Song = sg.Title, Part = d.Name }).ToDictionaryAsync(x => x.Id, StringComparer.Ordinal, ct);
                var sole = rows.Any(x => x.UserId == s.UserId) && await OnlyRequesterCanApproveAsync(db, eventId, s.UserId, ct);
                foreach (var x in rows)
                {
                    parts.TryGetValue(x.Target, out var pt);
                    views.Add(new(x.Id, x.Target, x.Status, x.CreatedAt, x.Reason, names.GetValueOrDefault(x.UserId, ""), pt?.Song, pt?.Part, x.UserId == s.UserId, x.UserId == s.UserId && sole));
                }
            }
            await snapshot.CommitAsync(ct);
            return new(EventEntryStatus.Ok, SelfRequests: views.ToArray());
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { return new(EventEntryStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>申請の取り下げ（申請した本人だけ。確認待ちのときだけ）。理由は消去する。</summary>
    public Task<EventEntryResult> CancelSelfReleaseRequestAsync(AccountPasskeySession s, string eventId, string requestId, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var (status, _, _, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
            if (status != EventEntryStatus.Ok) throw new Abort(new(status));
            var at = now.ToUnixTimeSeconds();
            var rows = await db.SelfReleaseRequests.Where(x => x.Id == requestId && x.EventId == eventId && x.UserId == s.UserId && x.Status == "Pending")
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Cancelled").SetProperty(x => x.Reason, "").SetProperty(x => x.DecidedAt, at), ct);
            if (rows != 1) throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
            return new EventEntryResult(EventEntryStatus.Ok);
        }, ct);

    /// <summary>
    /// 申請者本人のほかに、このイベントの申請を承認できる管理者（有効・メール確認済みの全体管理者、またはこのイベントの担当管理者）がいないとき true（QEX3=B）。
    /// 申請者本人が管理者であることは、呼び出し側（判断・一覧とも管理権限の確認済み）が前提にする。
    /// </summary>
    internal static async Task<bool> OnlyRequesterCanApproveAsync(ApplicationDbContext db, string eventId, string requesterId, CancellationToken ct) =>
        !await db.Users.AsNoTracking().AnyAsync(u => u.Id != requesterId && u.Enabled && u.EmailConfirmed
            && (u.IsAdmin || db.EventAdmins.Any(a => a.EventId == eventId && a.UserId == u.Id)), ct);

    /// <summary>
    /// 申請の判断。担当管理者（または全体管理者）だけ。承認すると <see cref="ConfirmSelfReleaseAsync"/> で取り消しが確定し、却下すると登録は変わらない。どちらも理由を消去し、申請者の受信箱へ結果を知らせる（同じトランザクション）。
    /// 確認待ちでなければ409 notPending（二重判断・取り下げ後）。枠が既に別の人・観覧が既に無いときは、承認しても変更なしで申請だけ承認済みになる（結果は <c>already</c>）。
    /// </summary>
    public Task<EventEntryResult> DecideSelfReleaseAsync(AccountPasskeySession s, string eventId, string requestId, bool approve, CancellationToken ct, string? decisionReason = null) =>
        InTransactionAsync(async () =>
        {
            var now = clock.GetUtcNow();
            var (status, e, phase, manage) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: true);
            if (status != EventEntryStatus.Ok || !manage) throw new Abort(new(status == EventEntryStatus.Ok ? EventEntryStatus.NotFound : status));
            var r = await db.SelfReleaseRequests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestId && x.EventId == eventId, ct);
            if (r is null) throw new Abort(new(EventEntryStatus.NotFound));
            // 管理者は、自分自身の取り消し申請を承認も却下もできない（申請はできる）。全体管理者・担当管理者のどちらにも当てはめ、何も書かない。
            // 例外（QEX3=B）：申請者以外にこのイベントを承認できる管理者（有効な全体管理者・担当管理者）がいないときだけ、承認に限り自分で承認できる。却下は常にできない（取り下げを使う）。
            var selfApproved = false;
            if (r.UserId == s.UserId)
            {
                if (!approve || !await OnlyRequesterCanApproveAsync(db, eventId, s.UserId, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "selfDecision"));
                selfApproved = true;
            }
            if (r.Status != "Pending") throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
            if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
            EventReleaseItem[]? items = null;
            if (approve)
            {
                var applied = await ConfirmSelfReleaseAsync(db, protection, e!, phase, r, s.UserId, now, ct);
                if (applied.Status == EventReleaseStatus.Conflict) throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: applied.SlotIds));
                if (applied.Status != EventReleaseStatus.Ok) throw new Abort(new(EventEntryStatus.Failed));
                items = applied.Items;
            }
            var at = now.ToUnixTimeSeconds();
            var state = approve ? "Approved" : "Rejected";
            var rows = await db.SelfReleaseRequests.Where(x => x.Id == requestId && x.Status == "Pending")
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, state).SetProperty(x => x.Reason, "").SetProperty(x => x.DecidedAt, at).SetProperty(x => x.DecidedBy, s.UserId), ct);
            if (rows != 1) throw new Abort(new(EventEntryStatus.Conflict, Code: "notPending"));
            var what = r.Target == SelfReleaseTargetSpectator ? "観覧の申込み" : "演奏パート";
            var changed = items?.Any(i => i.Status is "released" or "removed") == true;
            ApprovalRecordWriter.Add(db, ApprovalRecordWriter.SelfRelease, r.Id, eventId, r.UserId, s.UserId, approve, r.CreatedAt, at,
                "イベント「" + AuditDetailText.Name(e!.Title, "イベント") + "」の" + what + "の取り消し" + (selfApproved ? "・自己承認（ほかに承認者なし）" : ""), r.Reason, decisionReason);
            await InboxNotifications.AddAsync(db, "self-release-decision", r.Id, [r.UserId], RegistrationNotices.QuotedTitle(e!.Title) + (approve ? "の登録の取り消しが承認されました" : "の登録の取り消しが却下されました"),
                approve ? (changed ? $"イベント「{e!.Title}」の{what}の取り消しが承認され、登録を取り消しました。" : $"イベント「{e!.Title}」の{what}の取り消しが承認されましたが、登録は既に変わっていたため変更はありません。")
                        : $"イベント「{e!.Title}」の{what}の取り消しは却下されました。登録はそのままです。詳しくは運営へご相談ください。", at, ct);
            return new EventEntryResult(EventEntryStatus.Ok, ReleaseItems: items, SelfRequests: [new SelfReleaseRequestView(r.Id, r.Target, state, r.CreatedAt)]);
        }, ct);
}
