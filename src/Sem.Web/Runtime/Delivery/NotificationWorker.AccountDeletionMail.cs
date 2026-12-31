using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// アカウント削除の完了メール（<c>AccountDeletionMails</c>。QNT21）。ロールバックの知らせのメール（<see cref="RunRollbackMailAsync"/>）と同じ流儀：1件ずつ条件付きUPDATEで claim →
/// 復号して送信 → <b>結果が確定した行は、成功・恒久失敗・期限切れのどれでも行ごと消す</b>（暗号化した宛先を長く持たない）。SMTP未設定は試行を消費せず1分後へ、一時失敗は 1・5・15・60分で再試行し、
/// 作成から7日（<see cref="AccountDeletionMailer.Window"/>）で期限切れとして消す。復号できない行（鍵の入れ替わり等）も送れないので消す。宛先・本文はログ・例外・保存列へ出さない。
/// </summary>
public sealed partial class NotificationWorker
{
    static IQueryable<AccountDeletionMail> DeletionMails(ApplicationDbContext db) => db.Set<AccountDeletionMail>();

    async Task<int> RunAccountDeletionMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await DeletionMails(db).Where(d => d.Expires <= now).ExecuteDeleteAsync(ct); // 期限切れは送らずに消す
            await DeletionMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts >= MaxAttempts).ExecuteDeleteAsync(ct);
            await DeletionMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
            claimed = [];
            var ids = await DeletionMails(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                .OrderBy(d => d.Due).ThenBy(d => d.RequestId).Select(d => d.RequestId).Take(EventMailClaimMax).ToListAsync(ct);
            foreach (var id in ids)
            {
                var claim = Guid.NewGuid().ToString("N");
                var changed = await DeletionMails(db).Where(d => d.RequestId == id && d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                        .SetProperty(d => d.LeaseUntil, (long?)(now + LeaseSeconds)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
                if (changed == 1) claimed.Add((id, claim));
            }
        }
        foreach (var item in claimed)
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessAccountDeletionMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetService<IDataProtectionProvider>(), item.Id, item.Claim, ct);
        }
        return claimed.Count;
    }

    async Task ProcessAccountDeletionMailAsync(ApplicationDbContext db, IDataProtectionProvider? protection, string id, string claim, CancellationToken ct)
    {
        var row = await DeletionMails(db).AsNoTracking().SingleOrDefaultAsync(d => d.RequestId == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var opened = protection is null ? null : AccountDeletionMailer.Open(protection, row.ProtectedPayload);
        OutgoingEmail? email = null;
        try
        {
            if (opened is { } o)
            {
                var legacy = AccountDeletionMailer.Compose(row.RequestId, o.To, o.Name);
                email = legacy;
                try // 編集された文面があればそれで。読めない・組めないときは現行の文面のまま（送信は止めない）
                {
                    var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateCatalog.AccountDeletionCompleted, ct);
                    var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["display_name"] = o.Name };
                    var (subject, text) = MailTemplateComposition.Build(MailTemplateCatalog.AccountDeletionCompleted, values, template, () => (legacy.Subject, legacy.TextBody), common);
                    email = new OutgoingEmail(legacy.MessageId, o.To, subject, text);
                }
                catch (Exception e) when (e is not OperationCanceledException) { email = legacy; }
            }
        }
        catch (ArgumentException) { email = null; /* 宛先・件名に使えない値は送れない */ }
        if (email is null) { await DeleteDeletionMailAsync(db, id, claim, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted:
            case EmailSendOutcome.PermanentFailure: await DeleteDeletionMailAsync(db, id, claim, ct); break; // 成功も恒久失敗も、これ以上送れないので消す
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。期限が来れば掃除で消える。
                await RetryDeletionMailAsync(db, id, claim, after + NotConfiguredRetrySeconds, -1, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await DeleteDeletionMailAsync(db, id, claim, ct);
                else await RetryDeletionMailAsync(db, id, claim, after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1], 0, ct);
                break;
        }
    }

    static Task<int> DeleteDeletionMailAsync(ApplicationDbContext db, string id, string claim, CancellationToken ct) =>
        DeletionMails(db).Where(d => d.RequestId == id && d.Status == Sending && d.Claim == claim).ExecuteDeleteAsync(ct);

    static Task<int> RetryDeletionMailAsync(ApplicationDbContext db, string id, string claim, long due, int attemptsDelta, CancellationToken ct) =>
        DeletionMails(db).Where(d => d.RequestId == id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Due, due).SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta)
                .SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
