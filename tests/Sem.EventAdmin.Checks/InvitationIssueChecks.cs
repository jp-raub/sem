#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 招待依頼の判断と直接発行のAPI（WP23 PR②。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。
/// 発行したトークンは、実際の <see cref="JoinService"/>（登録開始）で使えることまで確かめる。
/// </summary>
static class InvitationIssueChecks
{
    const string Direct = "/api/ui/administration/invitations/direct";
    const string Sentinel = "SENTINEL-INVITATION-NOTE-7b1d";
    static string Dec(string id) => $"/api/ui/administration/invitations/requests/{id}/decision";

    sealed class AcceptMail : ISemEmailSender { public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) => Task.FromResult(EmailSendOutcome.Accepted); }

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> D(string decision, string comment = "", string? op = null) => new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["decision"] = decision, ["comment"] = comment };
    static Dictionary<string, object?> Dir(string purpose, int count = 1, int days = 1, string? op = null) => new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["purpose"] = purpose, ["count"] = count, ["days"] = days };
    static string Raw(string fields) => "{\"operationId\":\"" + Guid.NewGuid() + "\"," + fields + "}";

    static async Task<string> Pending(Harness h, Seed user, int count = 1, int days = 1, string reason = "依頼の理由")
    {
        var id = Guid.NewGuid().ToString();
        await h.Db(async d => { d.InvitationRequests.Add(new InvitationRequest { Id = id, UserId = user.Id, Reason = reason, Count = count, Days = days, Status = "Pending", Created = h.Clock.Now.ToUnixTimeSeconds() }); await d.SaveChangesAsync(); });
        return id;
    }

    // 受信箱通知のId（製品側の InboxNotifications.Id と同じ規則を検査側で独立に計算する）。
    internal static string NtfId(string kind, string businessId, string userId) =>
        "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + "|" + businessId + "|" + userId)))[..60];

    // 保存済みのトークン（検査専用：DBの保護済みの値を目的別Data Protectionで戻す）。
    static async Task<string> TokenOf(Harness h, string invitationId)
    {
        var protectedToken = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == invitationId).Select(i => i.ProtectedToken).SingleAsync());
        return h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(InvitationIssueService.ProtectorPurpose).Unprotect(protectedToken);
    }

    static async Task<JoinStartResult> Join(Harness h, string token, string tag)
    {
        using var scope = h.App.Services.CreateScope();
        var join = ActivatorUtilities.CreateInstance<JoinService>(scope.ServiceProvider, new AcceptMail());
        return await join.StartAsync(token, "合成 参加者", "ごうせい さんかしゃ", $"iv-join-{tag}@example.invalid", CancellationToken.None);
    }

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunConflictsAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "ii-admin"); var admin2 = await RoleChecks.Admin(h, "ii-admin2");
        var general = await h.SeedUser("ii-general"); var requester = await h.SeedUser("ii-requester");
        var anon = h.NewClient();
        var (cg, _) = await h.Login(general); var (ca, _) = await h.Login(admin); var (ca2, _) = await h.Login(admin2);
        var rid = await Pending(h, requester, 3, 2);

        // ---- 認可：未認証401・一般403・限定Cookie403・失効／停止／未確認／SecurityStamp変更は401・権限剥奪は403 ----------------------------
        foreach (var (label, path, body) in new[] { ("判断", Dec(rid), D("Approved")), ("直接発行", Direct, Dir("目的")) })
        {
            Check((await anon.Post(path, body)).Code == 401, label + "：未認証は401");
            var general403 = await cg.Post(path, body);
            Check(general403.Code == 403 && !general403.Body.Contains("目的"), label + "：一般の利用者は403");
            foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
            {
                var limited = h.NewClient();
                Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
                limited.ResetCsrf();
                Check((await limited.Post(path, body)).Code == 403, $"{label}：限定Cookie（{scheme}）は管理者でも403");
            }
            var revokedSeed = await RoleChecks.Admin(h, "ii-revoked-" + label); var (revoked, revokedSession) = await h.Login(revokedSeed);
            await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
            Check((await revoked.Post(path, body)).Code == 401, label + "：失効後は401");
            foreach (var (tag, change) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
            {
                var seed = await RoleChecks.Admin(h, $"ii-{tag}-{label}"); var (client, _) = await h.Login(seed);
                await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); change(u); await d.SaveChangesAsync(); });
                Check((await client.Post(path, body)).Code == 401, $"{label}：{tag}は401");
            }
            var demoted = await RoleChecks.Admin(h, "ii-demoted-" + label); var (demotedClient, _) = await h.Login(demoted);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
            Check((await demotedClient.Post(path, body)).Code == 403, $"{label}：権限を外された管理者は次の要求から403（claimを信用せずDBで確認）");
            Check((await anon.Send(HttpMethod.Post, path, "{}")).Code == 401 && (await cg.Send(HttpMethod.Post, path, "{}")).Code == 403, label + "：401／403は入力検査（400）より先");
        }
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Direct, Dir("目的"))).Code == 401 && (await cg.Post(Dec(rid), D("Approved"))).Code == 403 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 入力検査（判断）：拒否では何も書かない ------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var okDecision = D("Approved");
        var badDecision = new (string Label, Resp R, string Expect)[]
        {
            ("decisionが小文字", await ca.Post(Dec(rid), D("approved")), "decision"), ("decisionがPending", await ca.Post(Dec(rid), D("Pending")), "decision"),
            ("decisionが空", await ca.Post(Dec(rid), D("")), "decision"), ("decisionが数値", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":1,\"comment\":\"\"")), "decision"),
            ("decisionがnull", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":null,\"comment\":\"\"")), "decision"),
            ("コメント501字", await ca.Post(Dec(rid), D("Rejected", new string('あ', 501))), "comment"), ("コメントに制御文字", await ca.Post(Dec(rid), D("Rejected", "a\u0007b")), "comment"),
            ("コメントに孤立CR", await ca.Post(Dec(rid), D("Rejected", "a\rb")), "comment"), ("コメントにゼロ幅文字", await ca.Post(Dec(rid), D("Rejected", "a\u200Bb")), "comment"),
            ("コメントが文字列でない", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Rejected\",\"comment\":1")), "comment"),
            ("コメントがnull", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Rejected\",\"comment\":null")), "comment"),
            ("コメントに孤立サロゲート", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Rejected\",\"comment\":\"\\ud800\"")), "body"),
            ("operationIdが不正", await ca.Post(Dec(rid), D("Approved", "", "not-a-guid")), "operationId"), ("operationIdが空GUID", await ca.Post(Dec(rid), D("Approved", "", Guid.Empty.ToString())), "operationId"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Approved\",\"comment\":\"\",\"x\":1")), "body"),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Approved\"")), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Dec(rid), Raw("\"decision\":\"Approved\",\"decision\":\"Approved\",\"comment\":\"\"")), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Dec(rid), "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Dec(rid), "{"), "body"),
            ("依頼IDがGUIDでない", await ca.Post(Dec("not-a-guid"), okDecision), "id"), ("依頼IDが空GUID", await ca.Post(Dec(Guid.Empty.ToString()), okDecision), "id"),
            ("依頼IDが長い", await ca.Post(Dec(new string('a', 200)), okDecision), "id")
        };
        foreach (var (label, r, expect) in badDecision) Check(r.Code == 400 && Code(r) == expect, $"判断：{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "判断：入力の拒否では何も書かない");
        var missing = await ca.Post(Dec(Guid.NewGuid().ToString()), okDecision);
        Check(missing.Code == 404 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "存在しない依頼は404（何も書かない）");

        // ---- 入力検査（直接発行）--------------------------------------------------------------------------------------------------------
        var badDirect = new (string Label, Resp R, string Expect)[]
        {
            ("目的が空", await ca.Post(Direct, Dir("")), "purpose"), ("目的が空白だけ", await ca.Post(Direct, Dir(" \u3000 \n ")), "purpose"),
            ("目的501字", await ca.Post(Direct, Dir(new string('あ', 501))), "purpose"), ("目的に制御文字", await ca.Post(Direct, Dir("目\u0007的")), "purpose"),
            ("目的に孤立CR", await ca.Post(Direct, Dir("目\r的")), "purpose"), ("目的にゼロ幅文字", await ca.Post(Direct, Dir("目\u200B的")), "purpose"),
            ("目的が文字列でない", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":1,\"count\":1,\"days\":1")), "purpose"),
            ("目的に孤立サロゲート", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"\\ud800\",\"count\":1,\"days\":1")), "body"),
            ("人数0", await ca.Post(Direct, Dir("目的", 0)), "count"), ("人数6", await ca.Post(Direct, Dir("目的", 6)), "count"), ("人数が負", await ca.Post(Direct, Dir("目的", -1)), "count"),
            ("人数が小数", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"目的\",\"count\":1.5,\"days\":1")), "count"),
            ("人数が文字列", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"目的\",\"count\":\"1\",\"days\":1")), "count"),
            ("日数0", await ca.Post(Direct, Dir("目的", 1, 0)), "days"), ("日数8", await ca.Post(Direct, Dir("目的", 1, 8)), "days"),
            ("日数がnull", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"目的\",\"count\":1,\"days\":null")), "days"),
            ("operationIdが不正", await ca.Post(Direct, Dir("目的", 1, 1, "not-a-guid")), "operationId"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"目的\",\"count\":1,\"days\":1,\"x\":1")), "body"),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Direct, Raw("\"purpose\":\"目的\",\"count\":1")), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Direct, "[]"), "body")
        };
        foreach (var (label, r, expect) in badDirect) Check(r.Code == 400 && Code(r) == expect, $"直接発行：{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "直接発行：入力の拒否では何も書かない");
        Check(badDecision.Concat(badDirect).All(x => !x.R.Body.Contains("目的") && !x.R.Body.Contains("あ")), "400の応答へ入力値を出さない");

        // ---- 許可：依頼者のリンクを1本作る。応答・行・監査・変わる表 ---------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var approve = await ca.Post(Dec(rid), D("Approved", "  許可します\r\n理由は妥当  "));
        var aj = approve.Json(); var now = h.Clock.Now.ToUnixTimeSeconds();
        Check(approve.Code == 200 && aj.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["invitation", "request"]) &&
            aj.GetProperty("request").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["decidedAt", "id", "status"]) &&
            aj.GetProperty("invitation").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["expiresAt", "id", "limit"]) &&
            aj.GetProperty("request").GetProperty("status").GetString() == "Approved" && aj.GetProperty("request").GetProperty("id").GetString() == rid &&
            aj.GetProperty("request").GetProperty("decidedAt").GetString() == h.Clock.Now.ToString("O") && aj.GetProperty("invitation").GetProperty("limit").GetInt32() == 3 &&
            aj.GetProperty("invitation").GetProperty("expiresAt").GetString() == h.Clock.Now.AddSeconds(2 * 86400).ToString("O"), "許可は200 {request:{id,status,decidedAt},invitation:{id,limit,expiresAt}}。実際：" + approve.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "ApprovalRecords,Audits,InvitationRequests,Invitations,Messages", "変わる表は依頼・招待・監査・承認履歴・通知（Messages）だけ（利用者・セッションは不変）。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var invId = aj.GetProperty("invitation").GetProperty("id").GetString()!;
        var approvedMessages = await h.Db(d => d.Messages.AsNoTracking().ToListAsync());
        Check(approvedMessages.Count == 1 && approvedMessages[0].UserId == requester.Id && approvedMessages[0].Id == NtfId("InvitationDecided", rid, requester.Id) && approvedMessages[0].Id.Length <= 64 &&
            approvedMessages[0].Title == InvitationIssueService.ApprovedNotificationTitle && approvedMessages[0].Body == InvitationIssueService.ApprovedNotificationBody && approvedMessages[0].Body.Contains("#/invitations") &&
            approvedMessages[0].Created == now && approvedMessages[0].ReadAt is null && !approvedMessages[0].Title.Contains("許可します") && !approvedMessages[0].Body.Contains("理由は妥当"), "許可で依頼者へ受信箱通知が1件（固定文言・#/invitations・コメントを含まない・未読）");
        var req = await h.Db(d => d.InvitationRequests.AsNoTracking().SingleAsync(r => r.Id == rid));
        Check(req.Status == "Approved" && req.DecidedBy == admin.Id && req.DecidedAt == now && req.DecisionComment == "許可します\n理由は妥当" && req.Count == 3 && req.Days == 2 && req.UserId == requester.Id, "依頼の行（Approved・判断者・判断時刻・コメントは正規化）");
        var inv = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == invId));
        Check(inv.OwnerId == requester.Id && inv.IssuerId == admin.Id && inv.RequestId == rid && inv.IssuanceSource == "Request" && inv.Limit == 3 && inv.Uses == 0 && inv.Expires == now + 2 * 86400 &&
            inv.Created == now && !inv.Disabled && inv.RevokedAt is null && inv.RevokedBy is null && inv.RevocationReason is null && inv.Purpose is null, "招待の行（所有者＝依頼者・発行者＝操作者・RequestId・Request・人数・期限＝作成＋日数×86400秒・未使用・未失効）");
        Check(inv.TokenHash.Length == 64 && inv.TokenHash.All(Uri.IsHexDigit) && inv.TokenHash == inv.TokenHash.ToUpperInvariant() && inv.ProtectedToken.Length > 0, "TokenHashは大文字16進64桁（JoinServiceと同形式）、ProtectedTokenは保護済みの値");
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == rid).ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "InvitationRequestApproved" && audits[0].ActorId == admin.Id && audits[0].Id.StartsWith("ivd:") && audits[0].At == now, "監査は1行（InvitationRequestApproved・EntityId＝依頼ID）");

        // ---- 発行したトークンが実際の登録開始（JoinService）で使える ----------------------------------------------------------------------
        var token = await TokenOf(h, invId);
        Check(token.Length == 43 && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && AuthenticationSession.Hash(token) == inv.TokenHash, "トークンは32バイト乱数のBase64Url（43字）で、TokenHash＝AuthenticationSession.Hash(token)");
        Check(await Join(h, "unknown-" + token, "bad") == JoinStartResult.InvalidInvitation, "（対照）別のトークンでの登録開始は無効な招待");
        Check(await Join(h, token, "a") == JoinStartResult.Accepted && (await h.Db(d => d.Users.AsNoTracking().CountAsync(u => u.InvitationId == invId))) == 1, "発行したトークンで登録開始が受理され、登録途中の利用者が招待に紐づく（Usable）");
        Check((await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == invId).Select(i => i.Uses).SingleAsync())) == 0, "登録開始では人数（Uses）を消費しない");

        // ---- 冪等：同じ操作番号・同じ内容は現在の状態（再作成しない）、内容違いは409 operationId、操作者ごとに独立 ---------------------------
        var rid2 = await Pending(h, general, 2, 1);
        var op = Guid.NewGuid().ToString();
        var first = await ca.Post(Dec(rid2), D("Approved", "冪等", op));
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Dec(rid2), D("Approved", "冪等", op));
        Check(first.Code == 200 && replay.Code == 200 && replay.Body == first.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == rid2))) == 1,
            "同じ操作番号・同じ内容の再送は200で同じ応答（招待も監査も増えない）");
        var diffComment = await ca.Post(Dec(rid2), D("Approved", "違う内容Z", op)); var diffDecision = await ca.Post(Dec(rid2), D("Rejected", "冪等", op));
        Check(diffComment.Code == 409 && Code(diffComment) == "operationId" && diffDecision.Code == 409 && Code(diffDecision) == "operationId" && !diffComment.Body.Contains("違う内容Z") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で内容違いは409 operationId（判断済みより優先）");
        var otherAdmin = await ca2.Post(Dec(rid2), D("Approved", "冪等", op));
        Check(otherAdmin.Code == 409 && Code(otherAdmin) == "requestDecided", "別の管理者は同じ操作番号でも独立（判断済みで409 requestDecided）");
        var anotherDecision = await ca.Post(Dec(rid2), D("Rejected", "別の操作", Guid.NewGuid().ToString()));
        Check(anotherDecision.Code == 409 && Code(anotherDecision) == "requestDecided" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "判断済みへの別の判断は409 requestDecided（許可後の拒否も、何も書かない）");

        // ---- 拒否：招待を作らない --------------------------------------------------------------------------------------------------------
        var rid3 = await Pending(h, requester, 1, 1, "拒否される依頼");
        snapshot = await RoleChecks.All(h);
        var reject = await ca.Post(Dec(rid3), D("Rejected", "今回は見送り"));
        var rj = reject.Json();
        Check(reject.Code == 200 && rj.GetProperty("invitation").ValueKind == JsonValueKind.Null && rj.GetProperty("request").GetProperty("status").GetString() == "Rejected", "拒否は200で invitation は null");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "ApprovalRecords,Audits,InvitationRequests,Messages", "拒否で変わる表は依頼・監査・承認履歴・通知（Messages）だけ（Invitationsは不変）");
        var rejectedMessages = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Id == NtfId("InvitationDecided", rid3, requester.Id)).ToListAsync());
        Check(rejectedMessages.Count == 1 && rejectedMessages[0].UserId == requester.Id && rejectedMessages[0].Title == InvitationIssueService.RejectedNotificationTitle && rejectedMessages[0].Body == InvitationIssueService.RejectedNotificationBody &&
            rejectedMessages[0].Title != InvitationIssueService.ApprovedNotificationTitle && !rejectedMessages[0].Body.Contains("今回は見送り"), "拒否で依頼者へ受信箱通知が1件（許可と別の件名・コメントを含まない）");

        var rejected = await h.Db(d => d.InvitationRequests.AsNoTracking().SingleAsync(r => r.Id == rid3));
        Check(rejected.Status == "Rejected" && rejected.DecidedBy == admin.Id && rejected.DecisionComment == "今回は見送り" && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == rid3))) == 0, "拒否の行（Rejected・判断者・コメント）。招待なし");
        Check((await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == rid3).Select(a => a.Action).SingleAsync())) == "InvitationRequestRejected", "監査は InvitationRequestRejected");
        var rid4 = await Pending(h, requester);
        var emptyComment = await ca.Post(Dec(rid4), D("Rejected", "  "));
        Check(emptyComment.Code == 200 && (await h.Db(d => d.InvitationRequests.AsNoTracking().Where(r => r.Id == rid4).Select(r => r.DecisionComment).SingleAsync())) is null, "コメントは空でもよい（保存はnull）");
        var replayRejected = await ca.Post(Dec(rid3), D("Rejected", "今回は見送り"));
        Check(replayRejected.Code == 409 && Code(replayRejected) == "requestDecided", "判断済みの依頼への新しい操作番号は409");

        // ---- 範囲外・依頼者の状態：許可だけ拒否される。拒否は通る ------------------------------------------------------------------------
        foreach (var (label, count, days) in new[] { ("人数0", 0, 1), ("人数6", 6, 1), ("日数0", 1, 0), ("日数8", 1, 8) })
        {
            var bad = await Pending(h, requester, 1, 1);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"UPDATE InvitationRequests SET Count={count}, Days={days} WHERE Id='{bad}'"));
            snapshot = await RoleChecks.All(h);
            var r = await ca.Post(Dec(bad), D("Approved"));
            Check(r.Code == 409 && Code(r) == "requestInvalid" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", $"保存済みの{label}の許可は409 requestInvalid（何も書かない）");
            Check((await ca.Post(Dec(bad), D("Rejected"))).Code == 200, $"{label}の依頼も拒否はできる");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"UPDATE InvitationRequests SET Count=1, Days=1 WHERE Id='{bad}'")); // 管理者の一覧が範囲外の保存値を422にするため、検査の後で戻す
        }
        var inactiveIndex = 0;
        foreach (var (label, change) in new (string, Action<ApplicationUser>)[] { ("停止中", u => u.Enabled = false), ("メール未確認", u => u.EmailConfirmed = false) })
        {
            var seed = await h.SeedUser("ii-inactive-" + inactiveIndex++); var inactiveRid = await Pending(h, seed);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); change(u); await d.SaveChangesAsync(); });
            snapshot = await RoleChecks.All(h);
            var r = await ca.Post(Dec(inactiveRid), D("Approved"));
            Check(r.Code == 409 && Code(r) == "requesterInactive" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", $"依頼者が{label}の許可は409 requesterInactive（何も書かない）");
            Check((await ca.Post(Dec(inactiveRid), D("Rejected"))).Code == 200, $"依頼者が{label}でも拒否はできる");
            Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == seed.Id))) == 0, $"依頼者が{label}なら判断は成功しても通知は書かない（対象外）");
        }
        var selfRid = await Pending(h, admin, 1, 1);
        var self = await ca.Post(Dec(selfRid), D("Approved"));
        Check(self.Code == 200 && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == selfRid && i.OwnerId == admin.Id && i.IssuerId == admin.Id))) == 1, "管理者自身の依頼も許可できる（暫定：自己許可可）");

        // ---- 直接発行 ---------------------------------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var direct = await ca.Post(Direct, Dir("  懇親会の招待\r\n二行目  ", 5, 7));
        var dj = direct.Json(); var di = dj.GetProperty("invitation");
        Check(direct.Code == 200 && dj.EnumerateObject().Select(x => x.Name).SequenceEqual(["invitation"]) && di.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["createdAt", "expiresAt", "id", "limit", "uses"]) &&
            di.GetProperty("limit").GetInt32() == 5 && di.GetProperty("uses").GetInt32() == 0 && di.GetProperty("createdAt").GetString() == h.Clock.Now.ToString("O") && di.GetProperty("expiresAt").GetString() == h.Clock.Now.AddSeconds(7 * 86400).ToString("O"), "直接発行は200 {invitation:{id,limit,uses,createdAt,expiresAt}}。実際：" + direct.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,Invitations", "直接発行で変わる表は招待と監査だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var directId = di.GetProperty("id").GetString()!;
        var directRow = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == directId));
        var directStateRow = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == directId).Select(a => new { a.BeforeState, a.AfterState }).SingleAsync());
        Check(directStateRow.BeforeState is null && directStateRow.AfterState is not null && !directStateRow.AfterState.Contains("懇親会"), "招待の直接発行の監査に操作後の状態データが残る（用途・リンクは入れない）");
        Check(directRow.OwnerId == admin.Id && directRow.IssuerId == admin.Id && directRow.RequestId is null && directRow.IssuanceSource == "Direct" && directRow.Purpose == "懇親会の招待\n二行目" && directRow.Limit == 5 &&
            directRow.Expires == now + 7 * 86400 && directRow.Uses == 0 && directRow.Created == now && !directRow.Disabled && directRow.RevokedAt is null, "直接発行の行（所有者＝発行者＝操作者・RequestIdなし・Direct・目的は正規化・期限）");
        var directAudit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == directId).Select(a => new { a.Action, a.ActorId, a.Id }).SingleAsync());
        Check(directAudit.Action == "InvitationDirectIssued" && directAudit.ActorId == admin.Id && directAudit.Id.StartsWith("ivi:"), "監査は InvitationDirectIssued（EntityId＝招待ID）");
        Check((await ca.Post(Direct, Dir(new string('い', 500), 1, 1))).Code == 200, "目的はちょうど500字まで可");
        var directToken = await TokenOf(h, directId);
        Check(await Join(h, directToken, "direct") == JoinStartResult.Accepted, "直接発行のトークンでも登録開始が受理される");
        var dop = Guid.NewGuid().ToString();
        var d1 = await ca.Post(Direct, Dir("冪等な直接発行", 2, 3, dop));
        snapshot = await RoleChecks.All(h);
        var d2 = await ca.Post(Direct, Dir("冪等な直接発行", 2, 3, dop));
        Check(d1.Code == 200 && d2.Code == 200 && d1.Body == d2.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "直接発行：同じ操作番号・同じ内容の再送は同じ招待（増えない）");
        var d3 = await ca.Post(Direct, Dir("違う目的", 2, 3, dop)); var d4 = await ca.Post(Direct, Dir("冪等な直接発行", 3, 3, dop)); var d5 = await ca.Post(Direct, Dir("冪等な直接発行", 2, 4, dop));
        Check(new[] { d3, d4, d5 }.All(r => r.Code == 409 && Code(r) == "operationId") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "直接発行：同じ操作番号で内容違いは409 operationId");
        Check((await ca2.Post(Direct, Dir("冪等な直接発行", 2, 3, dop))).Json().GetProperty("invitation").GetProperty("id").GetString() != d1.Json().GetProperty("invitation").GetProperty("id").GetString(), "直接発行：操作番号は操作者ごとに独立");
        var dsame = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ca.Post(Direct, Dir("同一操作の並行", 1, 1, "00000000-0000-4000-8000-000000000001"))));
        Check(dsame.All(r => r.Code == 200) && dsame.Select(r => r.Body).Distinct().Count() == 1 && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.Purpose == "同一操作の並行"))) == 1, "直接発行：同じ操作番号の10並列は全て同じ招待・招待は1行");

        // ---- 秘密値：応答・一覧・監査・ログへトークン（平文・ハッシュ・保護値）を出さない。コメント・目的も監査・ログへ出さない -----------------
        var noteRid = await Pending(h, requester);
        var noted = await ca.Post(Dec(noteRid), D("Approved", Sentinel + " コメント一行目\n二行目"));
        var noteDirect = await ca.Post(Direct, Dir(Sentinel + " 目的一行目\n二行目"));
        Check(noted.Code == 200 && noteDirect.Code == 200, "（前提）検出用の文字列で判断・直接発行");
        var secrets = new List<string>();
        foreach (var row in await h.Db(d => d.Invitations.AsNoTracking().Select(i => new { i.Id, i.TokenHash, i.ProtectedToken }).ToListAsync()))
        { secrets.Add(await TokenOf(h, row.Id)); secrets.Add(row.TokenHash); secrets.Add(row.ProtectedToken); }
        var allAudits = string.Join("\n", (await h.Db(d => d.Audits.AsNoTracking().ToListAsync())).Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(secrets.Count >= 30 && !secrets.Any(s => allAudits.Contains(s)), "監査にトークン（平文・ハッシュ・保護値）を書かない");
        Check(!allAudits.Contains(Sentinel) && !allAudits.Contains("コメント一行目") && !allAudits.Contains("懇親会") && !allAudits.Contains("今回は見送り") && !allAudits.Contains("許可します"), "監査へコメント・目的を書かない（種別とIDだけ）");
        var logs = h.Logs.Text;
        Check(!secrets.Any(s => logs.Contains(s)) && !logs.Contains(Sentinel) && !logs.Contains("今回は見送り") && !logs.Contains("懇親会"), "ログへトークン・コメント・目的を出さない");
        var bodies = new[] { approve.Body, noted.Body, noteDirect.Body, direct.Body, d1.Body, reject.Body };
        Check(!secrets.Any(s => bodies.Any(b => b.Contains(s))) && !bodies.Any(b => b.Contains(Sentinel)), "書込みの応答にトークン・コメント・目的を含めない");
        var list = await ca.Get("/api/ui/administration/invitations");
        Check(list.Code == 200 && !secrets.Any(s => list.Body.Contains(s)) && !list.Body.Contains("TokenHash", StringComparison.OrdinalIgnoreCase) && !list.Body.Contains("ProtectedToken", StringComparison.OrdinalIgnoreCase) && !list.Body.Contains("token", StringComparison.OrdinalIgnoreCase),
            "管理者の招待一覧DTOにトークン・ハッシュ・保護値がない。実際：" + list.Code);
        Check(list.Body.Contains(invId) && list.Body.Contains(directId), "（前提）一覧に発行した招待が出る");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store -------------------------------------------------------
        var rb = await Pending(h, requester);
        foreach (var (label, path, make) in new (string, string, Func<string>)[] { ("判断", Dec(rb), () => JsonSerializer.Serialize(D("Approved"))), ("直接発行", Direct, () => JsonSerializer.Serialize(Dir("境界"))) })
        {
            snapshot = await RoleChecks.All(h);
            Check((await ca.Send(HttpMethod.Post, path, make(), csrfHeader: false)).Code == 400, label + "：CSRFヘッダー無しは400");
            Check((await ca.Send(HttpMethod.Post, path, make(), csrfOverride: "bad-token")).Code == 400, label + "：不正なCSRFトークンは400");
            Check((await ca.Send(HttpMethod.Post, path, make(), origin: "https://evil.invalid")).Code == 403, label + "：別Originは403");
            Check((await ca.Send(HttpMethod.Post, path, make(), sendOrigin: false)).Code == 403, label + "：Origin無しは403");
            Check((await ca.Send(HttpMethod.Post, path + "?x=1", make())).Code == 400, label + "：クエリ文字列は400");
            Check((await ca.Send(HttpMethod.Post, path, make(), contentType: "text/plain")).Code == 415, label + "：Content-Typeがjsonでなければ415");
            Check((await ca.Send(HttpMethod.Post, path, new string('x', InvitationWriteEndpoints.BodyLimit + 1))).Code == 413, label + "：本文上限（4KiB）超は413");
            Check((await ca.Send(HttpMethod.Put, path, make())).Code == 405 && (await ca.Send(HttpMethod.Delete, path, sendOrigin: true)).Code == 405 && (await ca.Get(path)).Code == 405, label + "：許可されないmethodは405");
            Check((await ca.Http.PostAsync(path, null)).Headers.CacheControl?.NoStore == true, label + "：応答はno-store（拒否応答も）");
            Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", label + "：境界での拒否では何も書かない");
        }

        // ---- 期限：有効期限の直前までは登録開始でき、期限ちょうどから使えない（最後。時計を進める） -------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(2 * 86400 - 1));
        Check(await Join(h, token, "edge-in") == JoinStartResult.Accepted, "期限の1秒前までは登録開始できる");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Check(await Join(h, token, "edge-out") == JoinStartResult.InvalidInvitation, "期限ちょうどから登録開始できない（作成＋日数×86400秒）");
    }

    // 二重許可の競合（2つのDbContextを同時に走らせる）と、権限剥奪のトランザクション内の再確認。
    static async Task RunConflictsAsync()
    {
        await using var h = await Harness.StartAsync();
        var a1 = await RoleChecks.Admin(h, "ic-a1"); var a2 = await RoleChecks.Admin(h, "ic-a2"); var requester = await h.SeedUser("ic-req");
        var (c1, s1) = await h.Login(a1); var (c2, s2) = await h.Login(a2);
        static async Task<AccountPasskeySession> SessionOf(Harness h, Seed u, string session) =>
            new(u.Id, AuthenticationSession.Hash(session), await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.SecurityStamp!).SingleAsync()));
        var ses1 = await SessionOf(h, a1, s1); var ses2 = await SessionOf(h, a2, s2);

        // 2つのDbContext（別スコープ）が同じ依頼を同時に許可・拒否する：成功は1件、残りは requestDecided。招待は最大1本。
        for (var round = 0; round < 8; round++)
        {
            var rid = await Pending(h, requester);
            using var sc1 = h.App.Services.CreateScope(); using var sc2 = h.App.Services.CreateScope();
            var svc1 = sc1.ServiceProvider.GetRequiredService<InvitationIssueService>(); var svc2 = sc2.ServiceProvider.GetRequiredService<InvitationIssueService>();
            var t1 = svc1.DecideAsync(ses1, new InvitationDecisionInput(Guid.NewGuid().ToString(), rid, true, "同時1"), CancellationToken.None);
            var t2 = svc2.DecideAsync(ses2, new InvitationDecisionInput(Guid.NewGuid().ToString(), rid, round % 2 == 0, "同時2"), CancellationToken.None);
            var results = await Task.WhenAll(t1, t2);
            var invitations = await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == rid));
            var status = await h.Db(d => d.InvitationRequests.AsNoTracking().Where(r => r.Id == rid).Select(r => r.Status).SingleAsync());
            var decidedAudits = await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.EntityId == rid));
            var decidedMessages = await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == requester.Id && m.Id == NtfId("InvitationDecided", rid, requester.Id)));
            Check(decidedMessages == 1, $"2DbContext同時の判断（{round}）：依頼者への通知は1件だけ。実際：{decidedMessages}");
            Check(results.Count(r => r.Status == EventAdminStatus.Ok) == 1 && results.Count(r => r.Status == EventAdminStatus.Conflict && r.Code == "requestDecided") == 1 &&
                decidedAudits == 1 && invitations == (status == "Approved" ? 1 : 0), $"2DbContext同時の判断（{round}）：成功1件・残りは requestDecided・監査1行・招待は許可のときだけ1本。実際：{string.Join(",", results.Select(r => r.Status + ":" + r.Code))} {status} {invitations}");
        }
        // HTTP：2人の管理者が交互に20並列で同じ依頼を許可 → 成功1件・招待1本。
        await c1.Csrf(); await c2.Csrf(); // 並列の前にCSRFトークンを取得しておく（並列の取得でCookieが入れ替わらないように）
        var raceRid = await Pending(h, requester);
        var race = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? c1 : c2).Post(Dec(raceRid), D("Approved", "並行" + i))));
        Check(race.Count(r => r.Code == 200) == 1 && race.Count(r => r.Code == 409 && Code(r) == "requestDecided") == 19 && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == raceRid))) == 1,
            "20並列（2管理者）で成功1件・残りは409 requestDecided・招待1本。実際：" + string.Join(",", race.Select(r => r.Code)));
        Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.Id == NtfId("InvitationDecided", raceRid, requester.Id)))) == 1, "20並列の判断でも依頼者への通知は1件だけ");

        // 1依頼1リンク：同じ依頼のリンクが既にある場合（一意索引）は409で全巻き戻し。
        var dupRid = await Pending(h, requester);
        await h.Db(async d => { d.Invitations.Add(new Invitation { TokenHash = AuthenticationSession.Hash("stray-" + dupRid), OwnerId = requester.Id, IssuerId = a1.Id, RequestId = dupRid, Limit = 1, Expires = h.Clock.Now.ToUnixTimeSeconds() + 86400, Created = h.Clock.Now.ToUnixTimeSeconds(), IssuanceSource = "Request" }); await d.SaveChangesAsync(); });
        var before = await RoleChecks.All(h);
        var dup = await c1.Post(Dec(dupRid), D("Approved"));
        Check(dup.Code == 409 && !dup.Body.Contains("UNIQUE") && RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && (await h.Db(d => d.InvitationRequests.AsNoTracking().Where(r => r.Id == dupRid).Select(r => r.Status).SingleAsync())) == "Pending",
            "同じ依頼のリンクが既にあれば409で全巻き戻し（依頼はPendingのまま）。実際：" + dup.Code);

        // 権限剥奪：トランザクション内の再確認（HTTPの事前確認を通らない経路でも書かない）。
        var revokedRid = await Pending(h, requester);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == a2.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        before = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<InvitationIssueService>();
            var decide = await svc.DecideAsync(ses2, new InvitationDecisionInput(Guid.NewGuid().ToString(), revokedRid, true, ""), CancellationToken.None);
            var issue = await svc.IssueDirectAsync(ses2, new InvitationDirectInput(Guid.NewGuid().ToString(), "目的", 1, 1), CancellationToken.None);
            Check(decide.Status == EventAdminStatus.Forbidden && issue.Status == EventAdminStatus.Forbidden && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "権限を外された管理者はトランザクション内の再確認で拒否される（何も書かない）");
        }
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == a1.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        before = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<InvitationIssueService>();
            var r = await svc.IssueDirectAsync(ses1, new InvitationDirectInput(Guid.NewGuid().ToString(), "目的", 1, 1), CancellationToken.None);
            Check(r.Status == EventAdminStatus.Unauthorized && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "停止された操作者はトランザクション内で未認証扱い（何も書かない）");
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "ir-admin"); var requester = await h.SeedUser("ir-req"); var (c, _) = await h.Login(admin);
        async Task Trigger(string table, string name, string when) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var rid = await Pending(h, requester); var op = Guid.NewGuid().ToString(); var dop = Guid.NewGuid().ToString();
        foreach (var (table, name, when) in new[] { ("Audits", "i_fail_audit", "INSERT"), ("Invitations", "i_fail_inv", "INSERT"), ("InvitationRequests", "i_fail_upd", "UPDATE"), ("Messages", "i_fail_msg", "INSERT") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, name, when);
            var failed = await c.Post(Dec(rid), D("Approved", "巻き戻し", op));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"判断：{table}の{when}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("巻き戻し") && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", "判断：失敗の応答は固定文言（例外本文・コメントを出さない）");
            if (when == "INSERT" && table != "Messages") // 直接発行は通知（Messages）を書かないため、Messagesの失敗では成功する
            {
                var failedDirect = await c.Post(Direct, Dir("巻き戻しの目的", 1, 1, dop));
                Check(failedDirect.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && !failedDirect.Body.Contains("synthetic-failure") && !failedDirect.Body.Contains("巻き戻し"), $"直接発行：{table}のINSERTが失敗すると500で全テーブル不変（固定文言）");
            }
            await Drop(name);
        }
        var ok = await c.Post(Dec(rid), D("Approved", "巻き戻し", op));
        Check(ok.Code == 200 && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.RequestId == rid))) == 1, "判断：失敗は記録を残さず、同じ操作番号で送り直せる");
        var okDirect = await c.Post(Direct, Dir("巻き戻しの目的", 1, 1, dop));
        var okDirectId = okDirect.Json().GetProperty("invitation").GetProperty("id").GetString(); // 目的の文字列を検索条件に使わない（検査自身のクエリがログに出るため）
        Check(okDirect.Code == 200 && (await h.Db(d => d.Invitations.AsNoTracking().CountAsync(i => i.IssuerId == admin.Id && i.IssuanceSource == "Direct"))) == 1 && okDirectId is not null, "直接発行：失敗は記録を残さず、同じ操作番号で送り直せる");
        Check(!h.Logs.Text.Contains("巻き戻し"), "失敗時もログへコメント・目的を出さない（EF Coreの失敗ログのパラメーター値は既定で伏せられる）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => { o.InvitationDecisionUserPermitLimit = 3; o.InvitationDirectUserPermitLimit = 2; }))
        {
            var a = await RoleChecks.Admin(limited, "il-a"); var b = await RoleChecks.Admin(limited, "il-b"); var requester = await limited.SeedUser("il-req");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var decisionCodes = new List<int>(); var directCodes = new List<int>();
            for (var i = 0; i < 5; i++) decisionCodes.Add((await c.Post(Dec(await Pending(limited, requester)), D("Rejected"))).Code);
            for (var i = 0; i < 4; i++) directCodes.Add((await c.Post(Direct, Dir("流量" + i))).Code);
            Check(decisionCodes.Take(3).All(x => x == 200) && decisionCodes.Skip(3).All(x => x == 429), "判断のユーザー別の流量制限（上限3で429）。実際：" + string.Join(",", decisionCodes));
            Check(directCodes.Take(2).All(x => x == 200) && directCodes.Skip(2).All(x => x == 429), "直接発行のユーザー別の流量制限（上限2で429。判断の枠とは独立）。実際：" + string.Join(",", directCodes));
            Check((await c2.Post(Direct, Dir("別の管理者"))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Direct, Dir("窓が過ぎた"))).Code == 200, "窓が過ぎれば再び通る");
            var defaults = new EventAdminOptions();
            Check(defaults.InvitationDecisionUserPermitLimit == 30 && defaults.InvitationDirectUserPermitLimit == 10 && defaults.Window == TimeSpan.FromMinutes(1), "既定は判断30回/分・直接発行10回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "il-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Direct, Dir("IP" + i))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
    }
}
