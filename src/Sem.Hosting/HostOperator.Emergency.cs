using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Hosting;

public static partial class HostOperator
{
    /// <summary>
    /// 緊急復旧の準備（<c>emergency-recovery --target-user-id &lt;id&gt; --reason &lt;理由&gt; --confirm-target &lt;id&gt; [--reissue]</c>）。
    /// 入力検査を通ったときだけ検証済み保全スナップショットを作り、そのID（<c>verified.json</c>のSHA-256）を<c>BackupId</c>へ記録する。
    /// <b>アカウントは壊さない</b>：復旧行（HostPrepared）と監査を作り、保存済みアドレスへ復旧リンクを送るだけ。失効は本人が確認した時点（公開API）で行う。
    /// 出力は固定語・ID・スナップショットのIDだけで、メール・トークン・パス・例外本文・理由を出さない。
    /// </summary>
    static async Task<int> EmergencyAsync(ProductSettings product, string[] args, TextWriter output, TextWriter error, HostOperatorEnvironment? hooks, CancellationToken ct)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        if (!TryParseEmergency(args, out var target, out var rawReason, out var confirmTarget, out var reissue)) return Rejected("usage");
        if (confirmTarget is null) return Rejected("confirm-required");
        if (target.Length is < 1 or > 128 || target.Any(char.IsControl)) return Rejected("invalid-input");
        if (confirmTarget != target) return Rejected("confirm-mismatch"); // 対象の取り違えを防ぐため、対象IDを二度入力させる
        var reason = HostEmergencyRecovery.NormalizeReason(rawReason);
        if (reason is null) return Rejected("invalid-input");
        if (product.Mail is null && !await MailMaybeConfiguredAsync(product, ct)) return Rejected("mail-not-configured"); // 復旧リンクを送れない配置では準備しない（DBの有効設定→環境変数。HostOperator.Mail.cs）

        ProductStorage storage;
        try { storage = await ProductStorage.OpenAsync(product, ct); }
        catch (InvalidOperationException) { return Rejected("storage-not-ready"); } // DB無し・未適用migration・アプリ起動中（lease）など。新規作成はしない
        using (storage)
        {
            var clock = hooks?.Clock ?? TimeProvider.System;
            HostEmergencyIssue issued;
            var services = new ServiceCollection();
            services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database)));
            services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
            await using (var provider = services.BuildServiceProvider())
            {
                await using var scope = provider.CreateAsyncScope();
                issued = await new HostEmergencyOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), clock, new HostEmergencyRecoveryOptions())
                    .IssueAsync(target, reason, storage.BackupId, reissue, ct);
            }
            var code = issued.Result switch
            {
                HostEmergencyIssueResult.NotFound => "target-not-found",
                HostEmergencyIssueResult.NotEligible => "target-not-eligible",
                HostEmergencyIssueResult.PendingExists => "pending-exists",
                HostEmergencyIssueResult.AdminRecoveryInProgress => "admin-recovery-in-progress",
                HostEmergencyIssueResult.NoPending => "no-pending",
                _ => null
            };
            if (code is not null) return Rejected(code);
            if (issued.Result == HostEmergencyIssueResult.Failed || issued.Token is null || issued.OperationId is null || issued.Address is null)
            {
                error.WriteLine("SEM_HOST_OPERATOR_FAILED stage=transaction snapshot=" + storage.SnapshotId); return 1;
            }
            var result = issued.Result == HostEmergencyIssueResult.Prepared ? "prepared" : "reissued";
            // 送信はコミット後。リンクは設定済みOriginだけから作る（要求のHostは使わない）。宛先は保存済みアドレスだけ。失敗しても準備済みの状態は取り消さない。
            var sent = false;
            try
            {
                await using var mailServices = OperatorMailServices(product);
                var sender = await OperatorMailAsync(mailServices, product, hooks, error, ct);
                var link = product.Authentication.PublicOrigin + "/#/account/recovery?token=" + issued.Token;
                sent = await sender.SendAsync(new OutgoingEmail(SemMessageId.For("passkey-recovery-host", issued.OperationId + ":" + issued.RowVersion), issued.Address,
                    "SEM パスキーの緊急復旧について", EmergencyBody(link)), ct) == EmailSendOutcome.Accepted;
            }
            catch (Exception e) when (e is not OperationCanceledException) { sent = false; }
            var common = $"command={EmergencyCommand} result={result}";
            var ids = $"userId={target} operation={issued.OperationId} snapshot={storage.SnapshotId} backup={storage.BackupId}";
            if (!sent)
            {
                error.WriteLine($"SEM_HOST_OPERATOR_PARTIAL {common} mail=failed {ids} next=reissue");
                return 2;
            }
            output.WriteLine($"SEM_HOST_OPERATOR_OK {common} mail=sent {ids}");
            return 0;
        }
    }

    // 未知・重複・値欠落の引数は拒否する。値は出力へ反映しない。--confirm-targetが無ければconfirmTargetはnull。
    static bool TryParseEmergency(string[] args, out string target, out string reason, out string? confirmTarget, out bool reissue)
    {
        string? t = null, r = null; confirmTarget = null; reissue = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--target-user-id" when t is null && i + 1 < args.Length: t = args[++i].Trim(); break;
                case "--reason" when r is null && i + 1 < args.Length: r = args[++i]; break;
                case "--confirm-target" when confirmTarget is null && i + 1 < args.Length: confirmTarget = args[++i].Trim(); break;
                case "--reissue" when !reissue: reissue = true; break;
                default: target = reason = ""; return false;
            }
        }
        target = t ?? ""; reason = r ?? "";
        return t is not null && r is not null;
    }

    // 運用者・理由・IDは本文に出さない。リンクを開いただけでは何も起きず、画面の確認ボタンを押した時点で旧パスキーが無効になることを伝える。
    static string EmergencyBody(string link) =>
        "SEM のアカウントのパスキーの緊急復旧が、サーバーの運用者によって準備されました。\n\n" +
        "次のリンクを開き、画面の案内に従ってメールアドレスを確認すると、これまでのパスキーはすべて無効になり、アカウントは新しいパスキーを登録するまで一時的に停止されます。続けて新しいパスキーを登録してください。\n" +
        link + "\n\nこのリンクは発行から1時間で無効になります。リンクを開いて確認するまで、アカウントには何も起きません。心当たりがない場合は、リンクを開かずにこのメールを破棄し、運用者へ連絡してください。\n";
}
