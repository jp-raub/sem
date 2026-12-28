using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人による登録の取り消し（自分の演奏枠・観覧のみの申込みを自分で解除する。<c>POST /api/ui/events/{id}/my-releases</c>）。
/// 権限は演奏登録・観覧申込みと同じ閲覧権限（不明・Hidden非管理者は同じNotFound）で、対象は常に操作者本人の登録だけ（他人の枠は取り消せない）。
/// 書込み部は管理者による解除（<see cref="EventReleaseService.ApplyAsync"/>）と共有する（枠の条件付き更新・観覧の削除・操作記録・参加状態・監査を同じトランザクションで）。
/// 違い：⓪イベントごとの許可設定（<c>SessionEvents.SelfReleaseAllowed</c>。既定は許可しない）が許可のときだけ（不許可は409 selfReleaseDisabled）①受付フェーズ（Custom）の間だけ（画面のフェーズと違えば phaseChanged、Custom以外は phaseClosed）②解除メール・通知は積まない（本人の操作のため）
/// ③理由は受け取らず、操作記録の Reason は固定語、監査の Detail は「本人による枠の取り消し：理由＝本人の操作」（操作者＝本人で、管理者の解除と区別できる）。
/// 冪等性（migrationなし）：<c>RegistrationOperations.Id = "slf:" + H(本人|イベント|operationId) + "/" + n</c>・Kind は Release／RemoveSpectator（管理者の解除と同形式。行0に全項目の結果）。
/// 変更が1件も無い要求（全て空き・観覧なし）は何も記録しない。他人の枠・存在しない枠・削除済みの枠が1つでも含まれれば全件拒否（409 assignmentChanged）。
/// </summary>
public sealed partial class EventEntryService
{
    public const string SelfReleaseReason = "本人の操作";
    const string SelfReleaseKeyPrefix = "slf:";

    static string SelfReleaseHash(EventSelfReleaseInput i) =>
        H("selfRelease\n" + i.PhaseId + "\n" + string.Join("\n", i.SlotIds.Order(StringComparer.Ordinal)) + "\n" + (i.Spectator ? "S" : "-"));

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

        // 3 冪等：同じ（本人, イベント, operationId）の記録があれば、内容が一致するときだけ保存済みの結果を返す（フェーズが変わった後の再送でも同じ結果）。
        var prefix = SelfReleaseKeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = SelfReleaseHash(input);
        var lower = prefix + "/"; var upper = prefix + "0"; // '/'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id.CompareTo(lower) >= 0 && o.Id.CompareTo(upper) < 0).ToListAsync(ct);
        previous = previous.Where(o => o.Id.StartsWith(lower, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(o => o.RequestHash != hash || o.EventId != eventId || o.ActorId != me || o.SubjectId != me || o.Kind is not ("Release" or "RemoveSpectator")) ||
                previous.SingleOrDefault(o => o.Id == lower + "0") is not { } first) throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            var stored = JsonSerializer.Deserialize<EventReleaseItem[]>(first.ResultJson, ResultOptions);
            if (stored is null || stored.Length == 0) throw new Abort(new(EventEntryStatus.Failed));
            return new(EventEntryStatus.Ok, ReleaseItems: stored);
        }

        // 3b イベントごとの許可設定（管理者が設定。既定は許可しない＝運営へ相談）。許可していなければ何も書かずに selfReleaseDisabled。
        // 閲覧権限の確認（不明・Hiddenは404）より後、保存済みの結果の再送より後（許可が後で外されても、成功済みの同じ操作番号の再送は同じ結果を返す）。
        if (!e!.SelfReleaseAllowed) throw new Abort(new(EventEntryStatus.Conflict, Code: "selfReleaseDisabled"));

        // 4 フェーズ：画面が見ていた有効フェーズと現在が違えば phaseChanged。取り消しは受付フェーズ（Custom）の間だけ（曲数上限MaxPicksは問わない）。
        if (phase.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom") throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 5 対象照合：本人の枠は released、空きは already、他人の枠・存在しない・他イベント・削除済みの曲／定義は全件拒否（どれかを区別して返さない）。
        var slotOutcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var songOf = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.SlotIds.Length > 0)
        {
            var songIds = (await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var definitionIds = (await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var rows = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && input.SlotIds.Contains(x.Id))
                .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
            var rejected = new List<string>();
            foreach (var slotId in input.SlotIds)
            {
                if (!rows.TryGetValue(slotId, out var row) || !songIds.Contains(row.SongId) || !definitionIds.Contains(row.PartDefinitionId)) rejected.Add(slotId);
                else if (row.AssignedUserId is null) { slotOutcome[slotId] = "already"; songOf[slotId] = row.SongId; }
                else if (row.AssignedUserId != me) rejected.Add(slotId);
                else { slotOutcome[slotId] = "released"; songOf[slotId] = row.SongId; }
            }
            if (rejected.Count > 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: rejected.Order(StringComparer.Ordinal).ToArray()));
        }
        var spectatorOutcome = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.Spectator)
            spectatorOutcome[me] = await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct) ? "removed" : "already";

        var batch = new ReleaseBatch(SelfReleaseReason, input.SlotIds.Select(id => new ReleaseSlot(id, me)).ToArray(), input.Spectator ? [me] : []);
        var releaseInput = new EventReleaseInput(input.OperationId, [batch]);

        // 6 変更が無ければ何も書かない（操作記録・監査も無し）。項目別の結果は要求順（枠 → 観覧）。
        if (!slotOutcome.Values.Contains("released") && !spectatorOutcome.Values.Contains("removed"))
            return new(EventEntryStatus.Ok, ReleaseItems: Items(input, slotOutcome, spectatorOutcome, me));

        // 7 書込み（管理者による解除と共有。解除メールは積まない）。失敗は全体を巻き戻す。
        var applied = await EventReleaseService.ApplyAsync(db, protection, e!, phase, me, prefix, hash, now, releaseInput, slotOutcome, spectatorOutcome, songOf, "本人による枠の取り消し", ct, mail: false);
        if (applied.Status == EventReleaseStatus.Conflict) throw new Abort(new(EventEntryStatus.Conflict, Code: "assignmentChanged", SlotIds: applied.SlotIds));
        if (applied.Status != EventReleaseStatus.Ok) throw new Abort(new(EventEntryStatus.Failed));

        // 8 担当管理者へ即時通知（QSR1=B）。同じトランザクション（失敗すれば取り消しごと巻き戻る）。実際に変わった件数があるときだけ。受信箱は常に届き、メール・Pushは既定（Pushのみ）。
        await NotifyEventAdminsAsync(e!, me, applied.Items, now, prefix, ct);
        return new(EventEntryStatus.Ok, ReleaseItems: applied.Items);
    }

    async Task NotifyEventAdminsAsync(SessionEvent e, string me, IReadOnlyCollection<EventReleaseItem> items, DateTimeOffset now, string businessId, CancellationToken ct)
    {
        var slots = items.Count(i => i.Kind == "slot" && i.Status == "released");
        var spectator = items.Any(i => i.Kind == "spectator" && i.Status == "removed");
        if (slots == 0 && !spectator) return;
        var admins = await db.Users.AsNoTracking().Where(u => u.Enabled && u.Id != me && db.EventAdmins.Any(a => a.EventId == e.Id && a.UserId == u.Id)).Select(u => u.Id).ToListAsync(ct);
        if (admins.Count == 0) return;
        var name = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? "";
        var what = string.Join("・", new[] { slots > 0 ? $"演奏パート{slots}件" : null, spectator ? "観覧の申込み" : null }.Where(x => x is not null));
        var at = now.ToUnixTimeSeconds();
        await InboxNotifications.AddAsync(db, AdminNotificationKinds.SelfRelease, businessId, admins, "参加者が登録を取り消しました",
            $"{name} さんが、イベント「{e.Title}」の{what}を自分で取り消しました。イベントの画面で現在の登録を確認してください。", at, ct);
        await AdminNotificationPlanner.AdmitAsync(db, AdminNotificationKinds.SelfRelease, businessId, admins, at, ct);
    }

    static EventReleaseItem[] Items(EventSelfReleaseInput input, Dictionary<string, string> slotOutcome, Dictionary<string, string> spectatorOutcome, string me) =>
        input.SlotIds.Select(id => new EventReleaseItem("slot", id, null, slotOutcome[id]))
            .Concat(input.Spectator ? [new EventReleaseItem("spectator", null, me, spectatorOutcome[me])] : []).ToArray();
}
