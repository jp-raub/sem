#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 本人の購読端末の管理API（T40 PR-1）の検査：一覧（GET）・個別解除・ほかの端末の一括解除。実HTTP経路・合成DB・偽の時計。実Pushの送信・外部通信はしない。
/// 他人の端末が一覧にも解除にも触れない／存在しない・他人の Id でも同じ応答／endpoint・鍵・SessionHash が応答・監査・ログに出ない／現在の端末の判定／一括解除が現在の端末を残す／
/// 解除は端末行と監査の2表だけを変える（配信の表を変えないので、配信の抑止規則・回数制限に影響しない）。
/// </summary>
static partial class PushChecks
{
    const string Devices = "/api/ui/push/devices", DeviceRemove = "/api/ui/push/devices/remove", DeviceRemoveOthers = "/api/ui/push/devices/remove-others";

    static async Task<Resp> GetDevices(Client c) { var r = await c.Get(Devices); Seen.Enqueue(r.Body + "\n" + r.Headers); return r; }
    static Task<Resp> RemoveDevice(Client c, string id) => Send(c, DeviceRemove, new Dictionary<string, object?> { ["id"] = id });
    static Task<Resp> RemoveOthers(Client c) => Raw(c, DeviceRemoveOthers, "{}");
    static Task<string> IdOf(Harness h, Sub s) => h.Db(d => d.PushDevices.AsNoTracking().Where(x => x.Endpoint == s.Endpoint).Select(x => x.Id).SingleAsync());
    static string[] DeviceIds(Resp r) => [.. r.Json().GetProperty("devices").EnumerateArray().Select(x => x.GetProperty("id").GetString()!)];
    static string RemovedAuditText(IEnumerable<Audit> a) => string.Join(",", a.OrderBy(x => x.EntityId, StringComparer.Ordinal).Select(x => x.EntityId));

    public static async Task RunDevicesAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var alice = await h.SeedUser("dv-alice"); var bob = await h.SeedUser("dv-bob"); var admin = await h.SeedUser("dv-admin", admin: true);
        var anon = h.NewClient();
        var (ca, sessionA) = await h.Login(alice); var (ca2, sessionA2) = await h.Login(alice); var (cb, sessionB) = await h.Login(bob); var (cad, sessionAd) = await h.Login(admin);
        foreach (var x in new[] { sessionA, sessionA2, sessionB, sessionAd }) { Secrets.Add(x); Secrets.Add(Hash(x)); }
        var stampA = await StampOf(h, alice.Id);

        // ---- 前提：alice は2つのセッション（Chrome系・Firefox）と、署名のない行3つ（古いstamp・失効したセッション・SessionHashなし）。bob と管理者にも行 ----
        var subA = NewSub(); var subA2 = NewSub("updates.push.services.mozilla.com"); var subB = NewSub("web.push.apple.com"); var subAd = NewSub();
        var old = NewSub(); var revokedRow = NewSub(); var noSession = NewSub();
        Check((await Reg(ca, subA)).Code == 200, "（前提）alice の端末A（現在のセッション）");
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Check((await Reg(ca2, subA2)).Code == 200 && (await Reg(cb, subB)).Code == 200 && (await Reg(cad, subAd)).Code == 200, "（前提）alice の別セッション・bob・管理者の行");
        await SeedDevice(h, alice.Id, old.Endpoint, old.P, old.A, "old-stamp", "seeded-hash-old");
        await SeedDevice(h, alice.Id, revokedRow.Endpoint, revokedRow.P, revokedRow.A, stampA, "seeded-hash-revoked");
        await SeedDevice(h, alice.Id, noSession.Endpoint, noSession.P, noSession.A, stampA, null);
        Secrets.Add("seeded-hash-old"); Secrets.Add("seeded-hash-revoked");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = "seeded-hash-revoked", UserId = alice.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var idA = await IdOf(h, subA); var idA2 = await IdOf(h, subA2); var idB = await IdOf(h, subB); var idAd = await IdOf(h, subAd);
        var idOld = await IdOf(h, old); var idRevoked = await IdOf(h, revokedRow); var idNoSession = await IdOf(h, noSession);
        var aliceIds = new[] { idA, idA2, idOld, idRevoked, idNoSession };

        // ---- 一覧：本人の行だけ・項目は5つだけ・current・service・registeredAt・active・並び -----------------------------------------------------------
        var list = await GetDevices(ca);
        var devices = list.Json().GetProperty("devices").EnumerateArray().ToList();
        Check(list.Code == 200 && list.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && list.Json().GetProperty("limit").GetInt32() == PushDeviceService.DeviceLimit &&
            list.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["limit", "devices"]), "一覧は200・no-store・{limit,devices}だけ。実際：" + list.Code);
        Check(devices.All(d => d.EnumerateObject().Select(p => p.Name).SequenceEqual(["id", "current", "service", "registeredAt", "active"])), "各行の項目は id・current・service・registeredAt・active の5つだけ（endpoint・鍵・SessionHash・SecurityStamp を持たない）");
        Check(DeviceIds(list).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(aliceIds.OrderBy(x => x, StringComparer.Ordinal)) && !DeviceIds(list).Contains(idB) && !DeviceIds(list).Contains(idAd), "自分の行（5件）だけで、bob・管理者の行は含まない");
        JsonElement Row(string id) => devices.Single(d => d.GetProperty("id").GetString() == id);
        Check(Row(idA).GetProperty("current").GetBoolean() && devices.Count(d => d.GetProperty("current").GetBoolean()) == 1, "current は現在のセッションの行だけ");
        Check(Row(idA).GetProperty("service").GetString() == "fcm" && Row(idA2).GetProperty("service").GetString() == "mozilla" && Row(idOld).GetProperty("service").GetString() == "fcm", "service はホストから fcm／mozilla／apple の3値");
        var t0 = h.Clock.Now.AddSeconds(-10).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"); var t1 = h.Clock.Now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        Check(Row(idA).GetProperty("registeredAt").GetString() == t0 && Row(idA2).GetProperty("registeredAt").GetString() == t1, "registeredAt は監査（PushDeviceRegistered）の時刻（UTC・秒）。実際：" + Row(idA).GetProperty("registeredAt") + " / " + Row(idA2).GetProperty("registeredAt"));
        Check(new[] { idOld, idRevoked, idNoSession }.All(i => Row(i).GetProperty("registeredAt").ValueKind == JsonValueKind.Null), "監査の無い行の registeredAt は null（推測で埋めない）");
        Check(Row(idA).GetProperty("active").GetBoolean() && Row(idA2).GetProperty("active").GetBoolean() && new[] { idOld, idRevoked, idNoSession }.All(i => !Row(i).GetProperty("active").GetBoolean()),
            "active は SecurityStamp 一致かつセッション未失効の行だけ（古いstamp・失効・SessionHashなしは false）");
        var expectedOrder = new[] { idA, idA2 }.Concat(new[] { idOld, idRevoked, idNoSession }.OrderBy(x => x, StringComparer.Ordinal)).ToArray();
        Check(DeviceIds(list).SequenceEqual(expectedOrder), "並びは current が先頭・次に登録時刻の新しい順・null は最後（同じなら Id）");
        var list2 = await GetDevices(ca2);
        Check(DeviceIds(list2).Length == 5 && DeviceIds(list2)[0] == idA2 && list2.Json().GetProperty("devices").EnumerateArray().Count(d => d.GetProperty("current").GetBoolean()) == 1, "別セッションから見ると current はそのセッションの行（先頭）");
        // 再紐付け（別セッションでの同じ購読の登録）で監査は PushDeviceRebound。登録時刻は最新の At。
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var (ca3, sessionA3) = await h.Login(alice); Secrets.Add(sessionA3); Secrets.Add(Hash(sessionA3));
        Check((await Reg(ca3, subA2)).Code == 200, "（前提）別セッションで同じ購読を再紐付け");
        var listRebound = await GetDevices(ca3);
        var idA2b = await IdOf(h, subA2);
        Check(idA2b != idA2 && DeviceIds(listRebound)[0] == idA2b && !DeviceIds(listRebound).Contains(idA2) && listRebound.Json().GetProperty("devices").EnumerateArray().First().GetProperty("registeredAt").GetString() == h.Clock.Now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            "再紐付けの行は新しい Id・登録時刻は PushDeviceRebound の時刻");
        // bob・管理者は自分の行だけ（管理者でも他人の端末は見えない）
        var lb = await GetDevices(cb); var lad = await GetDevices(cad);
        Check(DeviceIds(lb).SequenceEqual([idB]) && DeviceIds(lad).SequenceEqual([idAd]) && lb.Json().GetProperty("devices")[0].GetProperty("service").GetString() == "apple", "bob・管理者は自分の行だけ（管理者でも他人の端末は見えない）");
        var carol = await h.SeedUser("dv-carol"); var (cc, _) = await h.Login(carol);
        var empty = await GetDevices(cc);
        Check(empty.Code == 200 && DeviceIds(empty).Length == 0, "行が無い利用者は空の配列");
        var listBefore = await All(h);
        await GetDevices(ca); await GetDevices(cb);
        Check(Changed(listBefore, await All(h)) == "", "一覧は何も書かない（読取専用・監査も増えない）");

        // ---- 一覧の認可・境界 ------------------------------------------------------------------------------------------------------------
        Check((await GetDevices(anon)).Code == 401, "未認証は401");
        var cases = new List<Client>();
        var revSeed = await h.SeedUser("dv-revoked"); var (revoked, revokedSession) = await h.Login(revSeed); cases.Add(revoked);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(revokedSession), UserId = revSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        foreach (var (tag, mutate) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await h.SeedUser("dv-auth-" + tag); var (client, _) = await h.Login(seed); cases.Add(client);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); mutate(u); await d.SaveChangesAsync(); });
        }
        foreach (var client in cases) Check((await GetDevices(client)).Code == 401, "失効・stamp変更・停止・メール未確認は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{alice.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            Check((await GetDevices(limited)).Code == 403, $"用途限定セッション（{scheme}）は403");
        }
        listBefore = await All(h);
        Check((await ca.Send(HttpMethod.Get, Devices + "?x=1", sendOrigin: false, csrfHeader: false)).Code == 400, "一覧：クエリ文字列は400");
        Check((await ca.Send(HttpMethod.Get, Devices, "{}", sendOrigin: false, csrfHeader: false)).Code == 400, "一覧：本文つきは400");
        Check((await ca.Send(HttpMethod.Post, Devices, "{}")).Code == 405 && (await ca.Send(HttpMethod.Delete, Devices)).Code == 405, "一覧：許可されないmethodは405");
        Check(Changed(listBefore, await All(h)) == "", "一覧の拒否では何も書かない");

        // ---- 個別解除：他人・存在しない・既に消えた Id は同一応答で何も変えない／本人の行は（別セッション・失効した行も）消せる ----------------------------
        var snapshot = await All(h);
        var ghostId = Guid.NewGuid().ToString();
        var denied = new (string Label, Resp R)[]
        {
            ("他人（bob）の端末Id", await RemoveDevice(ca, idB)), ("管理者の端末Id", await RemoveDevice(ca, idAd)), ("存在しない Id", await RemoveDevice(ca, ghostId)),
            ("bob から見た alice の端末Id", await RemoveDevice(cb, idA)), ("管理者から見た alice の端末Id", await RemoveDevice(cad, idA2b))
        };
        Check(denied.All(x => x.R.Code == 200 && State(x.R) == "unbound" && x.R.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["state"])), "他人・存在しない Id も200 {state:unbound}。実際：" + string.Join(",", denied.Select(x => x.R.Code)));
        Check(denied.Select(x => x.R.Body).Distinct().Count() == 1, "他人・存在しない Id の応答は全て同一（区別がつかない）");
        Check(Changed(snapshot, await All(h)) == "" && (await Rows(h)).Count == 7, "他人・存在しない Id では全テーブル不変（行も監査も増えない）。行数：" + (await Rows(h)).Count);
        var own = await RemoveDevice(ca, idA2b); // 本人の別セッションの行
        Check(own.Code == 200 && own.Body == denied[0].R.Body && (await Rows(h)).All(x => x.Id != idA2b) && (await Rows(h)).Count == 6, "本人の別セッションの行は解除でき、応答は削除されない場合と同一");
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices", "変わる表は PushDevices と Audits だけ。実際：" + Changed(snapshot, await All(h)));
        var removedAudit = await Audits(h, PushDeviceService.AuditRemoved);
        Check(removedAudit.Count == 1 && removedAudit[0].ActorId == alice.Id && removedAudit[0].EntityId == idA2b && removedAudit[0].At == h.Clock.Now.ToUnixTimeSeconds() && removedAudit[0].Detail is null && removedAudit[0].Action == "PushDeviceRemoved",
            "監査 PushDeviceRemoved は削除時に1行（ActorId＝本人・EntityId＝端末Id・Detail なし）");
        snapshot = await All(h);
        var again = await RemoveDevice(ca, idA2b);
        Check(again.Code == 200 && again.Body == own.Body && Changed(snapshot, await All(h)) == "", "冪等：既に消えた Id も同一応答で何も書かない");
        Check((await RemoveDevice(ca, idOld)).Code == 200 && (await RemoveDevice(ca, idRevoked)).Code == 200 && (await RemoveDevice(ca, idNoSession)).Code == 200, "（失効した自分の行の解除）200");
        Check((await Rows(h, alice.Id)).Select(x => x.Id).SequenceEqual([idA]), "失効した自分の行（古いstamp・失効セッション・SessionHashなし）も解除できる（現在の端末の行だけが残る）");
        Check((await Audits(h, PushDeviceService.AuditRemoved)).Count == 4 && (await Rows(h, bob.Id)).Count == 1 && (await Rows(h, admin.Id)).Count == 1, "他人の行は残り、監査は削除した4行ぶん");
        var removeSelf = await RemoveDevice(ca, idA);
        Check(removeSelf.Code == 200 && (await Rows(h, alice.Id)).Count == 0, "現在の端末の行も（Id指定なら）解除できる");

        // ---- 個別解除の入力検査 ----------------------------------------------------------------------------------------------------------
        snapshot = await All(h);
        foreach (var (label, body, expect) in new (string, string, string)[]
        {
            ("欠落", "{}", "body"), ("余分な項目", "{\"id\":\"" + ghostId + "\",\"x\":1}", "body"), ("重複", "{\"id\":\"" + ghostId + "\",\"id\":\"" + ghostId + "\"}", "body"), ("配列", "[]", "body"),
            ("JSONでない", "{", "body"), ("数値", "{\"id\":1}", "id"), ("null", "{\"id\":null}", "id"), ("空文字", "{\"id\":\"\"}", "id"), ("Guidでない", "{\"id\":\"not-a-guid\"}", "id"),
            ("大文字のGuid", "{\"id\":\"" + ghostId.ToUpperInvariant() + "\"}", "id"), ("ハイフンなし", "{\"id\":\"" + ghostId.Replace("-", "") + "\"}", "id"), ("括弧つき", "{\"id\":\"{" + ghostId + "}\"}", "id"),
            ("endpoint を渡す", "{\"endpoint\":\"https://fcm.googleapis.com/fcm/send/x\"}", "body")
        })
        {
            var r = await Raw(ca, DeviceRemove, body);
            Check(r.Code == 400 && Code(r) == expect, $"個別解除：{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        }
        Check(Changed(snapshot, await All(h)) == "", "入力の拒否では何も書かない");

        // ---- 一括解除：現在のセッション以外の本人の行だけを消す ---------------------------------------------------------------------------
        var s1 = NewSub(); var s2 = NewSub("updates.push.services.mozilla.com"); var s3 = NewSub(); var s4 = NewSub();
        var (cm1, sm1) = await h.Login(alice); var (cm2, sm2) = await h.Login(alice); Secrets.Add(Hash(sm1)); Secrets.Add(Hash(sm2));
        Check((await Reg(ca, s1)).Code == 200 && (await Reg(cm1, s2)).Code == 200 && (await Reg(cm2, s3)).Code == 200, "（前提）alice の3セッションに各1行");
        await SeedDevice(h, alice.Id, s4.Endpoint, s4.P, s4.A, "old-stamp", null);
        var id1 = await IdOf(h, s1); var id2 = await IdOf(h, s2); var id3 = await IdOf(h, s3); var id4 = await IdOf(h, s4);
        snapshot = await All(h);
        foreach (var (label, body) in new[] { ("項目あり", "{\"includeCurrent\":false}"), ("項目あり（true）", "{\"includeCurrent\":true}"), ("配列", "[]"), ("JSONでない", "{") })
        {
            var r = await Raw(ca, DeviceRemoveOthers, body);
            Check(r.Code == 400 && Code(r) == "body", $"一括解除：{label}は400 body（現在の端末も消すオプションは持たない）。実際：{r.Code}");
        }
        Check(Changed(snapshot, await All(h)) == "", "一括解除の入力拒否では何も書かない");
        var others = await RemoveOthers(ca);
        var left = await Rows(h);
        Check(others.Code == 200 && others.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["removed"]) && others.Json().GetProperty("removed").GetInt32() == 3, "一括解除は200 {removed:3}。実際：" + others.Code + " " + others.Body);
        Check(left.Any(x => x.Id == id1) && left.All(x => x.Id != id2 && x.Id != id3 && x.Id != id4), "現在の端末の行は残り、ほかの端末（SessionHashなしを含む）は消える");
        Check(left.Count(x => x.UserId == bob.Id) == 1 && left.Count(x => x.UserId == admin.Id) == 1 && left.Count == 3, "他人（bob・管理者）の行は残る");
        var others2 = (await Audits(h, PushDeviceService.AuditRemoved)).Where(a => new[] { id2, id3, id4 }.Contains(a.EntityId)).ToList();
        Check(others2.Count == 3 && others2.All(a => a.ActorId == alice.Id && a.Detail is null), "削除した行ごとに監査 PushDeviceRemoved（ActorId＝本人・Detailなし）");
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices", "一括解除で変わる表は PushDevices と Audits だけ（配信の表は変わらない）。実際：" + Changed(snapshot, await All(h)));
        var afterList = await GetDevices(ca);
        Check(DeviceIds(afterList).SequenceEqual([id1]) && afterList.Json().GetProperty("devices")[0].GetProperty("current").GetBoolean(), "解除後の一覧は現在の端末だけ");
        Check(State(await Stat(ca, s1)) == "bound" && State(await Stat(cm1, s2)) == "unbound", "解除した端末の購読は状態確認でも unbound・現在の端末は bound");
        snapshot = await All(h);
        var none = await RemoveOthers(ca);
        Check(none.Code == 200 && none.Json().GetProperty("removed").GetInt32() == 0 && Changed(snapshot, await All(h)) == "", "冪等：2回目は {removed:0}・何も書かない");
        var carolOthers = await RemoveOthers(cc);
        Check(carolOthers.Code == 200 && carolOthers.Json().GetProperty("removed").GetInt32() == 0 && (await Rows(h, bob.Id)).Count == 1, "行が無い利用者は {removed:0}・他人の行は残る");
        var adminOthers = await RemoveOthers(cad);
        Check(adminOthers.Code == 200 && adminOthers.Json().GetProperty("removed").GetInt32() == 0 && (await Rows(h, alice.Id)).Count == 1 && (await Rows(h, bob.Id)).Count == 1, "管理者の一括解除も本人の行だけ（alice・bob の行は残る）");

        // ---- 上限との関係：一括解除で枠が空き、登録できる --------------------------------------------------------------------------------
        var capUser = await h.SeedUser("dv-cap"); var (cp, _) = await h.Login(capUser); var stampCap = await StampOf(h, capUser.Id);
        for (var i = 0; i < PushDeviceService.DeviceLimit - 1; i++) { var x = NewSub(); await SeedDevice(h, capUser.Id, x.Endpoint, x.P, x.A, stampCap, "cap-hash-" + i); }
        Check((await Reg(cp, NewSub())).Code == 200 && (await Reg(cp, NewSub())).Code == 200 && (await Rows(h, capUser.Id)).Count == PushDeviceService.DeviceLimit, "（前提）同じセッションの再登録は置き換わるので20行のまま");
        await h.Db(async d => { d.PushDevices.RemoveRange(await d.PushDevices.Where(x => x.UserId == capUser.Id && x.SessionHash!.StartsWith("cap-hash-")).Take(1).ToListAsync()); await d.SaveChangesAsync(); });
        Check((await GetDevices(cp)).Json().GetProperty("devices").GetArrayLength() == PushDeviceService.DeviceLimit - 1, "20件を超えない範囲の一覧");
        var capOthers = await RemoveOthers(cp);
        Check(capOthers.Json().GetProperty("removed").GetInt32() == PushDeviceService.DeviceLimit - 2 && (await Rows(h, capUser.Id)).Count == 1, "一括解除で現在の端末だけが残る（上限の判定に使う件数も減る）");

        // ---- 変更系の認可・境界 ----------------------------------------------------------------------------------------------------------
        var victim = NewSub(); Check((await Reg(cc, victim)).Code == 200, "（前提）carol の行");
        var victimId = await IdOf(h, victim);
        var devFp = await Fp(h, "PushDevices"); var auditFp = await Fp(h, "Audits"); // 検査用に利用者を足すので、端末行と監査の指紋だけで比べる
        var bodies = new Dictionary<string, string> { [DeviceRemove] = "{\"id\":\"" + victimId + "\"}", [DeviceRemoveOthers] = "{}" };
        foreach (var path in new[] { DeviceRemove, DeviceRemoveOthers })
        {
            Check((await Raw(anon, path, bodies[path])).Code == 401, path + "：未認証は401");
            foreach (var client in cases) Check((await Raw(client, path, bodies[path])).Code == 401, path + "：失効・stamp変更・停止・メール未確認は401");
            foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
            {
                var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/{scheme}/{carol.Id}"); limited.ResetCsrf();
                Check((await Raw(limited, path, bodies[path])).Code == 403, $"{path}：用途限定セッション（{scheme}）は403");
            }
            var frank = await h.SeedUser("dv-frank-" + path.GetHashCode()); var (cf, _) = await h.Login(frank);
            var bodyJson = bodies[path];
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, csrfHeader: false)).Code == 400, path + "：CSRFヘッダー無しは400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, csrfOverride: "bad-token")).Code == 400, path + "：不正なCSRFトークンは400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, origin: "https://evil.invalid")).Code == 403, path + "：別Originは403");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, sendOrigin: false)).Code == 403, path + "：Origin無しは403");
            Check((await cf.Send(HttpMethod.Post, path + "?x=1", bodyJson)).Code == 400, path + "：クエリ文字列は400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, contentType: "text/plain")).Code == 415, path + "：Content-Typeがjsonでなければ415");
            Check((await cf.Send(HttpMethod.Post, path, new string('x', PushEndpoints.BodyLimit + 1))).Code == 413, path + "：本文上限（4KiB）超は413");
            Check((await cf.Send(HttpMethod.Put, path, bodyJson)).Code == 405 && (await cf.Get(path)).Code == 405, path + "：許可されないmethodは405");
            var ok = await cf.Send(HttpMethod.Post, path, bodyJson);
            Check(ok.Code == 200 && ok.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && (await cf.Http.PostAsync(path, null)).Headers.CacheControl?.NoStore == true, path + "：成功・失敗とも応答はno-store");
        }
        Check(await Fp(h, "PushDevices") == devFp && await Fp(h, "Audits") == auditFp && (await Rows(h, carol.Id)).Count == 1, "認可・境界での拒否では何も書かない（他人の行も残る）");

        // ---- 秘密値：応答・監査・ログへ endpoint・鍵・SessionHash を出さない ----------------------------------------------------------------
        var allSeen = string.Join("\n", Seen);
        Check(Secrets.Where(x => x.Length > 0 && allSeen.Contains(x)).Count() == 0, "応答（本文・ヘッダー）へ endpoint・鍵・SessionHash・セッションを出さない");
        var auditText = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Select(a => a.Id + "|" + a.ActorId + "|" + a.Action + "|" + a.EntityId + "|" + a.At + "|" + a.Detail).ToListAsync()));
        Check(Secrets.All(x => !auditText.Contains(x)) && (await PushAudits(h)).All(a => a.Action is "PushDeviceRegistered" or "PushDeviceRebound" or "PushDeviceUnregistered" or "PushDeviceReleased" or "PushDeviceRemoved" && Guid.TryParse(a.EntityId, out _) && a.Detail is null),
            "監査へ endpoint・鍵・SessionHashを書かない（ActorId と端末Idだけ・Detailなし）");
        Check(Secrets.All(x => !h.Logs.Text.Contains(x)), "ログへ endpoint・鍵・SessionHash・セッションを出さない");
    }

    // 並行：同じ解除・一括解除と登録の競合でも500を出さず、結果が整合する。
    public static async Task RunDevicesConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        for (var round = 0; round < 5; round++)
        {
            var u = await h.SeedUser("dc-a" + round); var (c, _) = await h.Login(u); var (c2, _) = await h.Login(u); var sub = NewSub();
            Check((await Reg(c2, sub)).Code == 200, "（前提）別セッションの行");
            var id = await IdOf(h, sub);
            var rs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => RemoveDevice(c, id)));
            Check(rs.All(r => r.Code == 200 && State(r) == "unbound") && (await Rows(h, u.Id)).Count == 0 && (await Audits(h, PushDeviceService.AuditRemoved)).Count(a => a.ActorId == u.Id && a.EntityId == id) == 1,
                "20並列の個別解除は全て200・行は消え・監査は1行。実際：" + string.Join(",", rs.Select(r => r.Code)));
            var v = await h.SeedUser("dc-b" + round); var (cv, _) = await h.Login(v); var (cv2, _) = await h.Login(v);
            Check((await Reg(cv2, NewSub())).Code == 200 && (await Reg(cv, NewSub())).Code == 200, "（前提）2セッションの行");
            var mixed = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => RemoveOthers(cv)).Concat(Enumerable.Range(0, 10).Select(_ => Reg(cv2, NewSub()))));
            var rowsV = await Rows(h, v.Id); var removedIds = (await Audits(h, PushDeviceService.AuditRemoved)).Where(x => x.ActorId == v.Id).Select(x => x.EntityId).ToHashSet();
            Check(mixed.All(r => r.Code == 200) && rowsV.Count is 1 or 2 && rowsV.All(x => !removedIds.Contains(x.Id)) && removedIds.Count >= 1,
                "一括解除と別セッションの登録の並列でも500なし・現在の行は残り・削除の監査は残っていない行を指さない。実際：" + string.Join(",", mixed.Select(r => r.Code)));
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）：行・監査・他の表がすべて不変。応答へ秘密値を出さない。
    public static async Task RunDevicesRollbackAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var alice = await h.SeedUser("dr-alice"); var (ca, _) = await h.Login(alice); var (ca2, _) = await h.Login(alice);
        async Task Trigger(string table, string when, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var sub = NewSub(); var sub2 = NewSub();
        Check((await Reg(ca, sub)).Code == 200 && (await Reg(ca2, sub2)).Code == 200, "（前提）2行");
        var id2 = await IdOf(h, sub2);
        foreach (var (table, when, name) in new[] { ("Audits", "INSERT", "d_fail_audit"), ("PushDevices", "DELETE", "d_fail_device") })
        {
            foreach (var (label, run) in new (string, Func<Task<Resp>>)[] { ("remove", () => RemoveDevice(ca, id2)), ("remove-others", () => RemoveOthers(ca)) })
            {
                var before = await All(h); var fp = await Fp(h, "PushDevices");
                await Trigger(table, when, name);
                var failed = await run();
                Check(failed.Code == 500 && Changed(before, await All(h)) == "" && await Fp(h, "PushDevices") == fp, $"{table}の{when}が失敗すると（{label}）500で全テーブル不変（行も残る）。実際：{failed.Code}");
                Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(sub.Endpoint) && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", $"{label}の失敗応答は固定語");
                await Drop(name);
            }
        }
        Check((await RemoveOthers(ca)).Json().GetProperty("removed").GetInt32() == 1 && (await Rows(h, alice.Id)).Count == 1, "失敗は記録を残さず、同じ入力で再送できる");
        Check(!h.Logs.Text.Contains(sub.Endpoint) && !h.Logs.Text.Contains(sub.P) && !h.Logs.Text.Contains(sub.A) && !h.Logs.Text.Contains(sub2.Endpoint), "失敗時もログへ endpoint・鍵を出さない");
    }

    // 流量：一覧・個別解除・一括解除のユーザー別上限（互いに別の枠。登録・状態・解除の枠とも別）。
    public static async Task RunDevicesLimitsAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.PushDeviceListUserPermitLimit = 3; o.PushDeviceRemoveUserPermitLimit = 4; o.PushDeviceRemoveOthersUserPermitLimit = 2; }, vapidKey: ValidVapid());
        var a = await h.SeedUser("dl-a"); var b = await h.SeedUser("dl-b"); var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var id = Guid.NewGuid().ToString(); var lc = new List<int>(); var rc = new List<int>(); var oc = new List<int>();
        for (var i = 0; i < 5; i++) lc.Add((await GetDevices(ca)).Code);
        Check(lc.Take(3).All(x => x == 200) && lc.Skip(3).All(x => x == 429), "一覧のユーザー別流量（上限3を超えると429）。実際：" + string.Join(",", lc));
        for (var i = 0; i < 6; i++) rc.Add((await RemoveDevice(ca, id)).Code);
        Check(rc.Take(4).All(x => x == 200) && rc.Skip(4).All(x => x == 429), "個別解除のユーザー別流量（上限4。一覧とは別の枠）。実際：" + string.Join(",", rc));
        for (var i = 0; i < 4; i++) oc.Add((await RemoveOthers(ca)).Code);
        Check(oc.Take(2).All(x => x == 200) && oc.Skip(2).All(x => x == 429), "一括解除のユーザー別流量（上限2。他の枠とは別）。実際：" + string.Join(",", oc));
        Check((await GetDevices(cb)).Code == 200 && (await RemoveDevice(cb, id)).Code == 200 && (await RemoveOthers(cb)).Code == 200, "別の利用者の枠は独立");
        var s = NewSub();
        Check((await Reg(ca, s)).Code == 200 && (await Stat(ca, s)).Code == 200, "管理系の枠が尽きても登録・状態確認の枠は別");
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Check((await GetDevices(ca)).Code == 200 && (await RemoveDevice(ca, id)).Code == 200 && (await RemoveOthers(ca)).Code == 200, "窓が過ぎれば再び通る");
        var e = new EventAdminOptions();
        Check(e.PushDeviceListUserPermitLimit == 30 && e.PushDeviceRemoveUserPermitLimit == 30 && e.PushDeviceRemoveOthersUserPermitLimit == 30, "既定は一覧・個別解除・一括解除とも30回/分（暫定値）");
    }
}
