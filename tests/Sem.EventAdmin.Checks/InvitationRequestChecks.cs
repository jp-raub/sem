#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 招待依頼の送信API（POST /api/ui/invitations/requests。WP23 PR①。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。
/// </summary>
static class InvitationRequestChecks
{
    const string Send = "/api/ui/invitations/requests";
    const string Sentinel = "SENTINEL-INVITATION-REASON-4c9e";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Req(string reason, int count = 1, int days = 1, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["reason"] = reason, ["count"] = count, ["days"] = days };
    // 受信箱通知のId（製品側の InboxNotifications.Id と同じ規則を検査側で独立に計算する）。
    static string NtfId(string kind, string businessId, string userId) =>
        "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + "|" + businessId + "|" + userId)))[..60];
    static string Raw(string fields) => "{\"operationId\":\"" + Guid.NewGuid() + "\"," + fields + "}";

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "iv-admin"); var general = await h.SeedUser("iv-general");
        var anon = h.NewClient();
        var (cg, _) = await h.Login(general); var (ca, _) = await h.Login(admin);
        // 通知の宛先の検査用：有効な全体管理者がもう1人・停止中／メール未確認の全体管理者・担当管理者（イベント担当だけで全体管理者ではない）
        var admin2 = await RoleChecks.Admin(h, "iv-admin2"); var adminOff = await RoleChecks.Admin(h, "iv-admin-off"); var adminUnconfirmed = await RoleChecks.Admin(h, "iv-admin-unc");
        var manager = await h.SeedUser("iv-manager");
        await h.Db(async d => { foreach (var u in await d.Users.Where(x => x.Id == adminOff.Id || x.Id == adminUnconfirmed.Id).ToListAsync()) { if (u.Id == adminOff.Id) u.Enabled = false; else u.EmailConfirmed = false; } await d.SaveChangesAsync(); });
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "招待通知検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）担当管理者用のイベント作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync())) == 0, "（前提）通知は0件から始まる");

        // ---- 認可：未認証・限定Cookie・失効・停止・メール未確認・SecurityStamp変更。拒否では何も書かない -----------------------------------
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Send, Req("未認証"))).Code == 401, "未認証は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{general.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Post(Send, Req("限定"))).Code == 403, $"限定Cookie（{scheme}）は403");
        }
        var revokedSeed = await h.SeedUser("iv-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Post(Send, Req("失効"))).Code == 401, "失効後は401");
        var stamped = await h.SeedUser("iv-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Post(Send, Req("古い"))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await h.SeedUser("iv-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Post(Send, Req("停止"))).Code == 401, "停止中の利用者は401");
        var unconfirmed = await h.SeedUser("iv-unconfirmed"); var (unconfirmedClient, _) = await h.Login(unconfirmed);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == unconfirmed.Id); u.EmailConfirmed = false; await d.SaveChangesAsync(); });
        Check((await unconfirmedClient.Post(Send, Req("未確認"))).Code == 401, "メール未確認は401");
        // 権限の確認が入力検査より先：不正な入力でも未認証・失効は400でなく401
        Check((await anon.Send(HttpMethod.Post, Send, "{}")).Code == 401 && (await revoked.Send(HttpMethod.Post, Send, "{}")).Code == 401, "401は入力検査（400）より先");
        snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Send, Req("未認証"))).Code == 401 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 入力検査：拒否では何も書かない -------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var bad = new (string Label, Resp R, string Expect)[]
        {
            ("理由が空", await cg.Post(Send, Req("")), "reason"), ("理由が空白だけ", await cg.Post(Send, Req(" \u3000 \n ")), "reason"),
            ("理由501字", await cg.Post(Send, Req(new string('あ', 501))), "reason"), ("理由に制御文字", await cg.Post(Send, Req("理由\u0007")), "reason"),
            ("理由に孤立CR", await cg.Post(Send, Req("理由\r理由")), "reason"), ("理由にゼロ幅文字", await cg.Post(Send, Req("理\u200B由")), "reason"),
            ("理由が文字列でない", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":1,\"count\":1,\"days\":1")), "reason"),
            ("理由がnull", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":null,\"count\":1,\"days\":1")), "reason"),
            ("理由に孤立サロゲート", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"\\ud800\",\"count\":1,\"days\":1")), "body"),
            ("人数0", await cg.Post(Send, Req("理由", 0)), "count"), ("人数6", await cg.Post(Send, Req("理由", 6)), "count"), ("人数が負", await cg.Post(Send, Req("理由", -1)), "count"),
            ("人数が小数", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":1.5,\"days\":1")), "count"),
            ("人数が文字列", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":\"1\",\"days\":1")), "count"),
            ("日数0", await cg.Post(Send, Req("理由", 1, 0)), "days"), ("日数8", await cg.Post(Send, Req("理由", 1, 8)), "days"),
            ("日数が小数", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":1,\"days\":1.5")), "days"),
            ("日数がnull", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":1,\"days\":null")), "days"),
            ("operationIdが不正", await cg.Post(Send, Req("理由", 1, 1, "not-a-guid")), "operationId"), ("operationIdが空GUID", await cg.Post(Send, Req("理由", 1, 1, Guid.Empty.ToString())), "operationId"),
            ("余分な項目", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":1,\"days\":1,\"x\":1")), "body"),
            ("項目の欠落", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"count\":1")), "body"),
            ("重複した項目", await cg.Send(HttpMethod.Post, Send, Raw("\"reason\":\"理由\",\"reason\":\"理由\",\"count\":1,\"days\":1")), "body"),
            ("本文が配列", await cg.Send(HttpMethod.Post, Send, "[]"), "body"), ("本文がJSONでない", await cg.Send(HttpMethod.Post, Send, "{"), "body")
        };
        foreach (var (label, r, expect) in bad)
            Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad.All(x => !x.R.Body.Contains("理由")), "400の応答へ入力値を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 成功：一般の利用者・管理者とも送れる。行・監査・応答の形 -------------------------------------------------------------
        var reason500 = new string('い', 500);
        snapshot = await RoleChecks.All(h);
        var ok = await cg.Post(Send, Req("  一行目\r\n二行目  ", 5, 7)); // CRLF→LF・前後の空白をtrim・人数・日数の上限は可
        var okJson = ok.Json();
        Check(ok.Code == 200 && okJson.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["count", "createdAt", "days", "id", "status"]) && okJson.GetProperty("status").GetString() == "Pending" &&
            okJson.GetProperty("count").GetInt32() == 5 && okJson.GetProperty("days").GetInt32() == 7 && okJson.GetProperty("createdAt").GetString() == h.Clock.Now.ToString("O"), "一般の利用者は200 {id,status:Pending,count,days,createdAt}。実際：" + ok.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "AdminNotificationDeliveries,Audits,InvitationRequests,Messages", "変わる表はInvitationRequests・Audits・Messages・管理者向け通知の配信行だけ（端末のない管理者はメールが必須。Invitations・利用者は不変）。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var id = okJson.GetProperty("id").GetString()!;
        var row = await h.Db(d => d.InvitationRequests.AsNoTracking().SingleAsync(r => r.Id == id));
        Check(row.UserId == general.Id && row.Reason == "一行目\n二行目" && row.Count == 5 && row.Days == 7 && row.Status == "Pending" && row.Created == h.Clock.Now.ToUnixTimeSeconds() && row.DecidedBy is null && row.DecidedAt is null && row.DecisionComment is null, "依頼の行（理由は正規化・Pending・未判断）");
        var audit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == id).ToListAsync());
        Check(audit.Count == 1 && audit[0].Action == "InvitationRequested" && audit[0].ActorId == general.Id && audit[0].Id.StartsWith("ivq:") && audit[0].At == row.Created, "監査は1行（InvitationRequested・EntityId=依頼ID・操作者）");
        // ---- 受信箱通知：有効な全体管理者（依頼者本人を除く）へ1件ずつ。固定文言・理由等を含まない・宛先本人だけが読める ------------------------------------------
        var notified = await h.Db(d => d.Messages.AsNoTracking().ToListAsync());
        Check(notified.Count == 2 && notified.Select(m => m.UserId).Order().SequenceEqual(new[] { admin.Id, admin2.Id }.Order()), "有効な全体管理者2人へ1件ずつ（停止中・メール未確認・一般・担当管理者・依頼者本人には届かない）。実際：" + notified.Count);
        Check(notified.All(m => m.Id == NtfId("InvitationRequested", id, m.UserId) && m.Id.Length <= 64 && m.Title == InvitationRequestService.NotificationTitle && m.Body == InvitationRequestService.NotificationBody && m.Created == row.Created && m.ReadAt is null),
            "通知のId（ntf:+SHA256先頭60桁）・固定の件名と本文・作成時刻・未読");
        Check(notified.All(m => !(m.Title + m.Body).Contains("一行目") && !(m.Title + m.Body).Contains("二行目") && !(m.Title + m.Body).Contains("@") && !(m.Title + m.Body).Contains(id)), "通知の件名・本文に理由・メール・依頼IDを含めない");
        var (cAdmin2, _) = await h.Login(admin2); var (cManager, _) = await h.Login(manager);
        var unread2 = (await cAdmin2.Get("/api/ui/messages/unread")).Json(); var unreadGeneral = (await cg.Get("/api/ui/messages/unread")).Json(); var unreadManager = (await cManager.Get("/api/ui/messages/unread")).Json();
        Check(unread2.GetProperty("count").GetInt32() == 1 && unreadGeneral.GetProperty("count").GetInt32() == 0 && unreadManager.GetProperty("count").GetInt32() == 0, "MessageReaderで宛先の管理者の未読数が増え、依頼者・担当管理者は増えない");
        var inbox2 = (await cAdmin2.Get("/api/ui/messages")).Json().GetProperty("messages");
        Check(inbox2.GetArrayLength() == 1 && inbox2[0].GetProperty("title").GetString() == InvitationRequestService.NotificationTitle, "宛先本人の受信箱に件名が出る");
        var ownId = notified.Single(m => m.UserId == admin.Id).Id;
        Check((await cAdmin2.Get("/api/ui/messages/" + ownId)).Code == 404 && (await cAdmin2.Get("/api/ui/messages/" + notified.Single(m => m.UserId == admin2.Id).Id)).Code == 200, "他人宛の通知は読めず404、本人宛は200");
        var auditText = string.Join("\n", (await h.Db(d => d.Audits.AsNoTracking().ToListAsync())).Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId));
        Check(!auditText.Contains("一行目") && !auditText.Contains("ntf:"), "監査へ理由・通知を書かない");
        Check((await ca.Post(Send, Req(reason500, 1, 1))).Code == 200, "管理者も送れる（ちょうど500字は可）");
        Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == admin.Id))) == 1 && (await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == admin2.Id))) == 2, "管理者が送った依頼は他の管理者だけへ通知（本人宛は増えない）");
        Check((await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == admin.Id && r.Reason.Length == 500))) == 1, "500字の理由をそのまま保存");

        // ---- 確認待ちは1件：2件目は409 pendingExists。判断済みなら再び送れる -------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var second = await cg.Post(Send, Req("二件目"));
        Check(second.Code == 409 && Code(second) == "pendingExists" && !second.Body.Contains("二件目") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "確認待ちがあれば409 pendingExists（何も書かない）");
        await h.Db(d => d.InvitationRequests.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Rejected")));
        var third = await cg.Post(Send, Req("判断後の依頼"));
        Check(third.Code == 200 && third.Json().GetProperty("id").GetString() != id, "判断済み（Rejected）なら新しい依頼を送れる");
        Check((await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == general.Id))) == 2, "依頼は2行");

        // ---- 冪等：同じ操作番号・同じ内容の再送は同じ依頼、内容違いは409 operationId、操作番号は操作者ごと ------------------------
        var user2 = await h.SeedUser("iv-idem"); var (c2, _) = await h.Login(user2); var user3 = await h.SeedUser("iv-idem2"); var (c3, _) = await h.Login(user3);
        var op = Guid.NewGuid().ToString();
        var first = await c2.Post(Send, Req("冪等検査", 2, 3, op));
        snapshot = await RoleChecks.All(h);
        var replay = await c2.Post(Send, Req("冪等検査", 2, 3, op));
        Check(first.Code == 200 && replay.Code == 200 && replay.Body == first.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は200で同じ依頼（行も監査も通知も増えない）");
        var different = await c2.Post(Send, Req("違う内容Z", 2, 3, op));
        var differentCount = await c2.Post(Send, Req("冪等検査", 3, 3, op));
        Check(different.Code == 409 && Code(different) == "operationId" && !different.Body.Contains("違う内容Z") && differentCount.Code == 409 && Code(differentCount) == "operationId" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で内容違いは409 operationId（確認待ちより優先）");
        var other = await c3.Post(Send, Req("別の利用者の内容", 1, 1, op));
        Check(other.Code == 200 && other.Json().GetProperty("id").GetString() != first.Json().GetProperty("id").GetString(), "操作番号は操作者ごとに独立");
        // 判断後の再送も同じ依頼の現在の状態を返す（再作成しない）
        var firstId = first.Json().GetProperty("id").GetString()!;
        await h.Db(d => d.InvitationRequests.Where(r => r.Id == firstId).ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Approved")));
        var replayLater = await c2.Post(Send, Req("冪等検査", 2, 3, op));
        Check(replayLater.Code == 200 && replayLater.Json().GetProperty("id").GetString() == firstId && replayLater.Json().GetProperty("status").GetString() == "Approved" && (await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == user2.Id))) == 1, "判断後の再送は再作成せず現在の状態を返す");

        // 並行の各依頼の通知数の基準（この時点の管理者宛の通知数）
        var messagesBefore = await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == admin2.Id));
        // ---- 並行：同じ利用者の20並列 → 成功は1件（別の操作番号は409 pendingExists）・同じ操作番号は全て同じ依頼 ------------------------
        var user4 = await h.SeedUser("iv-race"); var (c4, _) = await h.Login(user4);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => c4.Post(Send, Req("並行" + i))));
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "pendingExists") == 19 && (await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == user4.Id))) == 1,
            "20並列で成功1件・残りは409 pendingExists・依頼は1行。実際：" + string.Join(",", results.Select(r => r.Code + (r.Code is 200 or 409 ? "" : ":" + r.Body))));
        Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId == admin2.Id))) == messagesBefore + 1, "20並列でも管理者への通知は成功した1件分だけ増える");
        var user5 = await h.SeedUser("iv-race2"); var (c5, _) = await h.Login(user5); var sameOp = Guid.NewGuid().ToString();
        var sameResults = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => c5.Post(Send, Req("同一操作", 1, 1, sameOp))));
        Check(sameResults.All(r => r.Code == 200) && sameResults.Select(r => r.Body).Distinct().Count() == 1 && (await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == user5.Id))) == 1, "同じ操作番号の10並列は全て200で同じ依頼・依頼は1行。実際：" + string.Join(",", sameResults.Select(r => r.Code + (r.Code == 200 ? "" : ":" + r.Body))));

        // ---- 監査・ログへ理由が出ない -------------------------------------------------------------------------------------------------
        var user6 = await h.SeedUser("iv-audit"); var (c6, _) = await h.Login(user6);
        Check((await c6.Post(Send, Req(Sentinel + " 一行目\n二行目"))).Code == 200, "（前提）検出用の理由で送信");
        var audits = await h.Db(d => d.Audits.AsNoTracking().ToListAsync());
        var text = string.Join("\n", audits.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(audits.Count(x => x.Action == "InvitationRequested") >= 6 && !text.Contains(Sentinel) && !text.Contains("一行目") && !text.Contains("冪等検査") && !text.Contains("判断後の依頼"), "監査に理由を書かない（種別とIDだけ）");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("冪等検査") && !h.Logs.Text.Contains("二件目"), "ログへ理由を出さない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・既存の405 ---------------------------------------------
        var user7 = await h.SeedUser("iv-boundary"); var (c7, _) = await h.Login(user7);
        string Json() => JsonSerializer.Serialize(Req("境界"));
        snapshot = await RoleChecks.All(h);
        Check((await c7.Send(HttpMethod.Post, Send, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await c7.Send(HttpMethod.Post, Send, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await c7.Send(HttpMethod.Post, Send, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await c7.Send(HttpMethod.Post, Send, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await c7.Send(HttpMethod.Post, Send + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await c7.Send(HttpMethod.Post, Send, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(InvitationWriteEndpoints.BodyLimit == 4 * 1024 && (await c7.Send(HttpMethod.Post, Send, new string('x', InvitationWriteEndpoints.BodyLimit + 1))).Code == 413, "本文上限（4KiB）超は413");
        Check((await c7.Send(HttpMethod.Put, Send, Json())).Code == 405 && (await c7.Send(HttpMethod.Delete, Send, sendOrigin: true)).Code == 405 && (await c7.Get(Send)).Code == 405, "許可されないmethodは405");
        Check((await c7.Http.PostAsync(Send, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
    }

    // 途中失敗の巻き戻し（トリガー注入）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var user = await h.SeedUser("ir-user"); var (c, _) = await h.Login(user);
        await RoleChecks.Admin(h, "ir-admin"); // 通知の宛先（Messagesへの書込みを実際に起こす）
        async Task Trigger(string table, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var op = Guid.NewGuid().ToString();
        foreach (var (table, name) in new[] { ("Audits", "i_fail_audit"), ("InvitationRequests", "i_fail_request"), ("Messages", "i_fail_message") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, name);
            var failed = await c.Post(Send, Req("巻き戻し", 1, 1, op));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"{table}のINSERTが失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("巻き戻し") && failed.Json().GetProperty("error").GetString() == "送信できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文・理由を出さない");
            await Drop(name);
        }
        var ok = await c.Post(Send, Req("巻き戻し", 1, 1, op));
        Check(ok.Code == 200 && (await h.Db(d => d.InvitationRequests.AsNoTracking().CountAsync(r => r.UserId == user.Id))) == 1, "失敗は記録を残さず、同じ操作番号で送り直せる");
        Check(!h.Logs.Text.Contains("巻き戻し"), "失敗時もログへ理由を出さない");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.InvitationRequestUserPermitLimit = 3))
        {
            var a = await limited.SeedUser("il-a"); var b = await limited.SeedUser("il-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Send, Req("流量" + i))).Code); // 1件目は200、以降は409でも流量を消費する
            Check(codes.Take(3).All(x => x != 429) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Send, Req("別の利用者"))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Send, Req("窓が過ぎた"))).Code is 200 or 409, "窓が過ぎれば再び通る（429でない）");
            Check(new EventAdminOptions().InvitationRequestUserPermitLimit == 5 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は5回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await limited.SeedUser("il-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Send, Req("IP" + i))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
    }
}
