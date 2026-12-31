#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 招待の緊急失効API（WP23 PR③。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。全テーブルの指紋（RoleChecks.All）で、失効が書く表を Invitations（該当1行）と Audits だけに限定できていることを確かめる。
/// 実際の <see cref="JoinService"/> で、失効後の登録開始・確認・状態取得・完了が拒否され人数が増えないこと、既存ユーザーは失効させないことまで確認する。
/// </summary>
static class InvitationRevokeChecks
{
    const string Sentinel = "SENTINEL-REVOKE-REASON-3c9e";
    static string Rev(string id) => $"/api/ui/administration/invitations/{id}/revoke";

    sealed class CaptureMail : ISemEmailSender
    {
        public readonly Dictionary<string, string> Bodies = new();
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { lock (Bodies) Bodies[mail.Recipient] = mail.TextBody; return Task.FromResult(EmailSendOutcome.Accepted); }
        public string? TokenFor(string recipient)
        {
            lock (Bodies)
            {
                if (!Bodies.TryGetValue(recipient, out var body)) return null;
                var i = body.IndexOf("token=", StringComparison.Ordinal);
                if (i < 0) return null;
                return new string(body[(i + 6)..].TakeWhile(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
            }
        }
    }

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> R(string reason, string? op = null) => new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["reason"] = reason };
    static string Raw(string fields) => "{\"operationId\":\"" + Guid.NewGuid() + "\"," + fields + "}";

    // 検査用の招待行（DBへ直接。トークンは使わない）。
    static async Task<string> Inv(Harness h, Seed owner, Seed issuer, int limit = 3, int uses = 0, long expiresOffset = 86400, bool disabled = false, string? source = "Direct")
    {
        var id = Guid.NewGuid().ToString(); var now = h.Clock.Now.ToUnixTimeSeconds();
        await h.Db(async d =>
        {
            d.Invitations.Add(new Invitation { Id = id, TokenHash = AuthenticationSession.Hash("synthetic-" + id), ProtectedToken = "synthetic-protected-" + id, OwnerId = owner.Id, IssuerId = issuer.Id, Limit = limit, Uses = uses, Expires = now + expiresOffset, Created = now, Disabled = disabled, IssuanceSource = source });
            await d.SaveChangesAsync();
        });
        return id;
    }

    // 実際に登録開始できる招待（直接発行のAPI経由）。トークンは検査専用に、保護済みの値から戻す。
    static async Task<(string Id, string Token)> Real(Harness h, Client admin, int limit = 3)
    {
        var r = await admin.Post("/api/ui/administration/invitations/direct", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["purpose"] = "失効の検査", ["count"] = Math.Min(limit, 5), ["days"] = 7 });
        if (r.Code != 200) throw new Exception("検査失敗: 検査用の招待の発行 " + r.Code);
        var id = r.Json().GetProperty("invitation").GetProperty("id").GetString()!;
        var protectedToken = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.ProtectedToken).SingleAsync());
        return (id, h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(InvitationIssueService.ProtectorPurpose).Unprotect(protectedToken));
    }

    static JoinService Svc(IServiceScope scope, CaptureMail mail) => ActivatorUtilities.CreateInstance<JoinService>(scope.ServiceProvider, mail);

    // 登録開始→確認まで進める（完了の直前）。
    static async Task<(JoinStartResult Start, JoinConfirmation? Confirmation, string Email)> Enroll(Harness h, string token, string tag)
    {
        var mail = new CaptureMail(); var email = $"rv-join-{tag}@example.invalid";
        using var scope = h.App.Services.CreateScope();
        var start = await Svc(scope, mail).StartAsync(token, "合成 参加者", "ごうせい さんかしゃ", email, CancellationToken.None);
        var ticket = mail.TokenFor(email);
        JoinConfirmation? confirmation = null;
        if (ticket is not null) { using var scope2 = h.App.Services.CreateScope(); confirmation = await Svc(scope2, mail).ConfirmAsync(ticket, CancellationToken.None); }
        return (start, confirmation, email);
    }

    static async Task<bool> Complete(Harness h, JoinEnrollmentClaims claims, string tag)
    {
        using var scope = h.App.Services.CreateScope();
        var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes("rv-cred-" + tag), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], true, true, false, [], []);
        return await Svc(scope, new CaptureMail()).CompleteAsync(claims, info, CancellationToken.None);
    }

    // 招待の全行の内容（指定の1行を除く）。他の招待が一切変わらないことの確認。
    static async Task<string> OtherInvitations(Harness h, string exceptId) => string.Join("\n", (await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id != exceptId).OrderBy(i => i.Id).ToListAsync()))
        .Select(i => string.Join("|", i.Id, i.TokenHash, i.OwnerId, i.IssuerId, i.RequestId, i.Limit, i.Uses, i.Expires, i.Created, i.Disabled, i.RevokedBy, i.RevocationReason, i.RevokedAt, i.ProtectedToken, i.Purpose, i.IssuanceSource)));

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunJoinAsync();
        await RunConflictsAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "rv-admin"); var admin2 = await RoleChecks.Admin(h, "rv-admin2");
        var general = await h.SeedUser("rv-general"); var owner = await h.SeedUser("rv-owner"); var eventAdmin = await h.SeedUser("rv-eventadmin");
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = "rv-event", Title = "合成の担当", Location = "合成会場", Icon = "🎵", Description = "合成の概要", DescriptionFormat = "text", AnnouncementMessage = "合成",
                ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                Phases = [new EventPhase { Id = "rv-event:hidden", EventId = "rv-event", Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                Admins = [new EventAdmin { EventId = "rv-event", UserId = eventAdmin.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }]
            });
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (cg, _) = await h.Login(general); var (ce, _) = await h.Login(eventAdmin); var (ca, _) = await h.Login(admin); var (ca2, _) = await h.Login(admin2);
        var target = await Inv(h, owner, admin);
        var path = Rev(target); var body = R("認可の検査");

        // ---- 認可：未認証401・一般403・担当管理者403・限定Cookie403・失効／停止／未確認／SecurityStamp変更は401・権限剥奪は403 -----------------------
        Check((await anon.Post(path, body)).Code == 401, "未認証は401");
        var g403 = await cg.Post(path, body);
        Check(g403.Code == 403 && !g403.Body.Contains("認可の検査"), "一般の利用者は403");
        Check((await ce.Post(path, body)).Code == 403, "担当管理者（全体管理者でない）は403");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Post(path, body)).Code == 403, $"限定Cookie（{scheme}）は管理者でも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "rv-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Post(path, body)).Code == 401, "失効後のセッションは401");
        foreach (var (tag, change) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await RoleChecks.Admin(h, "rv-" + tag); var (client, _) = await h.Login(seed);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); change(u); await d.SaveChangesAsync(); });
            Check((await client.Post(path, body)).Code == 401, $"{tag}は401");
        }
        var demoted = await RoleChecks.Admin(h, "rv-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Post(path, body)).Code == 403, "権限を外された管理者は次の要求から403（claimを信用せずDBで確認）");
        Check((await anon.Send(HttpMethod.Post, path, "{}")).Code == 401 && (await cg.Send(HttpMethod.Post, path, "{}")).Code == 403, "401／403は入力検査（400）より先");
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(path, body)).Code == 401 && (await ce.Post(path, body)).Code == 403 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 入力検査：拒否では何も書かない ---------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var bad = new (string Label, Resp R, string Expect)[]
        {
            ("理由が空", await ca.Post(path, R("")), "reason"), ("理由が空白だけ", await ca.Post(path, R(" \u3000 \n ")), "reason"), ("理由501字", await ca.Post(path, R(new string('あ', 501))), "reason"),
            ("理由に制御文字", await ca.Post(path, R("理\u0007由")), "reason"), ("理由に孤立CR", await ca.Post(path, R("理\r由")), "reason"), ("理由にゼロ幅文字", await ca.Post(path, R("理\u200B由")), "reason"),
            ("理由が文字列でない", await ca.Send(HttpMethod.Post, path, Raw("\"reason\":1")), "reason"), ("理由がnull", await ca.Send(HttpMethod.Post, path, Raw("\"reason\":null")), "reason"),
            ("理由に孤立サロゲート", await ca.Send(HttpMethod.Post, path, Raw("\"reason\":\"\\ud800\"")), "body"),
            ("operationIdが不正", await ca.Post(path, R("理由", "not-a-guid")), "operationId"), ("operationIdが空GUID", await ca.Post(path, R("理由", Guid.Empty.ToString())), "operationId"),
            ("余分な項目", await ca.Send(HttpMethod.Post, path, Raw("\"reason\":\"理由\",\"x\":1")), "body"), ("項目の欠落", await ca.Send(HttpMethod.Post, path, "{\"operationId\":\"" + Guid.NewGuid() + "\"}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, path, Raw("\"reason\":\"理由\",\"reason\":\"理由\"")), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, path, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, path, "{"), "body"),
            ("招待IDがGUIDでない", await ca.Post(Rev("not-a-guid"), body), "id"), ("招待IDが空GUID", await ca.Post(Rev(Guid.Empty.ToString()), body), "id"), ("招待IDが長い", await ca.Post(Rev(new string('a', 200)), body), "id")
        };
        foreach (var (label, r, expect) in bad) Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");
        Check(bad.All(x => !x.R.Body.Contains("理由") && !x.R.Body.Contains("あ")), "400の応答へ入力値を出さない");
        var missing = await ca.Post(Rev(Guid.NewGuid().ToString()), body);
        Check(missing.Code == 404 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "存在しない招待は404（何も書かない）");
        // 境界：理由はちょうど500字まで可、前後の空白は除く。
        var edge = await Inv(h, owner, admin);
        Check((await ca.Post(Rev(edge), R("  " + new string('い', 500) + "  "))).Code == 200 && (await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == edge).Select(i => i.RevocationReason).SingleAsync()))!.Length == 500, "理由はちょうど500字まで可（前後の空白は除く）");

        // ---- 失効：応答・行・監査・変わる表・他の招待は不変・既存ユーザーは不変 -------------------------------------------------------
        // 失効する招待で登録済みの利用者（人数を1消費済み）と、別の招待の利用者を用意する。
        var registered = await h.SeedUser("rv-registered");
        var victim = await Inv(h, owner, admin, limit: 3, uses: 1);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == registered.Id); u.InvitationId = victim; await d.SaveChangesAsync(); });
        var (cr, sessionBefore) = await h.Login(registered);
        var stampBefore = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == registered.Id).Select(u => u.SecurityStamp).SingleAsync());
        Check((await cr.Get("/api/ui/events")).Code == 200, "（前提）登録済みの利用者のセッションは失効前に200");
        var before = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == victim));
        var others = await OtherInvitations(h, victim);
        snapshot = await RoleChecks.All(h);
        var userSnapshotBefore = snapshot["AspNetUsers"];
        var ok = await ca.Post(Rev(victim), R("  誤って共有されたため\r\n緊急失効  "));
        var now = h.Clock.Now.ToUnixTimeSeconds(); var oj = ok.Json();
        Check(ok.Code == 200 && oj.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["id", "revokedAt", "state"]) && oj.GetProperty("id").GetString() == victim &&
            oj.GetProperty("state").GetString() == "Disabled" && oj.GetProperty("revokedAt").GetString() == h.Clock.Now.ToString("O"), "失効は200 {id,state:Disabled,revokedAt}。実際：" + ok.Body);
        var changedTables = RoleChecks.Changed(snapshot, await RoleChecks.All(h));
        Check(changedTables == "Audits,Invitations", "失効で変わる表は Invitations と Audits だけ（利用者・パスキー・セッション失効・確認チケット・プロフィールは不変）。実際：" + changedTables);
        var after = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == victim));
        Check(after.Disabled && after.RevokedBy == admin.Id && after.RevokedAt == now && after.RevocationReason == "誤って共有されたため\n緊急失効" && after.ProtectedToken == "" && after.TokenHash == before.TokenHash &&
            after.Uses == 1 && after.Limit == 3 && after.Expires == before.Expires && after.OwnerId == before.OwnerId && after.IssuerId == before.IssuerId && after.Created == before.Created && after.IssuanceSource == before.IssuanceSource && after.Purpose == before.Purpose,
            "招待の行：Disabled・RevokedBy・RevokedAt・理由（正規化）・ProtectedToken空・TokenHash残存・他の列は不変");
        Check(await OtherInvitations(h, victim) == others, "他の招待の行は1つも変わらない");
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == victim).ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "InvitationEmergencyRevoked" && audits[0].ActorId == admin.Id && audits[0].Id.StartsWith("ivr:") && audits[0].At == now, "監査は1行（InvitationEmergencyRevoked・EntityId＝招待ID・ivr:）");
        Check(AuditState.Parse(audits[0].BeforeState)?.Any(k => k.Value == "有効") == true && AuditState.Parse(audits[0].AfterState)?.Any(k => k.Value.StartsWith("無効")) == true && !(audits[0].BeforeState + audits[0].AfterState).Contains("誤って共有"), "招待の取り消しの監査に操作前後の状態データが残る（理由・リンクは入れない）");
        // 既存ユーザーは失効させない。
        var stampAfter = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == registered.Id).Select(u => u.SecurityStamp).SingleAsync());
        var regRow = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == registered.Id));
        Check((await RoleChecks.All(h))["AspNetUsers"] == userSnapshotBefore && stampAfter == stampBefore && regRow.Enabled && regRow.EmailConfirmed && regRow.InvitationId == victim, "既存ユーザーの行（SecurityStamp・Enabled・InvitationId）は不変");
        Check((await cr.Get("/api/ui/events")).Code == 200 && (await cr.Get("/api/ui/events")).Code == 200, "その招待で登録済みの利用者の既存セッションは失効後も200");
        var (cr2, _) = await h.Login(registered);
        Check((await cr2.Get("/api/ui/events")).Code == 200 && sessionBefore.Length > 0, "その招待で登録済みの利用者は失効後も新しくログインでき、セッションが200");

        // ---- 失効済み：409 alreadyRevoked（何も書かない）。旧記録（Disabledだけ・RevokedAtなし）も同じ -------------------------------------
        snapshot = await RoleChecks.All(h);
        var again = await ca.Post(Rev(victim), R("二度目"));
        Check(again.Code == 409 && Code(again) == "alreadyRevoked" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && !again.Body.Contains("二度目"), "失効済みへの新しい操作は409 alreadyRevoked（何も書かない）");
        var legacyDisabled = await Inv(h, owner, admin, disabled: true, source: null);
        snapshot = await RoleChecks.All(h);
        var legacy = await ca.Post(Rev(legacyDisabled), R("旧記録"));
        Check(legacy.Code == 409 && Code(legacy) == "alreadyRevoked" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "停止済みの旧記録（RevokedAtなし）への失効は409 alreadyRevoked");

        // ---- 期限切れ・満員・旧記録（IssuanceSourceなし）のリンクも失効できる -------------------------------------------------------------
        foreach (var (label, id) in new[] { ("期限切れ", await Inv(h, owner, admin, expiresOffset: -10)), ("満員", await Inv(h, owner, admin, limit: 2, uses: 2)), ("旧記録（IssuanceSourceなし）", await Inv(h, owner, admin, source: null)), ("依頼由来", await Inv(h, owner, admin, source: "Request")) })
        {
            snapshot = await RoleChecks.All(h);
            var r = await ca.Post(Rev(id), R(label + "の失効"));
            Check(r.Code == 200 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,Invitations" && (await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.Disabled && i.ProtectedToken == "" && i.RevokedAt != null).SingleAsync())), $"{label}のリンクも失効できる");
        }

        // ---- 冪等：同じ操作番号・同じ内容は現在の状態、内容違いは409 operationId、操作者ごとに独立 ------------------------------------------
        var idem = await Inv(h, owner, admin); var idem2 = await Inv(h, owner, admin);
        var op = Guid.NewGuid().ToString();
        var first = await ca.Post(Rev(idem), R("冪等", op));
        snapshot = await RoleChecks.All(h);
        h.Clock.Advance(TimeSpan.FromSeconds(5)); // 再送時の時刻でRevokedAtが変わらないこと（現在の状態を返す）
        var replay = await ca.Post(Rev(idem), R("冪等", op));
        Check(first.Code == 200 && replay.Code == 200 && replay.Body == first.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は200で同じ応答（時計が進んでも不変・何も書かない）");
        var diffReason = await ca.Post(Rev(idem), R("違う理由Z", op)); var diffTarget = await ca.Post(Rev(idem2), R("冪等", op));
        Check(diffReason.Code == 409 && Code(diffReason) == "operationId" && diffTarget.Code == 409 && Code(diffTarget) == "operationId" && !diffReason.Body.Contains("違う理由Z") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" &&
            !(await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == idem2).Select(i => i.Disabled).SingleAsync())), "同じ操作番号で理由違い・対象違いは409 operationId（失効済みより優先・何も書かない）");
        var otherAdmin = await ca2.Post(Rev(idem), R("冪等", op));
        Check(otherAdmin.Code == 409 && Code(otherAdmin) == "alreadyRevoked", "別の管理者は同じ操作番号でも独立（失効済みで409 alreadyRevoked）");
        var sameOp = Guid.NewGuid().ToString(); var fresh = await Inv(h, owner, admin);
        var par = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ca.Post(Rev(fresh), R("同一操作の並行", sameOp))));
        Check(par.All(r => r.Code == 200) && par.Select(r => r.Body).Distinct().Count() == 1 && (await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.EntityId == fresh && a.Action == "InvitationEmergencyRevoked"))) == 1, "同じ操作番号の10並列は全て同じ応答・監査は1行");

        // ---- 秘密値：応答・一覧・監査・ログへトークン（ハッシュ・保護値）も理由も出さない ----------------------------------------------------------
        var (secretId, secretToken) = await Real(h, ca);
        var secretRow = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == secretId));
        var secrets = new[] { secretToken, secretRow.TokenHash, secretRow.ProtectedToken };
        var noted = await ca.Post(Rev(secretId), R(Sentinel + " 理由一行目\n二行目"));
        var allAudits = string.Join("\n", (await h.Db(d => d.Audits.AsNoTracking().ToListAsync())).Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(noted.Code == 200 && !secrets.Any(s => noted.Body.Contains(s)) && !noted.Body.Contains(Sentinel), "応答にトークン・ハッシュ・保護値・理由を含めない");
        Check(!secrets.Any(s => allAudits.Contains(s)) && !allAudits.Contains(Sentinel) && !allAudits.Contains("理由一行目") && !allAudits.Contains("誤って共有") && !allAudits.Contains("緊急失効\n"), "監査へトークンも理由も書かない（種別とIDだけ）");
        Check(!secrets.Any(s => h.Logs.Text.Contains(s)) && !h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("誤って共有"), "ログへトークン・理由を出さない");
        var list = await ca.Get("/api/ui/administration/invitations");
        Check(list.Code == 200 && !secrets.Any(s => list.Body.Contains(s)) && !list.Body.Contains("ProtectedToken", StringComparison.OrdinalIgnoreCase) && !list.Body.Contains("TokenHash", StringComparison.OrdinalIgnoreCase) && list.Body.Contains(secretId) && list.Body.Contains("Disabled"),
            "管理者の招待一覧（失効の理由は管理者向けの既存DTOだけが返す）にトークン・ハッシュ・保護値がなく、失効が Disabled で出る。実際：" + list.Code);

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store -------------------------------------------------------------
        var rb = await Inv(h, owner, admin); var pb = Rev(rb);
        snapshot = await RoleChecks.All(h);
        string Make() => JsonSerializer.Serialize(R("境界"));
        Check((await ca.Send(HttpMethod.Post, pb, Make(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await ca.Send(HttpMethod.Post, pb, Make(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await ca.Send(HttpMethod.Post, pb, Make(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await ca.Send(HttpMethod.Post, pb, Make(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await ca.Send(HttpMethod.Post, pb + "?x=1", Make())).Code == 400, "クエリ文字列は400");
        Check((await ca.Send(HttpMethod.Post, pb, Make(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await ca.Send(HttpMethod.Post, pb, new string('x', InvitationWriteEndpoints.BodyLimit + 1))).Code == 413, "本文上限（4KiB）超は413");
        Check((await ca.Send(HttpMethod.Put, pb, Make())).Code == 405 && (await ca.Send(HttpMethod.Delete, pb, sendOrigin: true)).Code == 405 && (await ca.Get(pb)).Code == 405, "許可されないmethodは405");
        Check((await ca.Http.PostAsync(pb, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
    }

    // 実際の JoinService：失効後の登録開始・確認・状態取得・完了、既存ユーザーの継続、完了と失効の同時実行。
    static async Task RunJoinAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "rj-admin"); var (ca, _) = await h.Login(admin);

        // 対照：失効しない招待では、開始→確認→状態取得→完了が通り、人数が1増える（検査の配線の確認）。
        var (controlId, controlToken) = await Real(h, ca);
        var control = await Enroll(h, controlToken, "control");
        Check(control.Start == JoinStartResult.Accepted && control.Confirmation is not null, "（対照）失効しない招待で登録開始・確認ができる");
        using (var scope = h.App.Services.CreateScope())
            Check(await Svc(scope, new CaptureMail()).ValidateAsync(control.Confirmation!.Claims, CancellationToken.None) is not null, "（対照）失効しない招待で状態取得が通る");
        Check(await Complete(h, control.Confirmation!.Claims, "control") && (await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == controlId).Select(i => i.Uses).SingleAsync())) == 1, "（対照）失効しない招待で完了でき、人数が1増える");
        var controlUserId = await h.Db(d => d.Users.AsNoTracking().Where(u => u.InvitationId == controlId).Select(u => u.Id).SingleAsync());

        // 失効前に登録を始めていた人：未確認（確認前）・確認済み（完了前）・完了済み（既存ユーザー）。
        var (id, token) = await Real(h, ca, 5);
        var completed = await Enroll(h, token, "done");
        Check(completed.Confirmation is not null && await Complete(h, completed.Confirmation!.Claims, "done"), "（前提）失効前に1人が登録を完了している");
        var unconfirmed = await Enroll(h, token, "unconfirmed");   // 確認前に失効される人
        var confirmed = await Enroll(h, token, "confirmed");       // 確認済みで完了前に失効される人
        Check(unconfirmed.Start == JoinStartResult.Accepted && confirmed.Confirmation is not null, "（前提）失効前に登録を始めている人がいる");
        // 確認前の人の確認トークンは、確認前に取り出しておく（Enrollは確認まで進めるため、別に開始だけの人を作る）。
        var mailPending = new CaptureMail(); var pendingEmail = "rv-join-pending@example.invalid";
        using (var scope = h.App.Services.CreateScope())
            Check(await Svc(scope, mailPending).StartAsync(token, "合成 保留", "ごうせい ほりゅう", pendingEmail, CancellationToken.None) == JoinStartResult.Accepted && mailPending.TokenFor(pendingEmail) is not null, "（前提）確認前の人（確認メール発行済み）");
        var usesBefore = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.Uses).SingleAsync());
        var doneUserId = await h.Db(d => d.Users.AsNoTracking().Where(u => u.InvitationId == id && u.Enabled).Select(u => u.Id).SingleAsync());
        var (cu, _) = await h.Login(new Seed(doneUserId, "done"));
        var stampBefore = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == doneUserId).Select(u => u.SecurityStamp).SingleAsync());
        Check(usesBefore == 1 && (await cu.Get("/api/ui/events")).Code == 200, "（前提）完了済みの利用者のセッションは200");

        var snapshot = await RoleChecks.All(h);
        var revoke = await ca.Post(Rev(id), R("緊急失効"));
        Check(revoke.Code == 200 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,Invitations", "失効：全テーブルの指紋で変わるのは Audits と Invitations だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));

        // 失効済みトークンでの登録開始は、不明トークンと同じ結果（InvalidInvitation）で、何も書かない。
        snapshot = await RoleChecks.All(h);
        var revokedStart = await Enroll(h, token, "after-revoke"); var unknownStart = await Enroll(h, "unknown-" + token, "after-unknown");
        Check(revokedStart.Start == JoinStartResult.InvalidInvitation && revokedStart.Start == unknownStart.Start && revokedStart.Confirmation is null && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "失効済みトークンでの登録開始は不明トークンと同じ InvalidInvitation（何も書かない）");
        // 失効前に始めていた人：確認・状態取得・完了のどれも拒否され、人数は増えない。
        using (var scope = h.App.Services.CreateScope())
            Check(await Svc(scope, mailPending).ConfirmAsync(mailPending.TokenFor(pendingEmail)!, CancellationToken.None) is null, "失効前に開始した人の確認は拒否される");
        using (var scope = h.App.Services.CreateScope())
            Check(await Svc(scope, new CaptureMail()).ValidateAsync(confirmed.Confirmation!.Claims, CancellationToken.None) is null, "失効前に確認済みの人の状態取得は拒否される");
        Check(!await Complete(h, confirmed.Confirmation!.Claims, "confirmed"), "失効前に確認済みの人の完了は拒否される");
        var pendingUser = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Email == "rv-join-confirmed@example.invalid").Select(u => new { u.Enabled, u.EmailConfirmed }).SingleAsync());
        Check(!pendingUser.Enabled && !pendingUser.EmailConfirmed && (await h.Db(d => d.UserPasskeys.AsNoTracking().CountAsync(p => p.UserId == confirmed.Confirmation!.Claims.UserId))) == 0, "拒否された完了では利用者が有効化されず、パスキーも作られない");
        Check((await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.Uses).SingleAsync())) == usesBefore, "失効後の確認・状態取得・完了で人数（Uses）は増えない");

        // 既存ユーザー（登録完了済み）は失効させない。
        var done = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == doneUserId));
        Check(done.Enabled && done.EmailConfirmed && done.SecurityStamp == stampBefore && done.InvitationId == id && (await h.Db(d => d.UserPasskeys.AsNoTracking().CountAsync(p => p.UserId == doneUserId))) == 1, "その招待で登録済みの利用者は有効のまま・SecurityStamp不変・パスキー保持");
        Check((await cu.Get("/api/ui/events")).Code == 200, "その招待で登録済みの利用者の既存セッションは失効後も200");
        var (cu2, _) = await h.Login(new Seed(doneUserId, "done"));
        Check((await cu2.Get("/api/ui/events")).Code == 200, "その招待で登録済みの利用者は失効後も新しくログインできる");
        // 別の招待で登録済みの利用者にも影響しない。
        var control2 = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == controlUserId));
        Check(control2.Enabled && control2.InvitationId == controlId, "別の招待の登録済み利用者にも影響しない");
    }

    // 完了と失効の同時実行：結果が一貫する（完了が先なら人数1・有効化・パスキー、失効が先なら人数0・未有効化・パスキーなし。中間状態にならない）。
    static async Task RunConflictsAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "rc-admin"); var (ca, adminSession) = await h.Login(admin);
        var stamp = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == admin.Id).Select(u => u.SecurityStamp!).SingleAsync());
        var ses = new AccountPasskeySession(admin.Id, AuthenticationSession.Hash(adminSession), stamp);
        var completedFirst = 0; var revokedFirst = 0;
        for (var round = 0; round < 24; round++)
        {
            var (id, token) = await Real(h, ca, 5);
            var e = await Enroll(h, token, "race" + round);
            Check(e.Confirmation is not null, $"（前提）同時実行の前に確認済み（{round}）");
            using var scope = h.App.Services.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<InvitationRevokeService>();
            // 開始順を交互にし、片側に少し遅らせて両方の順序（完了が先・失効が先）を起こす。
            var gate = new TaskCompletionSource(); var delay = round % 3 * 2;
            var complete = Task.Run(async () => { await gate.Task; if (round % 2 == 1) await Task.Delay(delay); return await Complete(h, e.Confirmation!.Claims, "race" + round); });
            var revoke = Task.Run(async () => { await gate.Task; if (round % 2 == 0) await Task.Delay(delay); return await svc.RevokeAsync(ses, new InvitationRevokeInput(Guid.NewGuid().ToString(), id, "同時実行"), CancellationToken.None); });
            gate.SetResult();
            await Task.WhenAll(complete, revoke);
            var uses = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.Uses).SingleAsync());
            var user = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == e.Confirmation!.Claims.UserId));
            var passkeys = await h.Db(d => d.UserPasskeys.AsNoTracking().CountAsync(p => p.UserId == user.Id));
            var row = await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == id));
            Check(revoke.Result.Status == EventAdminStatus.Ok && row.Disabled && row.ProtectedToken == "", $"同時実行（{round}）：失効は必ず成功し招待は失効状態");
            Check(complete.Result ? uses == 1 && user.Enabled && passkeys == 1 : uses == 0 && !user.Enabled && passkeys == 0, $"同時実行（{round}）：完了{(complete.Result ? "成功" : "拒否")}と人数{uses}・有効化{user.Enabled}・パスキー{passkeys}が一貫");
            if (complete.Result) completedFirst++; else revokedFirst++;
        }
        Console.WriteLine($"  （参考）完了と失効の同時実行24回：完了が先 {completedFirst}、失効が先 {revokedFirst}");

        // 20並列（2管理者）の同じ招待の失効：成功1件・残りは alreadyRevoked・監査1行。
        var admin2 = await RoleChecks.Admin(h, "rc-admin2"); var (ca2, _) = await h.Login(admin2);
        await ca.Csrf(); await ca2.Csrf();
        var target = (await Real(h, ca)).Id;
        var race = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : ca2).Post(Rev(target), R("並行" + i))));
        Check(race.Count(r => r.Code == 200) == 1 && race.Count(r => r.Code == 409 && Code(r) == "alreadyRevoked") == 19 && (await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.EntityId == target && a.Action == "InvitationEmergencyRevoked"))) == 1,
            "20並列（2管理者）で成功1件・残りは409 alreadyRevoked・監査1行。実際：" + string.Join(",", race.Select(r => r.Code)));

        // 権限剥奪：トランザクション内の再確認（HTTPの事前確認を通らない経路でも書かない）。
        var t2 = (await Real(h, ca)).Id;
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == admin.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var before = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var r = await scope.ServiceProvider.GetRequiredService<InvitationRevokeService>().RevokeAsync(ses, new InvitationRevokeInput(Guid.NewGuid().ToString(), t2, "権限剥奪"), CancellationToken.None);
            Check(r.Status == EventAdminStatus.Forbidden && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "権限を外された管理者はトランザクション内の再確認で拒否される（何も書かない）");
        }
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == admin.Id); u.Enabled = false; u.IsAdmin = true; await d.SaveChangesAsync(); });
        before = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var r = await scope.ServiceProvider.GetRequiredService<InvitationRevokeService>().RevokeAsync(ses, new InvitationRevokeInput(Guid.NewGuid().ToString(), t2, "停止"), CancellationToken.None);
            Check(r.Status == EventAdminStatus.Unauthorized && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "停止された操作者はトランザクション内で未認証扱い（何も書かない）");
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "rb-admin"); var owner = await h.SeedUser("rb-owner"); var (c, _) = await h.Login(admin);
        async Task Trigger(string table, string name, string when) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var id = await Inv(h, owner, admin); var op = Guid.NewGuid().ToString();
        foreach (var (table, name, when) in new[] { ("Audits", "r_fail_audit", "INSERT"), ("Invitations", "r_fail_upd", "UPDATE") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, name, when);
            var failed = await c.Post(Rev(id), R("巻き戻し", op));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"{table}の{when}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("巻き戻し") && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言（例外本文・理由を出さない）");
            await Drop(name);
        }
        var ok = await c.Post(Rev(id), R("巻き戻し", op));
        Check(ok.Code == 200 && (await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.Disabled).SingleAsync())), "失敗は記録を残さず、同じ操作番号で送り直せる");
        Check(!h.Logs.Text.Contains("巻き戻し"), "失敗時もログへ理由を出さない（EF Coreの失敗ログのパラメーター値は既定で伏せられる）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.InvitationRevokeUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "rl-a"); var b = await RoleChecks.Admin(limited, "rl-b"); var owner = await limited.SeedUser("rl-owner");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Rev(await Inv(limited, owner, a)), R("流量"))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限3で429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Rev(await Inv(limited, owner, b)), R("別の管理者"))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Rev(await Inv(limited, owner, a)), R("窓が過ぎた"))).Code == 200, "窓が過ぎれば再び通る");
            var defaults = new EventAdminOptions();
            Check(defaults.InvitationRevokeUserPermitLimit == 30 && defaults.Window == TimeSpan.FromMinutes(1), "既定は失効30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "rl-ip"); var owner = await limited.SeedUser("rl-ip-owner"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Rev(await Inv(limited, owner, a)), R("IP" + i))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
    }
}
