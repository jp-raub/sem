using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>管理者による代理の観覧申込み（QNT44=B）。<c>operationId</c>・<c>subjectId</c>・<c>phaseId</c>・<c>reason</c> の4項目だけ。</summary>
public sealed record ProxySpectateInput(string OperationId, string SubjectId, string PhaseId, string Reason);

public static class ProxySpectateRules
{
    static readonly string[] Required = ["operationId", "subjectId", "phaseId", "reason"];

    static string? Text(JsonElement e) { if (e.ValueKind != JsonValueKind.String) return null; try { return e.GetString(); } catch (InvalidOperationException) { return null; } }
    static bool Clean(string s) => s.All(c => !char.IsControl(c) && !char.IsSurrogate(c) || char.IsSurrogate(c));

    /// <summary>項目は4つだけ（余分・重複・欠落は <c>body</c>）。通知の有無を変える項目は無い。<c>reason</c> はtrim後1〜500コードポイント。</summary>
    public static ProxySpectateInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Required.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Required.Length || !Required.All(f => properties.Any(p => p.Name == f)))
            throw new EventEntryInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var op = Text(P("operationId")) is { Length: 36 } o && Guid.TryParseExact(o, "D", out var g) && g != Guid.Empty ? g.ToString("D") : throw new EventEntryInputException("operationId");
        var subject = Text(P("subjectId")) is { Length: >= 1 and <= EventEntryRules.IdMax } s && Clean(s) ? s : throw new EventEntryInputException("subjectId");
        var phase = Text(P("phaseId")) is { Length: >= 1 and <= EventEntryRules.IdMax } p && Clean(p) ? p : throw new EventEntryInputException("phaseId");
        var reason = Text(P("reason"))?.Trim();
        if (reason is null || reason.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || reason.EnumerateRunes().Count() is < 1 or > EventEntryRules.ReasonMax) throw new EventEntryInputException("reason");
        return new ProxySpectateInput(op, subject, phase, reason);
    }
}

public sealed partial class EventEntryService
{
    /// <summary>代理の観覧申込みの監査 Action。ActorId＝操作した管理者。キャンセル待ちに並んだときは <see cref="EventWaitlistService.WaitRegisteredAction"/>。</summary>
    public const string ProxySpectatorAction = "SpectatorRegisteredByProxy";
    const string ProxySpectateKeyPrefix = "psp:";

    static string ProxySpectateHash(ProxySpectateInput i) => H("proxySpectate\n" + H(i.SubjectId) + "\n" + H(i.PhaseId) + "\n" + H(i.Reason));

    /// <summary>
    /// 管理者（全体／担当）が本人に代わって観覧申込みをする。権限・対象者の再確認・冪等・フェーズ・演奏者／申込み済み／キャンセル待ち済みの409・人数上限とキャンセル待ちは、
    /// 本人の観覧申込み（<c>SpectateCoreAsync</c>）と同じ規則。回答・コメントは扱わない（代理の回答更新は別の操作）。本人の受信箱・Push・メール（確定／キャンセル待ちの受付）を
    /// 同じトランザクションで積む。取り消しは既存の管理者による解除（<see cref="EventReleaseService"/> の観覧申込みの削除）。
    /// </summary>
    public Task<EventEntryResult> ProxySpectateAsync(AccountPasskeySession s, string eventId, ProxySpectateInput input, CancellationToken ct) =>
        InTransactionAsync(() => ProxySpectateCoreAsync(s, eventId, input, ct), ct);

    async Task<EventEntryResult> ProxySpectateCoreAsync(AccountPasskeySession s, string eventId, ProxySpectateInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct, requireManage: true);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventEntryStatus.Unprocessable));
        var actor = s.UserId; var subject = input.SubjectId;
        // 対象者の再確認：有効・メール確認済み・メールあり・操作者本人でない。不明・停止中・未確認・メールなし・本人は区別しない。
        var subjectName = subject == actor ? null : await ProxyRegistrationUsers.SubjectNameAsync(db, subject, ct);
        if (subjectName is null) throw new Abort(new(EventEntryStatus.Invalid, Code: "subjectId"));

        var key = ProxySpectateKeyPrefix + H(actor + "|" + eventId + "|" + input.OperationId);
        var hash = ProxySpectateHash(input);
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != actor || previous.SubjectId != subject || previous.Kind != "Spectate") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            return new(EventEntryStatus.Ok, Waitlisted: previous.ResultJson == WaitlistedResultJson);
        }

        if (phase.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom") throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));
        if (await IsPerformerAsync(eventId, subject, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "performer"));
        if (await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == subject, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "already"));
        if (await db.EventSpectatorWaits.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == subject, ct)) throw new Abort(new(EventEntryStatus.Conflict, Code: "waiting"));
        var waitlisted = false;
        if (e!.Capacity is { } capacity && await PeopleAsync(eventId, ct) >= capacity)
        {
            if (!e.WaitlistEnabled) throw new Abort(new(EventEntryStatus.Conflict, Code: "capacity"));
            if (!EventWaitlistService.Open(e, now)) throw new Abort(new(EventEntryStatus.Conflict, Code: "waitlistClosed"));
            waitlisted = true;
        }

        var at = now.ToUnixTimeSeconds();
        var stamp = ProfileQrService.Format(now);
        if (waitlisted)
        {
            var last = await db.EventSpectatorWaits.AsNoTracking().Where(x => x.EventId == eventId).MaxAsync(x => (long?)x.Sequence, ct) ?? 0;
            db.EventSpectatorWaits.Add(new EventSpectatorWait { EventId = eventId, UserId = subject, Sequence = last + 1, RegisteredAt = stamp, RegisteredBy = actor });
        }
        else db.EventSpectators.Add(new EventSpectator { EventId = eventId, UserId = subject, RegisteredAt = stamp, RegisteredBy = actor });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();

        await BumpParticipantAsync(eventId, subject, ct);
        db.RegistrationOperations.Add(new RegistrationOperation
        {
            Id = key, EventId = eventId, ActorId = actor, SubjectId = subject, PhaseId = phase.Id, Kind = "Spectate", Reason = input.Reason,
            At = stamp, RequestHash = hash, ResultJson = waitlisted ? WaitlistedResultJson : "[]"
        });
        // 監査：操作の事実と理由だけ（対象者の名前・メール・内部IDは書かない）。
        db.Audits.Add(new Audit
        {
            Id = key + "#0", ActorId = actor, Action = waitlisted ? EventWaitlistService.WaitRegisteredAction : ProxySpectatorAction, EntityId = eventId, At = at,
            Detail = AuditDetailText.Summary((waitlisted ? "代理によるキャンセル待ちの受付" : "代理による観覧申込み") + "：理由＝" + AuditDetailText.Reason(input.Reason))
        });
        var expected = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        // 本人の受信箱・Push・メール（操作したのは管理者なので、本人の端末は除かない）。同じトランザクション。
        await RegistrationNotices.AddSimpleAsync(db, protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), e, waitlisted ? RegistrationNotices.SpectatorWaitingKind : RegistrationNotices.SpectatorConfirmedKind, key, key, subject, now, null, ct);
        await db.SaveChangesAsync(ct); // メールの送信待ち（RegistrationMailItems）は追加だけで保存しないため、ここで同じコミットへ入れる
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, Waitlisted: waitlisted);
    }
}
