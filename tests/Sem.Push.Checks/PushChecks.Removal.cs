#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// Push購読の解除・release（WP24 PR②）と、既存ログアウトの端末削除の検査。実HTTP経路・合成DB・偽の時計。実Pushの送信・外部通信はしない。
/// </summary>
static partial class PushChecks
{
    const string Unregister = "/api/ui/push/current/unregister", Release = "/api/ui/push/current/release", Logout = "/api/auth/logout";

    static Task<Resp> Unreg(Client c, Sub s) => Send(c, Unregister, new Dictionary<string, object?> { ["endpoint"] = s.Endpoint });
    static Task<Resp> Rel(Client c, Sub s) => Send(c, Release, s.Body());
    static Task<List<Audit>> Audits(Harness h, string action) => h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == action).ToListAsync());
    static bool Exists(IEnumerable<PushDevice> rows, Sub s) => rows.Any(x => x.Endpoint == s.Endpoint);
    static string Fresh16() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    public static async Task RunRemovalAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var alice = await h.SeedUser("rm-alice"); var bob = await h.SeedUser("rm-bob");
        var anon = h.NewClient();
        var (ca, sessionA) = await h.Login(alice); var (ca2, sessionA2) = await h.Login(alice); var (cb, sessionB) = await h.Login(bob);
        Secrets.Add(Hash(sessionA)); Secrets.Add(Hash(sessionA2)); Secrets.Add(Hash(sessionB)); Secrets.Add(sessionA); Secrets.Add(sessionA2); Secrets.Add(sessionB);
        var stampA = await StampOf(h, alice.Id);

        // ---- unregister：一致する行だけ削除。別セッション・古いstamp・他人の行・存在しない行は同一応答で、何も変えない -----------------------
        var subA = NewSub(); var subA2 = NewSub(); var subB = NewSub(); var stale = NewSub(); var ghost = NewSub();
        Check((await Reg(ca, subA)).Code == 200 && (await Reg(ca2, subA2)).Code == 200 && (await Reg(cb, subB)).Code == 200, "（前提）3行を登録");
        await SeedDevice(h, alice.Id, stale.Endpoint, stale.P, stale.A, "old-stamp", Hash(sessionA)); // セッションは同じだがSecurityStampが古い行
        var snapshot = await All(h);
        var denied = new (string Label, Resp R)[]
        {
            ("別セッション（同じ利用者）の行", await Unreg(ca, subA2)), ("他人（bob）の行", await Unreg(ca, subB)), ("古いSecurityStampの行", await Unreg(ca, stale)), ("存在しないendpoint", await Unreg(ca, ghost)),
            ("他人（bob）から見たalice の行", await Unreg(cb, subA))
        };
        Check(denied.All(x => x.R.Code == 200 && State(x.R) == "unbound" && x.R.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["state"])), "拒否される各ケースも200 {state:unbound}。実際：" + string.Join(",", denied.Select(x => x.R.Code)));
        Check(denied.Select(x => x.R.Body).Distinct().Count() == 1, "存在しない・他人・別セッション・stamp違いの応答は全て同一（区別がつかない）");
        Check(Changed(snapshot, await All(h)) == "", "削除されないケースでは全テーブル不変（監査も増えない）");
        var removed = await Unreg(ca, subA);
        var rowsNow = await Rows(h);
        Check(removed.Code == 200 && State(removed) == "unbound" && removed.Body == denied[0].R.Body && !Exists(rowsNow, subA) && Exists(rowsNow, subA2) && Exists(rowsNow, subB) && Exists(rowsNow, stale),
            "一致する行だけが削除され、応答は削除されない場合と同一。他の行は残る");
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices", "変わる表は PushDevices と Audits だけ。実際：" + Changed(snapshot, await All(h)));
        var unAudit = await Audits(h, PushDeviceService.AuditUnregistered);
        Check(unAudit.Count == 1 && unAudit[0].ActorId == alice.Id && Guid.TryParse(unAudit[0].EntityId, out _) && unAudit[0].At == h.Clock.Now.ToUnixTimeSeconds() && unAudit[0].Action == "PushDeviceUnregistered", "監査 PushDeviceUnregistered は削除時に1行（ActorId・EntityId=端末Id）");
        snapshot = await All(h);
        var again = await Unreg(ca, subA);
        Check(again.Code == 200 && again.Body == removed.Body && Changed(snapshot, await All(h)) == "", "冪等：2回目も200・同一応答・何も書かない（監査も増えない）");
        Check(State(await Stat(ca, subA)) == "unbound" && State(await Stat(ca2, subA2)) == "bound", "解除後の状態確認：解除した行は unbound・他の行は bound");
        Check((await Audits(h, PushDeviceService.AuditUnregistered)).Count == 1, "削除しなかった呼び出しは監査を書かない");

        // ---- release：両鍵一致の行だけを所有者・セッションに関係なく削除 ---------------------------------------------------------------------
        snapshot = await All(h);
        var relDenied = new (string Label, Resp R)[]
        {
            ("p256dhだけ違う", await Rel(cb, subA2 with { P = NewKey() })), ("authだけ違う", await Rel(cb, subA2 with { A = Fresh16() })), ("両方違う", await Rel(cb, subA2.WithKeys(NewSub()))),
            ("存在しないendpoint", await Rel(cb, ghost))
        };
        Check(relDenied.All(x => x.R.Code == 200 && State(x.R) == "unbound") && relDenied.Select(x => x.R.Body).Distinct().Count() == 1, "不一致・存在しないは全て同一の200 unbound。実際：" + string.Join(",", relDenied.Select(x => x.R.Code)));
        Check(Changed(snapshot, await All(h)) == "" && Exists(await Rows(h), subA2), "不一致・存在しないでは何も書かない（行も残る）");
        var legacy = NewSub();
        await SeedDevice(h, bob.Id, legacy.Endpoint, legacy.P, legacy.A, await StampOf(h, bob.Id), Hash(sessionB), encrypt: false); // 復号できない旧形式（平文）
        snapshot = await All(h);
        var legacyRelease = await Rel(cb, legacy);
        Check(legacyRelease.Code == 200 && legacyRelease.Body == relDenied[0].R.Body && Changed(snapshot, await All(h)) == "" && Exists(await Rows(h), legacy), "復号できない旧形式の行は（鍵が一致して見えても）削除せず、同一応答");
        var released = await Rel(cb, subA2); // 他人（alice の別セッション）の行を、bob が両鍵を示して切り離す
        var after = await Rows(h);
        Check(released.Code == 200 && released.Body == relDenied[0].R.Body && !Exists(after, subA2) && Exists(after, subB) && Exists(after, stale), "両鍵一致なら所有者・セッションに関係なく削除（他の行は残る）。応答は同一");
        var relAudit = await Audits(h, PushDeviceService.AuditReleased);
        Check(relAudit.Count == 1 && relAudit[0].ActorId == bob.Id && Guid.TryParse(relAudit[0].EntityId, out _) && relAudit[0].Action == "PushDeviceReleased", "監査 PushDeviceReleased は削除時だけ・1行（ActorId=呼んだ利用者・EntityId=端末Id）");
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices", "release で変わる表は PushDevices と Audits だけ");
        snapshot = await All(h);
        Check((await Rel(cb, subA2)).Body == released.Body && Changed(snapshot, await All(h)) == "", "release の再送も同一応答・何も書かない");
        var own = NewSub(); Check((await Reg(cb, own)).Code == 200, "（前提）自分の行を登録");
        Check((await Rel(cb, own)).Code == 200 && !Exists(await Rows(h), own), "自分のセッションの行も両鍵一致なら release で削除できる");
        Check((await Reg(ca, subA2)).Code == 200, "release 後は同じendpointを別の鍵で登録し直せる（旧行が残らない）");

        // ---- 認可：未認証・失効・停止・メール未確認・SecurityStamp変更・用途限定。拒否では何も書かない ------------------------------------------------
        var sub0 = NewSub(); var cases = new List<Client>();
        Check((await Unreg(anon, sub0)).Code == 401 && (await Rel(anon, sub0)).Code == 401, "未認証は unregister・release とも401");
        Check((await Raw(anon, Unregister, "{}")).Code == 401 && (await Raw(anon, Release, "{}")).Code == 401, "401は入力検査（400）より先");
        var revokedSeed = await h.SeedUser("rm-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed); cases.Add(revoked);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        foreach (var (tag, mutate) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await h.SeedUser("rm-auth-" + tag); var (client, _) = await h.Login(seed); cases.Add(client);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); mutate(u); await d.SaveChangesAsync(); });
        }
        var victim = NewSub(); Check((await Reg(ca, victim)).Code == 200, "（前提）削除対象の行");
        snapshot = await All(h);
        foreach (var client in cases) Check((await Unreg(client, victim)).Code == 401 && (await Rel(client, victim)).Code == 401, "失効・stamp変更・停止・メール未確認は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{alice.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await Unreg(limited, victim)).Code == 403 && (await Rel(limited, victim)).Code == 403, $"用途限定セッション（{scheme}）は unregister・release とも403");
        }
        Check(Changed(snapshot, await All(h)) == "" && Exists(await Rows(h), victim), "認可の拒否では何も書かない（行も残る）");

        // ---- 入力検査：拒否では何も書かない・入力値を返さない ----------------------------------------------------------------------------------------
        var good = NewSub(); var e0 = JsonSerializer.Serialize(good.Endpoint);
        foreach (var bad in new[] { "http://fcm.googleapis.com/fcm/send/x", "https://evil.example/fcm/send/x", "https://fcm.googleapis.com/", "https://127.0.0.1/fcm/send/x", "https://fcm.googleapis.com/fcm/send/x?q=1", "https://FCM.googleapis.com/fcm/send/x", "" })
        {
            var r = await Raw(ca, Unregister, "{\"endpoint\":" + JsonSerializer.Serialize(bad) + "}");
            Check(r.Code == 400 && Code(r) == "endpoint" && (bad.Length < 4 || !r.Body.Contains(bad)), $"unregister：不正なendpointは400 endpoint（{bad}）");
        }
        foreach (var (label, body, expect) in new (string, string, string)[]
        {
            ("余分な項目（鍵）", RawBody(good.Endpoint, good.P, good.A), "body"), ("余分な項目", "{\"endpoint\":" + e0 + ",\"x\":1}", "body"), ("欠落", "{}", "body"), ("重複", "{\"endpoint\":" + e0 + ",\"endpoint\":" + e0 + "}", "body"),
            ("数値", "{\"endpoint\":1}", "endpoint"), ("null", "{\"endpoint\":null}", "endpoint"), ("配列", "[]", "body"), ("JSONでない", "{", "body"), ("孤立サロゲート", "{\"endpoint\":\"\\ud800\"}", "body")
        })
        {
            var r = await Raw(ca, Unregister, body);
            Check(r.Code == 400 && Code(r) == expect, $"unregister：{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        }
        foreach (var (label, body, expect) in new (string, string, string)[]
        {
            ("endpointだけ", "{\"endpoint\":" + e0 + "}", "body"), ("p256dhが不正", RawBody(good.Endpoint, good.P[..^2], good.A), "p256dh"), ("authが不正", RawBody(good.Endpoint, good.P, good.A[..^2]), "auth"),
            ("endpointが不正", RawBody("http://fcm.googleapis.com/x", good.P, good.A), "endpoint"), ("余分な項目", "{\"endpoint\":" + e0 + ",\"p256dh\":\"" + good.P + "\",\"auth\":\"" + good.A + "\",\"x\":1}", "body")
        })
        {
            var r = await Raw(ca, Release, body);
            Check(r.Code == 400 && Code(r) == expect && !r.Body.Contains(good.Endpoint), $"release：{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        }
        // 入力の拒否で、他人の行（両鍵が一致する構成でも）が消えない
        Check(Exists(await Rows(h), victim) && Changed(snapshot, await All(h)) == "", "入力の拒否では何も書かない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store -----------------------------------------------------------------
        var frank = await h.SeedUser("rm-frank"); var (cf, _) = await h.Login(frank);
        var bodies = new Dictionary<string, string> { [Unregister] = "{\"endpoint\":" + e0 + "}", [Release] = JsonSerializer.Serialize(good.Body()) };
        snapshot = await All(h);
        foreach (var path in new[] { Unregister, Release })
        {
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
        Check(Changed(snapshot, await All(h)) == "", "境界での拒否・存在しない対象の呼び出しでは何も書かない");

        // ---- 既存ログアウト：現セッションの端末行だけを削除し、別セッション・他人の行は残す ------------------------------------------------------
        var carol = await h.SeedUser("rm-carol"); var (cc1, sessionC1) = await h.Login(carol); var (cc2, sessionC2) = await h.Login(carol);
        Secrets.Add(Hash(sessionC1)); Secrets.Add(Hash(sessionC2));
        var c1 = NewSub(); var c2 = NewSub(); var other = NewSub();
        Check((await Reg(cc1, c1)).Code == 200 && (await Reg(cc2, c2)).Code == 200 && (await Reg(cb, other)).Code == 200, "（前提）carol の2セッションと bob で登録");
        snapshot = await All(h);
        var logout = await cc1.Post(Logout, new { });
        var rowsLogout = await Rows(h);
        Check(logout.Code == 200 && !Exists(rowsLogout, c1) && Exists(rowsLogout, c2) && Exists(rowsLogout, other), "ログアウトは現セッションの端末行だけを削除し、同じ利用者の別セッションの行・他人の行は残す。実際：" + logout.Code);
        Check(Changed(snapshot, await All(h)) == "PushDevices,RevokedAuthSessions", "ログアウトで変わる表は PushDevices と RevokedAuthSessions だけ。実際：" + Changed(snapshot, await All(h)));
        cc1.ResetCsrf(); // ログアウトでCSRFトークンの束縛先が変わる。取り直した上で未認証として扱われることを確認する
        var afterLogout = await Stat(cc1, c1); var otherStatus = await Stat(cc2, c2);
        Check(afterLogout.Code == 401 && State(otherStatus) == "bound", $"ログアウト後：旧セッションは401・別セッションは引き続き bound。実際：{afterLogout.Code} / {otherStatus.Code} {otherStatus.Body}");
        var noRows = await h.SeedUser("rm-dora"); var (cd, _) = await h.Login(noRows);
        Check((await cd.Post(Logout, new { })).Code == 200 && Exists(await Rows(h), c2), "端末行が無いセッションのログアウトも成功し、他の行は残る");
        var logout2 = await cc2.Post(Logout, new { });
        Check(logout2.Code == 200 && !Exists(await Rows(h), c2) && Exists(await Rows(h), other), "別セッションのログアウトでその行も削除される（他人の行は残る）");

        // ---- 秘密値：応答・監査・ログ・例外へ出ない --------------------------------------------------------------------------------------------------------
        var allSeen = string.Join("\n", Seen);
        Check(Secrets.Where(x => x.Length > 0 && allSeen.Contains(x)).Count() == 0, "応答（本文・ヘッダー）へ endpoint・鍵・SessionHash・セッションを出さない");
        var auditText = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Select(a => a.Id + "|" + a.ActorId + "|" + a.Action + "|" + a.EntityId + "|" + a.At).ToListAsync()));
        Check(Secrets.All(x => !auditText.Contains(x)) && (await PushAudits(h)).All(a => a.Action is "PushDeviceRegistered" or "PushDeviceRebound" or "PushDeviceUnregistered" or "PushDeviceReleased" && Guid.TryParse(a.EntityId, out _)),
            "監査へ endpoint・鍵・SessionHashを書かない（ActorId と端末Idだけ）");
        Check(Secrets.All(x => !h.Logs.Text.Contains(x)), "ログへ endpoint・鍵・SessionHash・セッションを出さない");
    }

    // 並行：解除・release・登録の競合でも500を出さず、結果が整合する。数回反復する。
    public static async Task RunRemovalConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        for (var round = 0; round < 5; round++)
        {
            // (a) 同じ解除の20並列：全て200・行は消える・監査は1行だけ
            var u = await h.SeedUser("rr-a" + round); var (c, _) = await h.Login(u); var sub = NewSub();
            Check((await Reg(c, sub)).Code == 200, "（前提）登録");
            var rs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Unreg(c, sub)));
            var rowId = (await Audits(h, PushDeviceService.AuditRegistered)).Single(a => a.ActorId == u.Id).EntityId;
            Check(rs.All(r => r.Code == 200 && State(r) == "unbound") && (await Rows(h, u.Id)).Count == 0 && (await Audits(h, PushDeviceService.AuditUnregistered)).Count(a => a.ActorId == u.Id && a.EntityId == rowId) == 1,
                "20並列の解除は全て200・行は消え・監査は1行。実際：" + string.Join(",", rs.Select(r => r.Code)));
            // (b) 同じ購読の登録と解除の並列：500なし・結果は「行1（解除が先）」か「行0」のどちらかで、監査と整合する
            var v = await h.SeedUser("rr-b" + round); var (cv, _) = await h.Login(v); var subV = NewSub();
            var mixed = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Reg(cv, subV)).Concat(Enumerable.Range(0, 10).Select(_ => Unreg(cv, subV))));
            var rowsV = await Rows(h, v.Id); var auditsV = (await PushAudits(h)).Where(a => a.ActorId == v.Id).ToList();
            var registered = auditsV.Count(a => a.Action == "PushDeviceRegistered"); var unregistered = auditsV.Count(a => a.Action == "PushDeviceUnregistered");
            Check(mixed.All(r => r.Code == 200) && rowsV.Count <= 1 && registered - unregistered == rowsV.Count && registered >= 1,
                $"登録と解除の並列：500なし・行数と監査が整合（登録{registered}・解除{unregistered}・行{rowsV.Count}）。実際：" + string.Join(",", mixed.Select(r => r.Code)));
            // (c) 2人が同じ両鍵で release を並列：500なし・行は消え・監査は1行
            var p = await h.SeedUser("rr-cp" + round); var q = await h.SeedUser("rr-cq" + round); var w = await h.SeedUser("rr-cw" + round);
            var (cp, _) = await h.Login(p); var (cq, _) = await h.Login(q); var (cw, _) = await h.Login(w); var subW = NewSub();
            Check((await Reg(cw, subW)).Code == 200, "（前提）登録");
            var rel = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Rel(cp, subW)).Concat(Enumerable.Range(0, 10).Select(_ => Rel(cq, subW))));
            Check(rel.All(r => r.Code == 200 && State(r) == "unbound") && (await Rows(h)).All(r => r.Endpoint != subW.Endpoint) && (await Audits(h, PushDeviceService.AuditReleased)).Count(a => a.ActorId == p.Id || a.ActorId == q.Id) == 1,
                "release の並列は全て200・行は消え・監査は1行。実際：" + string.Join(",", rel.Select(r => r.Code)));
            // (d) release と別利用者の登録（同じ両鍵）の並列：500なし
            var x = await h.SeedUser("rr-dx" + round); var y = await h.SeedUser("rr-dy" + round); var (cx, _) = await h.Login(x); var (cy, _) = await h.Login(y); var subX = NewSub();
            Check((await Reg(cx, subX)).Code == 200, "（前提）登録");
            var race = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Rel(cy, subX)).Concat(Enumerable.Range(0, 10).Select(_ => Reg(cy, subX))));
            Check(race.All(r => r.Code == 200) && (await Rows(h)).Count(r => r.Endpoint == subX.Endpoint) <= 1, "release と登録の並列でも500なし・行は多くても1。実際：" + string.Join(",", race.Select(r => r.Code)));
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）：行・監査・他の表がすべて不変。応答へ秘密値を出さない。
    public static async Task RunRemovalRollbackAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var alice = await h.SeedUser("rbr-alice"); var bob = await h.SeedUser("rbr-bob"); var (ca, _) = await h.Login(alice); var (cb, _) = await h.Login(bob);
        async Task Trigger(string table, string when, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var sub = NewSub();
        Check((await Reg(ca, sub)).Code == 200, "（前提）登録");
        foreach (var (table, when, name) in new[] { ("Audits", "INSERT", "r_fail_audit"), ("PushDevices", "DELETE", "r_fail_device") })
        {
            foreach (var (label, run) in new (string, Func<Task<Resp>>)[] { ("unregister", () => Unreg(ca, sub)), ("release", () => Rel(cb, sub)) })
            {
                var before = await All(h); var fp = await Fp(h, "PushDevices");
                await Trigger(table, when, name);
                var failed = await run();
                Check(failed.Code == 500 && Changed(before, await All(h)) == "" && await Fp(h, "PushDevices") == fp, $"{table}の{when}が失敗すると（{label}）500で全テーブル不変（行も残る）。実際：{failed.Code}");
                Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(sub.Endpoint) && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", $"{label}の失敗応答は固定語");
                await Drop(name);
            }
        }
        Check((await Unreg(ca, sub)).Code == 200 && !Exists(await Rows(h), sub), "失敗は記録を残さず、同じ入力で再送できる");
        Check(!h.Logs.Text.Contains(sub.Endpoint) && !h.Logs.Text.Contains(sub.P) && !h.Logs.Text.Contains(sub.A), "失敗時もログへ endpoint・鍵を出さない（EF Coreのログに値が出ない）");
    }

    // 流量：unregister・release のユーザー別上限（登録・状態の枠とは別）。
    public static async Task RunRemovalLimitsAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.PushUnregisterUserPermitLimit = 3; o.PushReleaseUserPermitLimit = 4; }, vapidKey: ValidVapid());
        var a = await h.SeedUser("rl-a"); var b = await h.SeedUser("rl-b"); var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var sub = NewSub(); var un = new List<int>(); var rl = new List<int>();
        for (var i = 0; i < 5; i++) un.Add((await Unreg(ca, sub)).Code);
        Check(un.Take(3).All(x => x == 200) && un.Skip(3).All(x => x == 429), "unregister のユーザー別流量（上限3を超えると429）。実際：" + string.Join(",", un));
        for (var i = 0; i < 6; i++) rl.Add((await Rel(ca, sub)).Code);
        Check(rl.Take(4).All(x => x == 200) && rl.Skip(4).All(x => x == 429), "release のユーザー別流量（上限4。unregister とは別の枠）。実際：" + string.Join(",", rl));
        Check((await Unreg(cb, sub)).Code == 200 && (await Rel(cb, sub)).Code == 200, "別の利用者の枠は独立");
        var statuses = new List<int>(); for (var i = 0; i < 3; i++) statuses.Add((await Stat(ca, sub)).Code);
        Check(statuses.All(x => x == 200), "unregister・release の枠が尽きても状態確認の枠は別");
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Check((await Unreg(ca, sub)).Code == 200 && (await Rel(ca, sub)).Code == 200, "窓が過ぎれば再び通る");
        var e = new EventAdminOptions();
        Check(e.PushUnregisterUserPermitLimit == 30 && e.PushReleaseUserPermitLimit == 30, "既定は unregister 30回/分・release 30回/分（暫定値）");
    }
}
