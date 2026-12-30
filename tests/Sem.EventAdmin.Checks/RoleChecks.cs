#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 全体管理者による全体管理権限の付与・解除API（POST /api/ui/admin/users/roles。WP22 PR①。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。他の検査と状態を共有しないよう、使える全体管理者の人数に依存する検査は専用のHarness（専用DB）で行う。
/// </summary>
static class RoleChecks
{
    const string Roles = "/api/ui/admin/users/roles", Create = "/api/ui/events", Editor = "/api/ui/event-creation/editor";
    const string Sentinel = "SENTINEL-ADMIN-ROLE-9e4f";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static object Item(string id, bool expected, bool isAdmin) => new Dictionary<string, object?> { ["userId"] = id, ["expectedIsAdmin"] = expected, ["isAdmin"] = isAdmin };
    static Dictionary<string, object?> Req(params object[] changes) => new() { ["operationId"] = Guid.NewGuid().ToString(), ["changes"] = changes };
    static Dictionary<string, object?> ReqOp(string op, params object[] changes) => new() { ["operationId"] = op, ["changes"] = changes };
    static object Grant(Seed u) => Item(u.Id, false, true);
    static object Revoke(Seed u) => Item(u.Id, true, false);

    // 表の全行・全列の指紋（ADOで SELECT * を読む。列が増えても漏れない）。
    internal static async Task<string> Fp(Harness h, string table, string where = "1=1") => await h.Db(async d =>
    {
        var connection = d.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" WHERE {where} ORDER BY rowid";
            await using var reader = await command.ExecuteReaderAsync();
            var text = new StringBuilder();
            while (await reader.ReadAsync())
            {
                for (var i = 0; i < reader.FieldCount; i++) text.Append(reader.GetName(i)).Append('=').Append(reader.IsDBNull(i) ? "<null>" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
                text.Append('\n');
            }
            return text.ToString();
        }
        finally { await connection.CloseAsync(); }
    });
    /// <summary>全テーブルの指紋のハッシュ（巻き戻しの確認：1つの表・1つの列の変化も検出する）。</summary>
    internal static async Task<Dictionary<string, string>> All(Harness h)
    {
        var names = await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").ToListAsync());
        var result = new Dictionary<string, string>();
        foreach (var n in names) result[n] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await Fp(h, n))));
        return result;
    }
    internal static string Changed(Dictionary<string, string> a, Dictionary<string, string> b) => string.Join(",", a.Keys.Where(k => a[k] != b[k]).OrderBy(k => k));

    static async Task<string> UserFp(Harness h, string id) => await Fp(h, "AspNetUsers", $"Id='{id}'");
    static async Task<bool> IsAdmin(Harness h, Seed u) => await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.IsAdmin).SingleAsync());
    static async Task Set(Harness h, Seed u, Action<ApplicationUser> change) => await h.Db(async d => { var x = await d.Users.SingleAsync(y => y.Id == u.Id); change(x); await d.SaveChangesAsync(); });

    internal static async Task<Seed> Admin(Harness h, string tag) => await h.SeedUser(tag, admin: true);

    static string StripColumns(string rowFp, params string[] columns)
    {
        foreach (var c in columns) rowFp = System.Text.RegularExpressions.Regex.Replace(rowFp, "(^|\\|)" + c + "=[^|]*\\|", "$1");
        return rowFp;
    }

    static PasskeyRecoveryOperation RecOp(string user, string status, long expiresAt, string adminId, bool emailConfirmed = false)
    {
        var host = status == "HostPrepared";
        return new()
        {
            Id = "role-op-" + user, UserId = user, RecoveryMode = host ? "HostEmergency" : "Administrator", ActorType = host ? "HostOperator" : "Administrator", ActorId = host ? "host" : adminId,
            AdminId = host ? null : adminId, BackupId = host ? new string('c', 64) : null, Reason = "synthetic",
            Status = status, EmailHash = new string('a', 64), SecurityStamp = "synthetic", TokenHash = new string('b', 64), CreatedAt = 1, ExpiresAt = expiresAt,
            EmailVerifiedAt = emailConfirmed ? 1 : null, DisabledForRecovery = true
        };
    }

    static AccountPasskeySession Session(Harness h, Seed u)
    {
        var stamp = h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.SecurityStamp!).SingleAsync()).GetAwaiter().GetResult();
        return new AccountPasskeySession(u.Id, "role-session-" + u.Id, stamp);
    }

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunLastAdminAsync();
        await RunConcurrencyAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var a = await Admin(h, "ro-a"); var b = await Admin(h, "ro-b"); var c = await Admin(h, "ro-c");
        var general = await h.SeedUser("ro-general"); var manager = await h.SeedUser("ro-manager");
        var u1 = await h.SeedUser("ro-u1", "合成 利用者一"); var u2 = await h.SeedUser("ro-u2"); var u3 = await h.SeedUser("ro-u3");
        var bootstrap = await h.SeedUser("ro-boot", admin: true); await Set(h, bootstrap, u => u.Bootstrap = true);
        var anon = h.NewClient();
        var (ca, _) = await h.Login(a);
        var now = h.Clock.Now.ToUnixTimeSeconds();

        // 既存イベントと、その監査ログ（イベント別の監査に権限変更が混ざらないことの確認用）。
        var presets = (await ca.Get(Editor)).Json();
        var created = await ca.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "権限検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）既存イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var auditBefore = (await ca.Get($"/api/ui/events/{eventId}/audit")).Body;

        // ---- 認可：未認証・限定Cookie・失効・stamp・停止・権限なし（毎回DBで確認）。拒否では何も書かない ------------------------------
        var revokedSeed = await Admin(h, "ro-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Editor)).Code == 401, "失効後は401");
        var stamped = await Admin(h, "ro-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await Set(h, stamped, u => u.SecurityStamp = "changed");
        Check((await stampedClient.Get(Editor)).Code == 401, "SecurityStamp変更後は401");
        var disabledAdmin = await Admin(h, "ro-disabled"); var (disabledClient, _) = await h.Login(disabledAdmin);
        await Set(h, disabledAdmin, u => u.Enabled = false);
        Check((await disabledClient.Get(Editor)).Code == 401, "停止中の全体管理者は401");
        var demoted = await Admin(h, "ro-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await Set(h, demoted, u => u.IsAdmin = false);
        Check((await demotedClient.Get(Editor)).Code == 403, "権限が外れた後は（古いclaimがあっても）403");
        var (cg, _) = await h.Login(general);
        Check((await cg.Post(Roles, Req(Grant(u1)))).Code == 403, "一般利用者は403");
        Check((await cg.Post(Roles, new { bad = 1 })).Code == 403 && (await cg.Send(HttpMethod.Post, Roles, "{}")).Code == 403, "一般利用者へ入力検査の結果（400）を返さず403");
        var (cm, _) = await h.Login(manager);
        var limitedClients = new List<(string Kind, Client Client)>();
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{a.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            limitedClients.Add((kind, limited));
        }
        var before = await All(h); // ここまでが前提の準備。以後の拒否では何も書かない
        Check((await anon.Post(Roles, Req(Grant(u1)))).Code == 401, "未認証は401");
        foreach (var (kind, limited) in limitedClients) Check((await limited.Post(Roles, Req(Grant(u1)))).Code == 403, "限定Cookie(" + kind + ")は403（全体管理者のIDでも）");
        Check((await revoked.Post(Roles, Req(Grant(u1)))).Code == 401 && (await stampedClient.Post(Roles, Req(Grant(u1)))).Code == 401 && (await disabledClient.Post(Roles, Req(Grant(u1)))).Code == 401 && (await demotedClient.Post(Roles, Req(Grant(u1)))).Code == 403 && (await cg.Post(Roles, Req(Grant(u1)))).Code == 403 && (await cm.Post(Roles, Req(Grant(u1)))).Code == 403, "拒否の再確認（書込みなしの確認用）");
        Check((await cm.Post(Roles, Req(Grant(u1)))).Code == 403, "担当管理者も403");
        var denied = await cg.Post(Roles, Req(Grant(u1)));
        Check(!denied.Body.Contains(u1.Id) && !denied.Body.Contains("合成"), "拒否の応答へ対象を出さない");
        Check(Changed(before, await All(h)) == "", "拒否された要求では何も書かない（全テーブル不変）");

        // ---- 入力検査（400）。固定コードだけ・何も書かない -----------------------------------------------------------------
        async Task Invalid(string label, string code, string body)
        {
            var r = await ca.Send(HttpMethod.Post, Roles, body);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"400 {code}：{label}");
        }
        string Op() => Guid.NewGuid().ToString();
        string Body(string op, string changes) => "{\"operationId\":\"" + op + "\",\"changes\":" + changes + "}";
        string One(string id = "x", string expected = "false", string isAdmin = "true") => "{\"userId\":\"" + id + "\",\"expectedIsAdmin\":" + expected + ",\"isAdmin\":" + isAdmin + "}";
        await Invalid("本文が配列", "body", "[]");
        await Invalid("本文が空オブジェクト", "body", "{}");
        await Invalid("余分な項目", "body", "{\"operationId\":\"" + Op() + "\",\"changes\":[" + One(u1.Id) + "],\"extra\":1}");
        await Invalid("重複キー", "body", "{\"operationId\":\"" + Op() + "\",\"operationId\":\"" + Op() + "\",\"changes\":[" + One(u1.Id) + "]}");
        await Invalid("operationIdが数値", "operationId", "{\"operationId\":1,\"changes\":[" + One(u1.Id) + "]}");
        await Invalid("operationIdがGUIDでない", "operationId", Body(Sentinel, "[" + One(u1.Id) + "]"));
        await Invalid("operationIdが空のGUID", "operationId", Body(Guid.Empty.ToString(), "[" + One(u1.Id) + "]"));
        await Invalid("changesが配列でない", "changes", Body(Op(), "{}"));
        await Invalid("changesが空", "changes", Body(Op(), "[]"));
        await Invalid("changesが101件", "changes", Body(Op(), "[" + string.Join(",", Enumerable.Range(0, 101).Select(i => One("u" + i))) + "]"));
        await Invalid("要素がオブジェクトでない", "changes", Body(Op(), "[1]"));
        await Invalid("要素に余分な項目", "changes", Body(Op(), "[{\"userId\":\"x\",\"expectedIsAdmin\":false,\"isAdmin\":true,\"name\":\"" + Sentinel + "\"}]"));
        await Invalid("要素の項目が欠ける", "changes", Body(Op(), "[{\"userId\":\"x\",\"isAdmin\":true}]"));
        await Invalid("userIdが数値", "userId", Body(Op(), "[{\"userId\":1,\"expectedIsAdmin\":false,\"isAdmin\":true}]"));
        await Invalid("userIdが空", "userId", Body(Op(), "[" + One("") + "]"));
        await Invalid("userIdが129字", "userId", Body(Op(), "[" + One(new string('x', 129)) + "]"));
        await Invalid("userIdに制御文字", "userId", Body(Op(), "[" + One("a\\u0007b") + "]"));
        await Invalid("userIdが重複", "userId", Body(Op(), "[" + One(u1.Id) + "," + One(u1.Id, "false", "true") + "]"));
        await Invalid("expectedIsAdminが文字列", "changes", Body(Op(), "[" + One(u1.Id, "\"false\"") + "]"));
        await Invalid("isAdminがnull", "changes", Body(Op(), "[" + One(u1.Id, "false", "null") + "]"));
        await Invalid("expectedとisAdminが同じ（変更でない）", "changes", Body(Op(), "[" + One(u1.Id, "false", "false") + "]"));
        await Invalid("孤立サロゲートのuserId", "body", Body(Op(), "[" + One("\\ud800") + "]"));
        Check(Changed(before, await All(h)) == "", "400では何も書かない");

        // ---- 付与・解除の成功（1件）。書くのは IsAdmin と ConcurrencyStamp だけ・SecurityStampは不変 -------------------------------
        var u1Before = await UserFp(h, u1.Id);
        var otherUsers = await Fp(h, "AspNetUsers", $"Id<>'{u1.Id}'");
        var t0 = await All(h);
        var grant = await ca.Post(Roles, Req(Grant(u1)));
        Check(grant.Code == 200 && grant.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["users"]) && grant.Json().GetProperty("users").GetArrayLength() == 1, "付与は200で {users:[…]}");
        var gu = grant.Json().GetProperty("users")[0];
        Check(gu.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["id", "isAdmin"]) && gu.GetProperty("id").GetString() == u1.Id && gu.GetProperty("isAdmin").GetBoolean(), "応答の利用者は {id,isAdmin} だけ");
        Check(Changed(t0, await All(h)) == "AspNetUsers,Audits", "付与で変わる表は AspNetUsers と Audits だけ：" + Changed(t0, await All(h)));
        Check(await IsAdmin(h, u1) && otherUsers == await Fp(h, "AspNetUsers", $"Id<>'{u1.Id}'"), "対象の1行だけが変わる");
        var u1After = await UserFp(h, u1.Id);
        Check(StripColumns(u1Before, "IsAdmin", "ConcurrencyStamp") == StripColumns(u1After, "IsAdmin", "ConcurrencyStamp") && u1Before != u1After, "変わる列は IsAdmin と ConcurrencyStamp だけ（SecurityStamp・Bootstrap・Enabled・メール・表示名は不変）");
        Check(StripColumns(u1Before, "IsAdmin") != StripColumns(u1After, "IsAdmin"), "ConcurrencyStamp は変わる");
        await h.Db(async d =>
        {
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("adr:")).ToListAsync();
            Check(audits.Count == 1 && audits[0].Action == "AdminRoleGranted" && audits[0].EntityId == u1.Id && audits[0].ActorId == a.Id && audits[0].At == h.Clock.Now.ToUnixTimeSeconds(), "監査 AdminRoleGranted（EntityId＝対象の利用者ID）");
            Check(audits[0].Id.Length == 4 + 32 + 1 + 32 && !audits[0].Id.Contains(u1.Id), "監査IDは冪等キー（69字・対象IDを含まない）");
            Check(AuditState.Parse(audits[0].BeforeState)?.Single() is ("全体管理者の権限", "なし") && AuditState.Parse(audits[0].AfterState)?.Single() is ("全体管理者の権限", "あり"), "付与の状態データは権限の有無だけ（名前・メールなし）");
        });
        // 付与された本人は、次の要求からそのまま管理APIを使える（再ログイン不要）。降格後は同じセッションが即403。
        var (cu1, _) = await h.Login(u1);
        Check((await cu1.Get(Editor)).Code == 200, "付与後は（再ログインなしで）管理APIの読取が通る");
        var revokeU1 = await cu1.Post(Roles, Req(Item(a.Id, true, false), Item(u1.Id, true, false)));
        Check(revokeU1.Code == 200, "付与された本人は管理者として権限変更できる（自己降格も許可）");
        Check(!await IsAdmin(h, u1) && !await IsAdmin(h, a), "降格が反映された");
        Check((await cu1.Get(Editor)).Code == 403 && (await cu1.Post(Roles, Req(Grant(u2)))).Code == 403, "降格後はその人の管理API（読取・権限変更）が即403");
        Check((await ca.Get(Editor)).Code == 403, "降格された操作者のセッションも即403");
        await Set(h, a, u => u.IsAdmin = true); // 後続のため復元（検査用の直接操作）
        await h.Db(async d =>
        {
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("adr:") && x.Action == "AdminRoleRevoked").ToListAsync();
            Check(audits.Count == 2 && audits.Select(x => x.EntityId).Order().SequenceEqual(new[] { a.Id, u1.Id }.Order()) && audits.All(x => x.ActorId == u1.Id), "監査 AdminRoleRevoked（2件・EntityId＝対象の利用者ID）");
            Check(audits.Select(x => x.Id).Distinct().Count() == 2 && audits.Count(x => x.Id.Contains('#')) == 1, "複数行の監査IDは接尾辞 #n");
        });

        // ---- roleChanged（409）：対象なし・期待値違い。一括で巻き戻す --------------------------------------------------------
        var snapshot = await All(h);
        var stale = await ca.Post(Roles, Req(Item(u2.Id, true, false)));
        Check(stale.Code == 409 && Code(stale) == "roleChanged", "期待値が現在と違うと409 roleChanged");
        var unknown = await ca.Post(Roles, Req(Item(Sentinel, false, true)));
        Check(unknown.Code == 409 && Code(unknown) == "roleChanged" && !unknown.Body.Contains(Sentinel) && !h.Logs.Text.Contains(Sentinel), "対象IDを応答・ログへ出さない");
        var mixed = await ca.Post(Roles, Req(Grant(u2), Item(u3.Id, true, false)));
        Check(mixed.Code == 409 && Code(mixed) == "roleChanged" && !await IsAdmin(h, u2), "一部だけ不一致でも全体を拒否（有効な変更も適用しない）");
        Check(Changed(snapshot, await All(h)) == "", "roleChanged：全テーブル不変（一括巻き戻し）");

        // ---- privileged（409）：特権アカウント（Bootstrap）の解除は更新前に拒否。付与側も変えない ---------------------------------
        var boot = await UserFp(h, bootstrap.Id);
        var priv = await ca.Post(Roles, Req(Revoke(bootstrap)));
        Check(priv.Code == 409 && Code(priv) == "privileged" && !priv.Body.Contains(bootstrap.Id), "特権アカウントの解除は409 privileged");
        var privMixed = await ca.Post(Roles, Req(Grant(u2), Revoke(bootstrap)));
        Check(privMixed.Code == 409 && Code(privMixed) == "privileged" && !await IsAdmin(h, u2), "他の有効な変更と同時でも全体を拒否");
        Check(boot == await UserFp(h, bootstrap.Id) && Changed(snapshot, await All(h)) == "", "privileged：特権の行を含む全テーブル不変");
        Check((await ca.Post(Roles, Req(Item(bootstrap.Id, false, true)))).Code == 409, "（期待値が違う場合も）特権は変更不可（roleChanged）");

        // ---- notEligible（409）：付与資格（有効・メール確認済み・復旧中でない）。解除は資格を問わない ------------------------------
        var dis = await h.SeedUser("ro-dis"); await Set(h, dis, u => u.Enabled = false);
        var unc = await h.SeedUser("ro-unc"); await Set(h, unc, u => u.EmailConfirmed = false);
        var rp = await h.SeedUser("ro-rec-pending"); var rc = await h.SeedUser("ro-rec-confirmed"); var rh = await h.SeedUser("ro-rec-host");
        var re = await h.SeedUser("ro-rec-expired"); var rx = await h.SeedUser("ro-rec-cancelled");
        await h.Db(async d =>
        {
            d.PasskeyRecoveryOperations.AddRange(RecOp(rp.Id, "Pending", now + 900, a.Id), RecOp(rc.Id, "EmailConfirmed", now + 900, a.Id, true), RecOp(rh.Id, "HostPrepared", now + 900, a.Id), RecOp(re.Id, "Pending", now - 10, a.Id), RecOp(rx.Id, "Cancelled", now + 900, a.Id));
            await d.SaveChangesAsync();
        });
        snapshot = await All(h);
        foreach (var (who, label) in new[] { (dis, "停止中"), (unc, "メール未確認"), (rp, "復旧中（Pending・期限内）"), (rc, "復旧中（EmailConfirmed）"), (rh, "復旧中（HostPrepared）") })
        {
            var r = await ca.Post(Roles, Req(Grant(u2), Grant(who)));
            Check(r.Code == 409 && Code(r) == "notEligible" && !r.Body.Contains(who.Id), $"付与資格なし（{label}）は409 notEligible");
        }
        Check(Changed(snapshot, await All(h)) == "" && !await IsAdmin(h, u2), "notEligible：他の有効な変更を含め全体不変");
        var eligible = await ca.Post(Roles, Req(Grant(re), Grant(rx)));
        Check(eligible.Code == 200 && await IsAdmin(h, re) && await IsAdmin(h, rx), "期限切れのPending・取消済みの復旧は付与資格を妨げない");
        // 解除は資格を問わない（停止中・メール未確認の全体管理者も解除できる）。
        await Set(h, dis, u => u.IsAdmin = true); await Set(h, unc, u => u.IsAdmin = true);
        var revokeIneligible = await ca.Post(Roles, Req(Revoke(dis), Revoke(unc), Revoke(re), Revoke(rx)));
        Check(revokeIneligible.Code == 200 && !await IsAdmin(h, dis) && !await IsAdmin(h, unc) && !await IsAdmin(h, re), "停止中・メール未確認の全体管理者も解除できる");

        // ---- 冪等：同じ operationId＋同じ内容は何度でも200・内容違いは409 operationId ---------------------------------------
        var op = Guid.NewGuid().ToString();
        var first = await ca.Post(Roles, ReqOp(op, Grant(u2), Grant(u3)));
        var auditsAfterFirst = await Fp(h, "Audits");
        var replay = await ca.Post(Roles, ReqOp(op, Grant(u2), Grant(u3)));
        var reordered = await ca.Post(Roles, ReqOp(op, Grant(u3), Grant(u2)));
        Check(first.Code == 200 && replay.Code == 200 && reordered.Code == 200 && first.Body == replay.Body, "同じ操作番号・同じ内容の再送は200で同じ状態");
        Check(reordered.Json().GetProperty("users").EnumerateArray().Select(x => x.GetProperty("id").GetString()).SequenceEqual([u3.Id, u2.Id]), "送信順が違う同じ内容も再送として扱い、応答は送信順");
        Check(auditsAfterFirst == await Fp(h, "Audits"), "再送では監査を増やさない");
        var different = await ca.Post(Roles, ReqOp(op, Grant(u2)));
        Check(different.Code == 409 && Code(different) == "operationId" && !different.Body.Contains(u2.Id), "同じ操作番号で内容違いは409 operationId");
        var otherActor = await cu1.Get(Editor); // u1 は降格済み
        var (cb, _) = await h.Login(b);
        var sameOpOtherActor = await cb.Post(Roles, ReqOp(op, Revoke(u2)));
        Check(sameOpOtherActor.Code == 200 && !await IsAdmin(h, u2), "操作番号は操作者ごとに独立（別の管理者が同じ番号を使っても衝突しない）");
        // 付与後に別の人が解除した後の再送：現在の状態を返す（再適用しない）。
        var replayAfter = await ca.Post(Roles, ReqOp(op, Grant(u2), Grant(u3)));
        Check(replayAfter.Code == 200 && replayAfter.Json().GetProperty("users")[0].GetProperty("isAdmin").GetBoolean() == false && !await IsAdmin(h, u2), "再送は再適用せず現在の状態を返す");
        Check(otherActor.Code == 403, "（確認）降格済みの管理APIは403のまま");

        // ---- 監査：名前・メール・理由を書かず、イベント別の監査ログへ混ざらない ----------------------------------------------
        var auditRows = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("adr:")).ToListAsync());
        var auditText = string.Join("\n", auditRows.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(auditRows.Count > 0 && auditRows.All(x => x.Action is "AdminRoleGranted" or "AdminRoleRevoked") && !auditText.Contains("合成") && !auditText.Contains("@example.invalid") && !auditText.Contains("event-admin-"), "監査に名前・メールを書かない");
        var (ca2, _) = await h.Login(a);
        var auditAfter = (await ca2.Get($"/api/ui/events/{eventId}/audit")).Body;
        Check(auditBefore == auditAfter, "イベント別の監査ログに権限変更が混ざらない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・ログ ----------------------------------------
        var (cd, _) = await h.Login(a);
        string Json() => JsonSerializer.Serialize(Req(Grant(u3)));
        snapshot = await All(h);
        Check((await cd.Send(HttpMethod.Post, Roles, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await cd.Send(HttpMethod.Post, Roles, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await cd.Send(HttpMethod.Post, Roles, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await cd.Send(HttpMethod.Post, Roles, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await cd.Send(HttpMethod.Post, Roles + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await cd.Send(HttpMethod.Post, Roles, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(AdminRoleEditEndpoints.BodyLimit == 16 * 1024 && (await cd.Send(HttpMethod.Post, Roles, new string('x', AdminRoleEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（16KiB）超は413");
        Check((await cd.Send(HttpMethod.Get, Roles, sendOrigin: false, csrfHeader: false)).Code == 405 && (await cd.Send(HttpMethod.Put, Roles, Json())).Code == 405 && (await cd.Send(HttpMethod.Delete, Roles, sendOrigin: true)).Code == 405, "POST以外は405");
        Check((await cd.Http.PostAsync(Roles, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(Changed(snapshot, await All(h)) == "", "境界での拒否では何も書かない");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("synthetic-failure"), "ログへ入力値を出さない");

        // ---- 途中失敗の巻き戻し（トリガー注入）：1件目を書いた後に失敗しても全体を巻き戻す ----------------------------------------
        var r1 = await h.SeedUser("ro-rb1"); var r2 = await h.SeedUser("ro-rb2");
        foreach (var (table, kind, trigger, when) in new[]
        {
            ("Audits", "INSERT", "r_fail_audit", ""), ("AspNetUsers", "UPDATE", "r_fail_user_all", ""), ("AspNetUsers", "UPDATE", "r_fail_user_second", $" WHEN NEW.Id='{r2.Id}'")
        })
        {
            var rb = await All(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table}{when} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await cd.Post(Roles, Req(Grant(r1), Grant(r2)));
            Check(failed.Code == 500 && Changed(rb, await All(h)) == "", $"{table}の{kind}の失敗は500で全テーブル不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await cd.Post(Roles, Req(Grant(r1), Grant(r2)))).Code == 200 && await IsAdmin(h, r1) && await IsAdmin(h, r2), "失敗は記録を残さず、同じ操作を保存し直せる");

        // ---- 条件付きUPDATEの行数確認：読込後・更新前に対象が変わった場合（トリガーで競合を再現）→ 再判定して全体を巻き戻す ------------
        var x1 = await h.SeedUser("ro-race1"); var x2 = await h.SeedUser("ro-race2");
        foreach (var (setter, expectCode, label) in new[] { ("Bootstrap=1", "privileged", "Bootstrap化"), ("IsAdmin=1", "roleChanged", "他の操作による権限変更") })
        {
            var rb = await All(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER r_race AFTER UPDATE OF IsAdmin ON AspNetUsers WHEN NEW.Id='{x1.Id}' BEGIN UPDATE AspNetUsers SET {setter} WHERE Id='{x2.Id}'; END;"));
            var raced = await cd.Post(Roles, Req(Grant(x1), Grant(x2)));
            await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER r_race;"));
            Check(raced.Code == 409 && Code(raced) == expectCode && Changed(rb, await All(h)) == "", $"更新直前に{label}されると行数0を再判定して409 {expectCode}・先に書いた1件目も巻き戻す");
        }

        // demoに存在しないこと（登録は MapSemEventCreation 経由だけ・Program.cs に現れない）は静的検査（scripts/authentication-source-checks.py）で確認する。
    }

    // 使える全体管理者（IsAdmin かつ有効かつメール確認済み）が0人になる保存の拒否。特権アカウントを無効にした合成DB。
    static async Task RunLastAdminAsync()
    {
        await using var h = await Harness.StartAsync();
        var boot = await h.SeedUser("rl-boot", admin: true); await Set(h, boot, u => { u.Bootstrap = true; u.Enabled = false; }); // 特権は無効（使えない）
        var a = await Admin(h, "rl-a"); var b = await Admin(h, "rl-b");
        var dis = await Admin(h, "rl-dis"); await Set(h, dis, u => u.Enabled = false);
        var unc = await Admin(h, "rl-unc"); await Set(h, unc, u => u.EmailConfirmed = false);
        var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var snapshot = await All(h);
        var both = await ca.Post(Roles, Req(Revoke(a), Revoke(b)));
        Check(both.Code == 409 && Code(both) == "lastAdmin" && Changed(snapshot, await All(h)) == "", "使える全体管理者が全員いなくなる保存は409 lastAdmin（全体不変）");
        var self = await ca.Post(Roles, Req(Revoke(a)));
        Check(self.Code == 200 && !await IsAdmin(h, a) && await IsAdmin(h, b), "自己降格は許可される（他に使える管理者がいる間）");
        Check((await ca.Get(Editor)).Code == 403, "自己降格後は同じセッションが即403");
        snapshot = await All(h);
        var last = await cb.Post(Roles, Req(Revoke(b)));
        Check(last.Code == 409 && Code(last) == "lastAdmin" && await IsAdmin(h, b) && Changed(snapshot, await All(h)) == "", "最後の使える管理者の自己降格は409 lastAdmin（停止中・メール未確認・特権（無効）の管理者は数えない）");
        Check(!last.Body.Contains(b.Id), "lastAdmin の応答へ対象IDを出さない");
        // 同じ保存の中で別の人を付与するなら、変更後に使える管理者が残るので許可される。
        var next = await h.SeedUser("rl-next");
        var swap = await cb.Post(Roles, Req(Revoke(b), Grant(next)));
        Check(swap.Code == 200 && !await IsAdmin(h, b) && await IsAdmin(h, next), "後任を同時に付与する自己降格は許可される");
        // 付与資格のない人しか残らない保存は拒否（停止中の管理者だけが残る）。
        var (cn, _) = await h.Login(next);
        var strand = await cn.Post(Roles, Req(Revoke(next)));
        Check(strand.Code == 409 && Code(strand) == "lastAdmin" && await IsAdmin(h, next), "停止中・メール未確認の管理者が残るだけの保存は409 lastAdmin");
    }

    // 互いを同時に降格・同じ対象への同時変更。独立した2つのDbContext（別の接続）とHTTPの両方で確認する。
    static async Task RunConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync();
        var boot = await h.SeedUser("rc-boot", admin: true); await Set(h, boot, u => { u.Bootstrap = true; u.Enabled = false; });
        var a = await Admin(h, "rc-a"); var b = await Admin(h, "rc-b");
        var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);

        // HTTP：AとBが互いを同時に降格。成功は1件で、使える管理者が必ず残る（2人とも降格されない・0人にならない）。
        for (var round = 0; round < 8; round++)
        {
            await Set(h, a, u => u.IsAdmin = true); await Set(h, b, u => u.IsAdmin = true);
            var tasks = new[] { ca.Post(Roles, Req(Revoke(b))), cb.Post(Roles, Req(Revoke(a))) };
            var results = await Task.WhenAll(tasks);
            var usable = await h.Db(d => d.Users.AsNoTracking().CountAsync(u => u.IsAdmin && u.Enabled && u.EmailConfirmed));
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code is 403 or 409) == 1 && usable == 1,
                $"互いを同時に降格（HTTP・{round + 1}回目）：成功1件・使える管理者が1人残る。実際：" + string.Join(",", results.Select(r => r.Code)) + " 残り=" + usable);
        }

        // サービス直接：独立した2つのDbContext（別スコープ・別接続）で同時実行。
        for (var round = 0; round < 8; round++)
        {
            await Set(h, a, u => u.IsAdmin = true); await Set(h, b, u => u.IsAdmin = true);
            using var s1 = h.App.Services.CreateScope(); using var s2 = h.App.Services.CreateScope();
            var svc1 = s1.ServiceProvider.GetRequiredService<AdminRoleEditService>(); var svc2 = s2.ServiceProvider.GetRequiredService<AdminRoleEditService>();
            Check(!ReferenceEquals(s1.ServiceProvider.GetRequiredService<ApplicationDbContext>(), s2.ServiceProvider.GetRequiredService<ApplicationDbContext>()), "（前提）独立した2つのDbContext");
            AdminRoleInput Input(Seed target) => new(Guid.NewGuid().ToString(), [new AdminRoleChange(target.Id, true, false)]);
            var results = await Task.WhenAll(svc1.SaveAsync(Session(h, a), Input(b), default), svc2.SaveAsync(Session(h, b), Input(a), default));
            var usable = await h.Db(d => d.Users.AsNoTracking().CountAsync(u => u.IsAdmin && u.Enabled && u.EmailConfirmed));
            Check(results.Count(r => r.Status == EventAdminStatus.Ok) == 1 && results.Count(r => r.Status is EventAdminStatus.Forbidden or EventAdminStatus.Conflict) == 1 && usable == 1,
                $"互いを同時に降格（サービス・別DbContext・{round + 1}回目）：成功1件・使える管理者が1人残る。実際：" + string.Join(",", results.Select(r => r.Status + ":" + r.Code)) + " 残り=" + usable);
        }

        // 同じ対象を別々の操作番号で同時に変更：期待値が同じなら1件だけ成功し、もう1件は roleChanged（期待値不一致）。
        var c = await Admin(h, "rc-c"); var target = await h.SeedUser("rc-target");
        await Set(h, a, u => u.IsAdmin = true); await Set(h, b, u => u.IsAdmin = true);
        for (var round = 0; round < 6; round++)
        {
            await Set(h, target, u => u.IsAdmin = false);
            using var s1 = h.App.Services.CreateScope(); using var s2 = h.App.Services.CreateScope();
            AdminRoleInput Input() => new(Guid.NewGuid().ToString(), [new AdminRoleChange(target.Id, false, true)]);
            var results = await Task.WhenAll(s1.ServiceProvider.GetRequiredService<AdminRoleEditService>().SaveAsync(Session(h, a), Input(), default),
                s2.ServiceProvider.GetRequiredService<AdminRoleEditService>().SaveAsync(Session(h, b), Input(), default));
            var audits = await h.Db(d => d.Audits.AsNoTracking().CountAsync(x => x.EntityId == target.Id && x.Action == "AdminRoleGranted"));
            Check(results.Count(r => r.Status == EventAdminStatus.Ok) == 1 && results.Count(r => r is { Status: EventAdminStatus.Conflict, Code: "roleChanged" }) == 1 && await IsAdmin(h, target),
                $"同じ対象への同時付与（{round + 1}回目）：成功1件・もう1件は roleChanged。実際：" + string.Join(",", results.Select(r => r.Status + ":" + r.Code)));
            Check(audits == round + 1, "同時付与でも監査は成功した1件分だけ");
        }
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.AdminRoleUserPermitLimit = 3))
        {
            var admin = await Admin(limited, "rm-user"); var other = await Admin(limited, "rm-other");
            var u = await limited.SeedUser("rm-target");
            var (c, _) = await limited.Login(admin); var (c2, _) = await limited.Login(other);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Roles, Req(Item(u.Id, i % 2 == 1, i % 2 == 0)))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（10回/分が既定。上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Roles, Req(Item(u.Id, true, false)))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Roles, Req(Item(u.Id, false, true)))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().AdminRoleUserPermitLimit == 10 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は10回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var admin = await Admin(limited, "rm-ip"); var u = await limited.SeedUser("rm-ip-target");
            var (c, _) = await limited.Login(admin);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Roles, Req(Item(u.Id, i % 2 == 1, i % 2 == 0)))).Code);
            Check(codes.Count(x => x == 429) >= 1 && codes[0] == 200, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
    }
}
