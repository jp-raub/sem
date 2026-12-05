#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// Push購読の登録API（WP24 PR①）の検査。実HTTP経路・合成DB・偽の時計。購読（endpoint・鍵）は全て合成値で、実Pushの送信・外部通信はしない。
/// テーブル全体の指紋で「変わった表」を特定し、応答・監査・ログへ endpoint・鍵・SessionHash が出ないことを最後に確認する。
/// </summary>
static partial class PushChecks
{
    const string Config = "/api/ui/push/config", Status = "/api/ui/push/current/status", Register = "/api/ui/push/current";
    const string Fcm = "fcm.googleapis.com";

    sealed record Sub(string Endpoint, string P, string A)
    {
        public Dictionary<string, object?> Body() => new() { ["endpoint"] = Endpoint, ["p256dh"] = P, ["auth"] = A };
        public Sub WithKeys(Sub other) => this with { P = other.P, A = other.A };
    }

    // 応答の全文（本文・ヘッダー）。最後に秘密値が含まれないことを確認する。
    static readonly ConcurrentQueue<string> Seen = new();
    static readonly List<string> Secrets = [];

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string State(Resp r) => r.Json().TryGetProperty("state", out var c) ? c.GetString()! : "";

    static string NewKey()
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdh.ExportParameters(false).Q;
        byte[] key = [0x04, .. q.X!, .. q.Y!];
        return Base64Url.EncodeToString(key);
    }

    static Sub NewSub(string host = Fcm)
    {
        var sub = new Sub($"https://{host}/fcm/send/sem-synthetic-" + Guid.NewGuid().ToString("N"), NewKey(), Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)));
        Secrets.Add(sub.Endpoint); Secrets.Add(sub.P); Secrets.Add(sub.A);
        return sub;
    }

    static async Task<Resp> Send(Client c, string path, object body) { var r = await c.Post(path, body); Seen.Enqueue(r.Body + "\n" + r.Headers); return r; }
    static async Task<Resp> Raw(Client c, string path, string body) { var r = await c.Send(HttpMethod.Post, path, body); Seen.Enqueue(r.Body + "\n" + r.Headers); return r; }
    static Task<Resp> Reg(Client c, Sub s) => Send(c, Register, s.Body());
    static Task<Resp> Stat(Client c, Sub s) => Send(c, Status, s.Body());
    static string RawBody(string endpoint, string p, string a) => "{\"endpoint\":" + JsonSerializer.Serialize(endpoint) + ",\"p256dh\":" + JsonSerializer.Serialize(p) + ",\"auth\":" + JsonSerializer.Serialize(a) + "}";

    // ---- DB の指紋 ------------------------------------------------------------------------------------------------------------
    static async Task<string> Fp(Harness h, string table, string where = "1=1") => await h.Db(async d =>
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
    static async Task<Dictionary<string, string>> All(Harness h)
    {
        var names = await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").ToListAsync());
        var result = new Dictionary<string, string>();
        foreach (var n in names) result[n] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await Fp(h, n))));
        return result;
    }
    static string Changed(Dictionary<string, string> a, Dictionary<string, string> b) => string.Join(",", a.Keys.Where(k => a[k] != b[k]).OrderBy(k => k));

    static Task<List<PushDevice>> Rows(Harness h, string? userId = null) => h.Db(d => d.PushDevices.AsNoTracking().Where(x => userId == null || x.UserId == userId).ToListAsync());
    static Task<List<Audit>> PushAudits(Harness h) => h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action.StartsWith("PushDevice")).ToListAsync());
    static string Hash(string session) => AuthenticationSession.Hash(session);
    static string ValidVapid() => NewKey();

    static async Task SeedDevice(Harness h, string userId, string endpoint, string p, string a, string? stamp, string? sessionHash, bool encrypt = true)
    {
        var protector = h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(PushDeviceService.ProtectorPurpose);
        await h.Db(async d =>
        {
            d.PushDevices.Add(new PushDevice { UserId = userId, Endpoint = endpoint, P256dh = encrypt ? protector.Protect(p) : p, Auth = encrypt ? protector.Protect(a) : a, SecurityStamp = stamp, SessionHash = sessionHash });
            await d.SaveChangesAsync();
        });
    }
    static Task<string> StampOf(Harness h, string userId) => h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp!).SingleAsync());

    public static async Task RunAsync()
    {
        var vapid = ValidVapid();
        await using var h = await Harness.StartAsync(vapidKey: vapid);
        var alice = await h.SeedUser("alice"); var bob = await h.SeedUser("bob");
        var anon = h.NewClient();
        var (ca, sessionA) = await h.Login(alice); var (cb, sessionB) = await h.Login(bob);
        Secrets.Add(Hash(sessionA)); Secrets.Add(Hash(sessionB)); Secrets.Add(sessionA); Secrets.Add(sessionB);

        // ---- 設定取得：鍵あり ------------------------------------------------------------------------------------------------
        var snapshot = await All(h);
        var config = await ca.Get(Config); Seen.Enqueue(config.Body);
        var cfgJson = config.Json();
        Check(config.Code == 200 && cfgJson.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["applicationServerKey", "available"]) && cfgJson.GetProperty("available").GetBoolean() && cfgJson.GetProperty("applicationServerKey").GetString() == vapid,
            "鍵あり：200 {available:true, applicationServerKey}。実際：" + config.Body);
        Check(config.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && Changed(snapshot, await All(h)) == "", "設定取得はno-storeで何も書かない");
        Check((await anon.Get(Config)).Code == 401, "設定取得：未認証は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{alice.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Config)).Code == 403 && (await limited.Post(Status, NewSub().Body())).Code == 403 && (await limited.Post(Register, NewSub().Body())).Code == 403, $"用途限定セッション（{scheme}）は設定・状態・登録とも403");
        }
        Check((await ca.Get(Config + "?x=1")).Code == 400, "設定取得：クエリ文字列は400");
        Check((await ca.Http.PostAsync(Config, null)).StatusCode == System.Net.HttpStatusCode.MethodNotAllowed, "設定取得：POSTは405");

        // ---- 設定取得：鍵なし・不正（検証失敗の値は応答・ログへ出さない） ----------------------------------------------------------
        var none = await Harness.StartAsync(vapidKey: null);
        try
        {
            var (cn, _) = await none.Login(await none.SeedUser("cfg-none"));
            var r = await cn.Get(Config);
            Check(r.Code == 200 && !r.Json().GetProperty("available").GetBoolean() && r.Json().GetProperty("applicationServerKey").ValueKind == JsonValueKind.Null, "鍵なし：available:false・applicationServerKey:null。実際：" + r.Body);
        }
        finally { await none.DisposeAsync(); }
        var okBytes = Base64Url.DecodeFromChars(vapid);
        byte[] offCurve = [0x04, .. Enumerable.Repeat((byte)1, 64)];
        var invalidKeys = new (string Label, string Value)[]
        {
            ("空", ""), ("短い（64バイト）", Base64Url.EncodeToString(okBytes[..64])), ("長い（66バイト）", Base64Url.EncodeToString([.. okBytes, 0])),
            ("先頭が0x04でない", Base64Url.EncodeToString([0x02, .. okBytes[1..]])), ("曲線外の点", Base64Url.EncodeToString(offCurve)),
            ("パディング付き", vapid + "="), ("標準base64の文字", vapid.Replace('-', '+').Replace('_', '/') + "+"), ("base64urlでない文字", vapid[..^1] + "!"),
            ("空白付き", " " + vapid)
        };
        foreach (var (label, value) in invalidKeys)
        {
            await using var bad = await Harness.StartAsync(vapidKey: value);
            var (cx, _) = await bad.Login(await bad.SeedUser("cfg-bad"));
            var r = await cx.Get(Config);
            Check(r.Code == 200 && !r.Json().GetProperty("available").GetBoolean() && r.Json().GetProperty("applicationServerKey").ValueKind == JsonValueKind.Null && (value.Length == 0 || !r.Body.Contains(value)) && (value.Length == 0 || !bad.Logs.Text.Contains(value)),
                $"不正な公開鍵（{label}）は available:false で、値を応答・ログへ出さない。実際：{r.Body}");
        }

        // ---- 認可：未認証・失効・停止・メール未確認・SecurityStamp変更。拒否では何も書かない。401は入力検査（400）より先 ----------------------------
        var sub0 = NewSub(); var denied = new List<Client>();
        Check((await Reg(anon, sub0)).Code == 401 && (await Stat(anon, sub0)).Code == 401, "未認証は登録・状態とも401");
        Check((await Raw(anon, Register, "{}")).Code == 401 && (await Raw(anon, Status, "{}")).Code == 401, "401は入力検査（400）より先");
        var revokedSeed = await h.SeedUser("revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed); denied.Add(revoked);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await Reg(revoked, sub0)).Code == 401 && (await Stat(revoked, sub0)).Code == 401, "失効したセッションは401");
        foreach (var (tag, mutate) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await h.SeedUser("auth-" + tag); var (client, _) = await h.Login(seed); denied.Add(client);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); mutate(u); await d.SaveChangesAsync(); });
            Check((await Reg(client, sub0)).Code == 401 && (await Stat(client, sub0)).Code == 401 && (await client.Get(Config)).Code == 401, $"{tag}：登録・状態・設定とも401");
        }
        snapshot = await All(h);
        foreach (var client in denied.Append(anon)) Check((await Reg(client, sub0)).Code == 401 && (await Stat(client, sub0)).Code == 401, "（再確認）拒否される");
        Check(Changed(snapshot, await All(h)) == "", "認可の拒否では何も書かない");

        // ---- 入力検査：拒否では何も書かない・応答へ入力値を出さない -------------------------------------------------------------------------
        snapshot = await All(h);
        var good = NewSub(); var longPath = "https://fcm.googleapis.com/" + new string('a', 2048);
        byte[] zeros65 = [0x04, .. new byte[64]];
        var endpointCases = new (string Label, string Value)[]
        {
            ("空", ""), ("2049字", "https://fcm.googleapis.com/" + new string('a', 2049 - 27)), ("長すぎる", longPath), ("http", "http://fcm.googleapis.com/fcm/send/x"), ("ポート8443", "https://fcm.googleapis.com:8443/fcm/send/x"),
            ("明示の443", "https://fcm.googleapis.com:443/fcm/send/x"), ("userinfo", "https://user@fcm.googleapis.com/fcm/send/x"), ("fragment", "https://fcm.googleapis.com/fcm/send/x#f"),
            ("query", "https://fcm.googleapis.com/fcm/send/x?q=1"), ("大文字ホスト", "https://FCM.googleapis.com/fcm/send/x"), ("許可外ホスト", "https://evil.example/fcm/send/x"),
            ("接頭辞が一致するだけのホスト", "https://fcm.googleapis.com.evil.example/fcm/send/x"), ("サブドメイン", "https://sub.fcm.googleapis.com/fcm/send/x"),
            ("Edge（許可外）", "https://wns2-par02p.notify.windows.com/w/x"), ("IPv4", "https://127.0.0.1/fcm/send/x"), ("IPv6", "https://[::1]/fcm/send/x"), ("localhost", "https://localhost/fcm/send/x"),
            ("パスなし", "https://fcm.googleapis.com/"), ("空白", "https://fcm.googleapis.com/fcm/send/x y"), ("非ASCII", "https://fcm.googleapis.com/fcm/send/日本"), ("改行", "https://fcm.googleapis.com/fcm/send/x\n"),
            ("バックスラッシュ", "https://fcm.googleapis.com\\fcm\\send\\x"), ("スキームなし", "//fcm.googleapis.com/fcm/send/x"), ("相対", "/fcm/send/x"), ("ftp", "ftp://fcm.googleapis.com/fcm/send/x"),
            ("ドットセグメント", "https://fcm.googleapis.com/fcm/../send/x")
        };
        foreach (var (label, value) in endpointCases)
        {
            var r = await Raw(ca, Register, RawBody(value, good.P, good.A)); var s = await Raw(ca, Status, RawBody(value, good.P, good.A));
            Check(r.Code == 400 && Code(r) == "endpoint" && s.Code == 400 && Code(s) == "endpoint" && (value.Length < 4 || !r.Body.Contains(value)), $"endpoint（{label}）は400 endpoint。実際：{r.Code} {Code(r)}");
        }
        var keyCases = new (string Label, string P, string A, string Expect)[]
        {
            ("p256dhが空", "", good.A, "p256dh"), ("p256dhが64バイト", Base64Url.EncodeToString(Base64Url.DecodeFromChars(good.P)[..64]), good.A, "p256dh"),
            ("p256dhが66バイト", Base64Url.EncodeToString([.. Base64Url.DecodeFromChars(good.P), 1]), good.A, "p256dh"), ("p256dhの先頭が0x04でない", Base64Url.EncodeToString([0x03, .. Base64Url.DecodeFromChars(good.P)[1..]]), good.A, "p256dh"),
            ("p256dhが曲線外", Base64Url.EncodeToString(offCurve), good.A, "p256dh"), ("p256dhが無限遠・ゼロ点", Base64Url.EncodeToString(zeros65), good.A, "p256dh"),
            ("p256dhにパディング", good.P + "=", good.A, "p256dh"), ("p256dhに標準base64の文字", good.P + "+/", good.A, "p256dh"), ("p256dhの末尾ビットが正規形でない", good.P[..^1] + (good.P[^1] == 'A' ? 'B' : 'A'), good.A, "p256dh"),
            ("authが空", good.P, "", "auth"), ("authが15バイト", good.P, Base64Url.EncodeToString(new byte[15]), "auth"), ("authが17バイト", good.P, Base64Url.EncodeToString(new byte[17]), "auth"),
            ("authが32バイト", good.P, Base64Url.EncodeToString(new byte[32]), "auth"), ("authにパディング", good.P, Base64Url.EncodeToString(new byte[16]) + "==", "auth"), ("authにbase64urlでない文字", good.P, "AAAAAAAAAAAAAAAAAAAA!!", "auth")
        };
        foreach (var (label, p, a, expect) in keyCases)
        {
            var r = await Raw(ca, Register, RawBody(good.Endpoint, p, a));
            Check(r.Code == 400 && Code(r) == expect && !r.Body.Contains(good.Endpoint), $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        }
        var e0 = JsonSerializer.Serialize(good.Endpoint); var p0 = JsonSerializer.Serialize(good.P); var a0 = JsonSerializer.Serialize(good.A);
        var shapeCases = new (string Label, string Body, string Expect)[]
        {
            ("余分な項目", $"{{\"endpoint\":{e0},\"p256dh\":{p0},\"auth\":{a0},\"x\":1}}", "body"), ("authの欠落", $"{{\"endpoint\":{e0},\"p256dh\":{p0}}}", "body"),
            ("重複した項目", $"{{\"endpoint\":{e0},\"endpoint\":{e0},\"p256dh\":{p0},\"auth\":{a0}}}", "body"), ("endpointが数値", $"{{\"endpoint\":1,\"p256dh\":{p0},\"auth\":{a0}}}", "endpoint"),
            ("endpointがnull", $"{{\"endpoint\":null,\"p256dh\":{p0},\"auth\":{a0}}}", "endpoint"), ("p256dhが配列", $"{{\"endpoint\":{e0},\"p256dh\":[],\"auth\":{a0}}}", "p256dh"),
            ("authがオブジェクト", $"{{\"endpoint\":{e0},\"p256dh\":{p0},\"auth\":{{}}}}", "auth"), ("endpointに孤立サロゲート", $"{{\"endpoint\":\"\\ud800\",\"p256dh\":{p0},\"auth\":{a0}}}", "body"),
            ("本文が配列", "[]", "body"), ("本文がJSONでない", "{", "body"), ("本文が空のオブジェクト", "{}", "body")
        };
        foreach (var (label, body, expect) in shapeCases)
        {
            var r = await Raw(ca, Register, body); var s = await Raw(ca, Status, body);
            Check(r.Code == 400 && Code(r) == expect && s.Code == 400 && Code(s) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)} / {s.Code} {Code(s)}");
        }
        Check(Changed(snapshot, await All(h)) == "", "入力の拒否では何も書かない");

        // ---- 許可ホストは3つとも登録できる ----------------------------------------------------------------------------------------------------
        foreach (var host in Enumerable.Concat(PushDeviceRules.AllowedHosts, []))
        {
            var u = await h.SeedUser("host-" + host[..3]); var (cu, _) = await h.Login(u);
            var s = NewSub(host);
            Check((await Reg(cu, s)).Code == 200 && (await Stat(cu, s)).Json().GetProperty("state").GetString() == "bound", $"許可ホスト {host} は登録・状態確認とも可");
        }
        Check(PushDeviceRules.AllowedHosts.SequenceEqual(["fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com"]), "許可ホストは3つの完全一致だけ");

        // ---- 登録（判定表(1)）：行・暗号化・監査 ---------------------------------------------------------------------------------------
        snapshot = await All(h);
        var subA = NewSub();
        var created = await Reg(ca, subA);
        Check(created.Code == 200 && created.Json().EnumerateObject().Select(x => x.Name).SequenceEqual(["state"]) && State(created) == "bound", "登録は200 {state:bound}。実際：" + created.Body);
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices", "変わる表は PushDevices と Audits だけ。実際：" + Changed(snapshot, await All(h)));
        var rowA = (await Rows(h, alice.Id)).Single(x => x.Endpoint == subA.Endpoint);
        Check(Guid.TryParse(rowA.Id, out var rowAGuid) && rowAGuid != Guid.Empty && rowA.UserId == alice.Id && rowA.SecurityStamp == await StampOf(h, alice.Id) && rowA.SessionHash == Hash(sessionA), "行：サーバー生成のId・UserId・SecurityStamp・SessionHash");
        Check(rowA.P256dh != subA.P && rowA.Auth != subA.A && !rowA.P256dh.Contains(subA.P) && !rowA.Auth.Contains(subA.A), "P256dh・Authは平文で保存されない（暗号文）");
        var protector = h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(PushDeviceService.ProtectorPurpose);
        Check(protector.Unprotect(rowA.P256dh) == subA.P && protector.Unprotect(rowA.Auth) == subA.A, "目的別Data Protection（Sem.Push.Subscription.v1）で復号すると入力と一致");
        Check(PushDeviceService.ProtectorPurpose == "Sem.Push.Subscription.v1", "用途名は Sem.Push.Subscription.v1");
        var auditA = (await PushAudits(h)).Where(a => a.EntityId == rowA.Id).ToList();
        Check(auditA.Count == 1 && auditA[0].Action == "PushDeviceRegistered" && auditA[0].ActorId == alice.Id && auditA[0].At == h.Clock.Now.ToUnixTimeSeconds(), "監査は1行（PushDeviceRegistered・ActorId・EntityId=端末Id）");

        // ---- 冪等（判定表(2)）：同じ状態の再送は変更なし・監査なし ------------------------------------------------------------------------------
        snapshot = await All(h);
        var again = await Reg(ca, subA);
        Check(again.Code == 200 && State(again) == "bound" && Changed(snapshot, await All(h)) == "", "同じ状態の再送は200・全テーブル不変（監査も増えない）");

        // ---- 状態確認：bound／unbound（他人・存在しない・鍵不一致・別セッションは区別しない）。読取専用 -------------------------------------------------
        snapshot = await All(h);
        var statuses = new (string Label, Resp R)[]
        {
            ("自分の行", await Stat(ca, subA)), ("他人（bob）から見た同じ購読", await Stat(cb, subA)), ("存在しないendpoint", await Stat(ca, NewSub())),
            ("p256dhだけ違う", await Stat(ca, subA with { P = NewKey() })), ("authだけ違う", await Stat(ca, subA with { A = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) })),
        };
        var (ca2, sessionA2) = await h.Login(alice); Secrets.Add(Hash(sessionA2));
        var other = await Stat(ca2, subA);
        Check(statuses[0].R.Code == 200 && State(statuses[0].R) == "bound", "自分の行はbound");
        Check(statuses.Skip(1).All(x => x.R.Code == 200 && State(x.R) == "unbound") && other.Code == 200 && State(other) == "unbound", "他人・存在しない・鍵不一致・同じ利用者の別セッションは全て unbound：" + string.Join(",", statuses.Select(x => x.Label + "=" + State(x.R))));
        Check(statuses.Skip(1).Select(x => x.R.Body).Concat([other.Body]).Distinct().Count() == 1, "unbound の応答は全て同一（区別がつかない）");
        Check(Changed(snapshot, await All(h)) == "", "状態確認は何も書かない（読取専用）");

        // ---- 移管の拒否（判定表(4)）：endpointだけ一致なら409 binding・旧行は不変 --------------------------------------------------------------
        snapshot = await All(h);
        var fpDevices = await Fp(h, "PushDevices");
        var bobSub = subA.WithKeys(NewSub());
        var takeover = await Reg(cb, bobSub);
        Check(takeover.Code == 409 && Code(takeover) == "binding" && !takeover.Body.Contains(subA.Endpoint), "別ユーザーが endpoint だけ一致で登録すると409 binding。実際：" + takeover.Body);
        foreach (var (label, attempt) in new (string, Sub)[] { ("p256dhだけ一致", subA with { A = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) }), ("authだけ一致", subA with { P = NewKey() }) })
        {
            var r = await Reg(cb, attempt);
            Check(r.Code == 409 && Code(r) == "binding", $"{label}でも409 binding");
        }
        var sameUserOtherKeys = await Reg(ca2, subA.WithKeys(NewSub()));
        Check(sameUserOtherKeys.Code == 409 && Code(sameUserOtherKeys) == "binding", "同じ利用者の別セッションでも、鍵が違えば409 binding");
        Check(Changed(snapshot, await All(h)) == "" && await Fp(h, "PushDevices") == fpDevices, "409では旧行を含め全テーブル不変");

        // ---- 両鍵一致の再紐付け（判定表(3)）：新Id・旧行削除・PushDeviceRebound -------------------------------------------------------------------
        snapshot = await All(h);
        var rebound = await Reg(cb, subA);
        var rowsAfter = await Rows(h);
        var rowB = rowsAfter.Single(x => x.Endpoint == subA.Endpoint);
        Check(rebound.Code == 200 && State(rebound) == "bound" && rowB.UserId == bob.Id && rowB.Id != rowA.Id && rowsAfter.All(x => x.Id != rowA.Id) && rowB.SessionHash == Hash(sessionB), "両鍵一致なら再紐付け：新Id・旧行削除・所有者はbob");
        var reboundAudit = (await PushAudits(h)).Where(a => a.EntityId == rowB.Id).ToList();
        Check(reboundAudit.Count == 1 && reboundAudit[0].Action == "PushDeviceRebound" && reboundAudit[0].ActorId == bob.Id, "監査は PushDeviceRebound（ActorId=再紐付けした利用者）");
        Check(Changed(snapshot, await All(h)) == "Audits,PushDevices" && (await Stat(ca, subA)).Json().GetProperty("state").GetString() == "unbound" && State(await Stat(cb, subA)) == "bound", "旧所有者は unbound・新所有者は bound");
        // 同じ利用者の別セッションでの両鍵一致も再紐付け（新Id）
        var rebound2 = await Reg(ca2, subA);
        var rowA2 = (await Rows(h)).Single(x => x.Endpoint == subA.Endpoint);
        Check(rebound2.Code == 200 && rowA2.UserId == alice.Id && rowA2.SessionHash == Hash(sessionA2) && rowA2.Id != rowB.Id, "同じ利用者の別セッションでの両鍵一致も再紐付け（新Id）");

        // ---- 同じセッションで endpoint を差し替えると旧行は削除、別セッションの行は残る ----------------------------------------------------------
        var carol = await h.SeedUser("carol"); var (cc, _) = await h.Login(carol); var (cc2, _) = await h.Login(carol);
        var s1 = NewSub(); var s2 = NewSub(); var s3 = NewSub();
        Check((await Reg(cc, s1)).Code == 200 && (await Reg(cc2, s3)).Code == 200, "（前提）2つのセッションで登録");
        snapshot = await All(h);
        Check((await Reg(cc, s2)).Code == 200, "同じセッションで別endpointを登録");
        var carolRows = await Rows(h, carol.Id);
        Check(carolRows.Count == 2 && carolRows.All(x => x.Endpoint != s1.Endpoint) && carolRows.Any(x => x.Endpoint == s2.Endpoint) && carolRows.Any(x => x.Endpoint == s3.Endpoint), "同じ（UserId, SessionHash）の旧行は削除され、別セッションの行は残る");
        Check((await PushAudits(h)).Count(a => a.ActorId == carol.Id) == 3 && State(await Stat(cc, s1)) == "unbound" && State(await Stat(cc, s2)) == "bound", "監査は登録ごとに1行");

        // ---- 復号できない旧形式の行は無効として置き換える（平文の行・状態確認は unbound） -------------------------------------------------------------
        var legacy = NewSub(); var dave = await h.SeedUser("dave"); var (cd, _) = await h.Login(dave);
        await SeedDevice(h, bob.Id, legacy.Endpoint, legacy.P, legacy.A, await StampOf(h, bob.Id), Hash(sessionB), encrypt: false);
        Check(State(await Stat(cb, legacy)) == "unbound", "復号できない行は状態確認で unbound");
        var replacedLegacy = await Reg(cd, legacy with { P = NewKey() });
        var legacyRows = (await Rows(h)).Where(x => x.Endpoint == legacy.Endpoint).ToList();
        Check(replacedLegacy.Code == 200 && legacyRows.Count == 1 && legacyRows[0].UserId == dave.Id && protector.Unprotect(legacyRows[0].P256dh) != legacy.P, "復号できない旧形式の行は鍵不一致でも置き換えられる（409にしない）");

        // ---- 1利用者20行の上限：超過は409 limit（旧行不変）、失効行は先に削除して登録できる -------------------------------------------------------------
        var erin = await h.SeedUser("erin"); var (ce, sessionE) = await h.Login(erin);
        var stampE = await StampOf(h, erin.Id);
        var seeded = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var endpoint = $"https://{Fcm}/fcm/send/sem-seed-{i}-" + Guid.NewGuid().ToString("N"); seeded.Add(endpoint);
            await SeedDevice(h, erin.Id, endpoint, NewKey(), Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)), stampE, Hash("seed-session-" + i));
        }
        snapshot = await All(h);
        var limited21 = await Reg(ce, NewSub());
        Check(limited21.Code == 409 && Code(limited21) == "limit" && Changed(snapshot, await All(h)) == "", "20行を超える登録は409 limit（全テーブル不変）。実際：" + limited21.Body);
        Check((await Reg(ce, NewSub())).Code == 409, "上限のままなら繰り返しても409");
        await h.Db(d => d.PushDevices.Where(x => x.Endpoint == seeded[0]).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "old")));
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash("seed-session-1"), UserId = erin.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var afterStale = await Reg(ce, NewSub());
        var erinRows = await Rows(h, erin.Id);
        Check(afterStale.Code == 200 && erinRows.Count == 19 && erinRows.All(x => x.Endpoint != seeded[0] && x.Endpoint != seeded[1]), "失効行（SecurityStamp違い・失効セッション）は先に削除され、登録できる。実際：" + afterStale.Body + " " + erinRows.Count);
        // 既存行の再送は上限でも通る（変更なし）
        var erinSub = NewSub(); Check((await Reg(ce, erinSub)).Code == 200 && (await Reg(ce, erinSub)).Code == 200, "上限に近くても同一状態の再送は200");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store --------------------------------------------------------------------
        var frank = await h.SeedUser("frank"); var (cf, _) = await h.Login(frank);
        var bodyJson = JsonSerializer.Serialize(NewSub().Body());
        snapshot = await All(h);
        foreach (var path in new[] { Register, Status })
        {
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, csrfHeader: false)).Code == 400, path + "：CSRFヘッダー無しは400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, csrfOverride: "bad-token")).Code == 400, path + "：不正なCSRFトークンは400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, origin: "https://evil.invalid")).Code == 403, path + "：別Originは403");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, sendOrigin: false)).Code == 403, path + "：Origin無しは403");
            Check((await cf.Send(HttpMethod.Post, path + "?x=1", bodyJson)).Code == 400, path + "：クエリ文字列は400");
            Check((await cf.Send(HttpMethod.Post, path, bodyJson, contentType: "text/plain")).Code == 415, path + "：Content-Typeがjsonでなければ415");
            Check(PushEndpoints.BodyLimit == 4 * 1024 && (await cf.Send(HttpMethod.Post, path, new string('x', PushEndpoints.BodyLimit + 1))).Code == 413, path + "：本文上限（4KiB）超は413");
            Check((await cf.Send(HttpMethod.Put, path, bodyJson)).Code == 405 && (await cf.Get(path)).Code == 405, path + "：許可されないmethodは405");
            Check((await cf.Http.PostAsync(path, null)).Headers.CacheControl?.NoStore == true && (await Reg(cf, NewSub())).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), path + "：応答はno-store（拒否応答も）");
        }
        Check(Changed(snapshot, await All(h)).Replace("Audits", "").Replace("PushDevices", "").Trim(',') == "", "境界での拒否では何も書かない");

        // ---- 秘密値：応答・監査・ログ・DBへ出ない ----------------------------------------------------------------------------------------------------
        var allSeen = string.Join("\n", Seen);
        var leaked = Secrets.Where(x => x.Length > 0 && allSeen.Contains(x)).ToList();
        Check(leaked.Count == 0, "応答（本文・ヘッダー）へ endpoint・鍵・SessionHash・セッションを出さない。漏れた件数：" + leaked.Count);
        var auditText = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Select(a => a.Id + "|" + a.ActorId + "|" + a.Action + "|" + a.EntityId + "|" + a.At).ToListAsync()));
        Check(Secrets.All(x => !auditText.Contains(x)) && (await PushAudits(h)).All(a => a.Action is "PushDeviceRegistered" or "PushDeviceRebound" && Guid.TryParse(a.EntityId, out _)), "監査へ endpoint・鍵・SessionHashを書かない（種別・ActorId・端末Idだけ）");
        Check(Secrets.All(x => !h.Logs.Text.Contains(x)), "ログへ endpoint・鍵・SessionHash・セッションを出さない");
        var plain = (await Rows(h)).Where(x => x.Endpoint.Contains("sem-synthetic")).ToList();
        Check(plain.Count > 0 && plain.All(x => Secrets.All(s => s == x.Endpoint || (!x.P256dh.Contains(s) && !x.Auth.Contains(s)))), "DBのP256dh・Authに平文の鍵が入っていない");
    }

    // 並行：BEGIN IMMEDIATE の直列化により、所有者は1人・500なし・行は1行。数回反復する。
    public static async Task RunConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        for (var round = 0; round < 5; round++)
        {
            // (a) 同じ利用者・同じ購読の20並列：全て200・行1・監査1（再送は変更なし）
            var u = await h.SeedUser("race-a" + round); var (c, _) = await h.Login(u); var sub = NewSub();
            var rs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Reg(c, sub)));
            Check(rs.All(r => r.Code == 200) && (await Rows(h, u.Id)).Count == 1 && (await PushAudits(h)).Count(a => a.ActorId == u.Id) == 1, "20並列の同一購読は全て200・行1・監査1。実際：" + string.Join(",", rs.Select(r => r.Code)));
            // (b) 2人が同じendpointを別の鍵で10並列：所有者は1人・成功は同じ利用者だけ・残りは409 binding・500なし
            var x = await h.SeedUser("race-bx" + round); var y = await h.SeedUser("race-by" + round); var (cx, _) = await h.Login(x); var (cy, _) = await h.Login(y);
            var shared = NewSub(); var subX = shared; var subY = shared.WithKeys(NewSub());
            var tasks = Enumerable.Range(0, 10).Select(async _ => (Who: "x", R: await Reg(cx, subX))).Concat(Enumerable.Range(0, 10).Select(async _ => (Who: "y", R: await Reg(cy, subY)))).ToArray();
            var results = await Task.WhenAll(tasks);
            var winners = results.Where(r => r.R.Code == 200).Select(r => r.Who).Distinct().ToList();
            var onRow = (await Rows(h)).Where(r => r.Endpoint == shared.Endpoint).ToList();
            Check(results.All(r => r.R.Code is 200 or 409) && results.Where(r => r.R.Code == 409).All(r => Code(r.R) == "binding") && winners.Count == 1 && onRow.Count == 1 && onRow[0].UserId == (winners[0] == "x" ? x.Id : y.Id),
                "別の鍵での10×2並列：所有者は1人・勝者は片方だけ・残りは409 binding・500なし。実際：" + string.Join(",", results.Select(r => r.Who + r.R.Code)));
            // (c) 2人が同じendpointを同じ両鍵で10並列：どちらも正当なので500なし・行1
            var p = await h.SeedUser("race-cp" + round); var q = await h.SeedUser("race-cq" + round); var (cp, _) = await h.Login(p); var (cq, _) = await h.Login(q);
            var both = NewSub();
            var results2 = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Reg(cp, both)).Concat(Enumerable.Range(0, 10).Select(_ => Reg(cq, both))));
            Check(results2.All(r => r.Code == 200) && (await Rows(h)).Count(r => r.Endpoint == both.Endpoint) == 1, "両鍵一致の2人×10並列は全て200（再紐付けの往復）・行1");
            // (d) 同じセッションで20個の別endpointを並列登録：500なし・そのセッションの行は1行
            var d = await h.SeedUser("race-d" + round); var (cdd, _) = await h.Login(d);
            var results3 = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Reg(cdd, NewSub())));
            Check(results3.All(r => r.Code == 200) && (await Rows(h, d.Id)).Count == 1, "同じセッションの20並列の別endpointは全て200・行1");
            // (e) 25セッション×別endpointの並列：上限20（成功20・409 limit 5・500なし）
            var e = await h.SeedUser("race-e" + round); var clients = new List<Client>();
            for (var i = 0; i < 25; i++) clients.Add((await h.Login(e)).Client);
            var results4 = await Task.WhenAll(clients.Select(cl => Reg(cl, NewSub())));
            Check(results4.Count(r => r.Code == 200) == 20 && results4.Count(r => r.Code == 409 && Code(r) == "limit") == 5 && (await Rows(h, e.Id)).Count == 20, "25並列で成功20・409 limit 5・行20。実際：" + string.Join(",", results4.Select(r => r.Code)));
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）：旧行・監査・他の表がすべて不変。応答・ログへ秘密値を出さない。
    public static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var alice = await h.SeedUser("rb-alice"); var bob = await h.SeedUser("rb-bob"); var (ca, _) = await h.Login(alice); var (cb, _) = await h.Login(bob);
        async Task Trigger(string table, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var sub = NewSub(); var other = NewSub();
        Check((await Reg(ca, sub)).Code == 200 && (await Reg(cb, other)).Code == 200, "（前提）登録");
        foreach (var (table, name) in new[] { ("Audits", "p_fail_audit"), ("PushDevices", "p_fail_device") })
        {
            // 新規登録・再紐付け（旧行の削除を伴う）・同じセッションの差し替えの3つで、失敗時に全て元へ戻る
            foreach (var (label, client, attempt) in new (string, Client, Sub)[] { ("新規", ca, NewSub()), ("再紐付け", cb, sub), ("差し替え", cb, NewSub()) })
            {
                var before = await All(h); var fp = await Fp(h, "PushDevices");
                await Trigger(table, name);
                var failed = await Reg(client, attempt);
                Check(failed.Code == 500 && Changed(before, await All(h)) == "" && await Fp(h, "PushDevices") == fp, $"{table}のINSERTが失敗すると（{label}）500で全テーブル不変（旧行も残る）。実際：{failed.Code}");
                Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(attempt.Endpoint) && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文・入力を出さない");
                await Drop(name);
            }
        }
        Check((await Reg(cb, sub)).Code == 200 && State(await Stat(cb, sub)) == "bound", "失敗は記録を残さず、同じ入力で再送できる");
        Check(!h.Logs.Text.Contains(sub.Endpoint) && !h.Logs.Text.Contains(sub.P) && !h.Logs.Text.Contains(sub.A) && !h.Logs.Text.Contains(other.Endpoint), "失敗時もログへ endpoint・鍵を出さない（EF Core標準の失敗記録はSQL値を含まない）");
        // 状態確認の失敗（読取の途中失敗）は500で固定語
        await h.Db(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE PushDevices RENAME TO PushDevicesX;"));
        var broken = await Stat(cb, sub);
        await h.Db(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE PushDevicesX RENAME TO PushDevices;"));
        Check(broken.Code == 500 && !broken.Body.Contains(sub.Endpoint), "状態確認の読取失敗は500・固定語");
        Check(State(await Stat(cb, sub)) == "bound", "（復旧）表を戻すと状態確認が通る");
    }

    // 流量：ユーザー別（登録・状態・設定）とIP別。
    public static async Task RunLimitsAsync()
    {
        await using (var h = await Harness.StartAsync(o => { o.PushRegisterUserPermitLimit = 3; o.PushStatusUserPermitLimit = 4; }, vapidKey: ValidVapid()))
        {
            var a = await h.SeedUser("lim-a"); var b = await h.SeedUser("lim-b"); var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await Reg(ca, NewSub())).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "登録のユーザー別流量（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await Reg(cb, NewSub())).Code == 200, "別の利用者の枠は独立");
            var statusCodes = new List<int>(); var sub = NewSub();
            for (var i = 0; i < 6; i++) statusCodes.Add((await Stat(ca, sub)).Code);
            Check(statusCodes.Take(4).All(x => x == 200) && statusCodes.Skip(4).All(x => x == 429), "状態確認のユーザー別流量（登録とは別の枠）。実際：" + string.Join(",", statusCodes));
            var configCodes = new List<int>();
            for (var i = 0; i < 5; i++) configCodes.Add((await cb.Get(Config)).Code);
            Check(configCodes.Take(4).All(x => x == 200) && configCodes.Skip(4).All(x => x == 429), "設定取得も流量制限（status と同じ上限4。状態確認・登録の枠とは別）。実際：" + string.Join(",", configCodes));
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await Reg(ca, NewSub())).Code == 200, "窓が過ぎれば再び通る");
            var e = new EventAdminOptions();
            Check(e.PushRegisterUserPermitLimit == 10 && e.PushStatusUserPermitLimit == 30 && e.Window == TimeSpan.FromMinutes(1), "既定は登録10回/分・状態30回/分（暫定値）");
        }
        await using (var h = await Harness.StartAsync(o => o.IpPermitLimit = 3, vapidKey: ValidVapid()))
        {
            var a = await h.SeedUser("lim-ip"); var (c, _) = await h.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await Reg(c, NewSub())).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
    }
}
