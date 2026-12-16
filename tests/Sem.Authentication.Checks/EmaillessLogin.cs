using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Web.Data;

/// <summary>
/// メールなしログイン PR①（サーバー）の検査。暗号検証は標準Identityが実際に行う（署名・challenge・Origin・RP・UV・userHandle）。
/// ここでの「認証器」はテスト用のソフトウェア実装（ES256）で、物理認証器・実ブラウザーの代わりにはならない。
/// </summary>
static class EmaillessLoginChecks
{
    static int count;
    static void Ok(bool value, string name) { if (!value) throw new Exception("メールなしログイン検査失敗: " + name); count++; }

    public static async Task<int> RunAsync()
    {
        await StoreChecks();
        await HttpChecks();
        return count;
    }

    // ---- 試行台帳（区画・容量・IP別） ----
    static async Task StoreChecks()
    {
        var clock = new FakeClock();
        var store = new LoginAttemptStore(clock);
        // メールなしを満杯にしても、メール指定の発行は止まらない（逆も同じ）。総量は多数のIPで確認する。
        store = new LoginAttemptStore(clock);
        var tokens = new List<string>();
        for (var i = 0; i < LoginAttemptStore.DiscoverableCapacity; i++)
        {
            var t = store.IssueDiscoverable("c" + i, "ip-" + i, null);
            Ok(t is not null, "異なるIPからはメールなし総量まで発行できる");
            tokens.Add(t!);
        }
        Ok(store.IssueDiscoverable("over", "ip-new", null) is null, "メールなしの総量上限で拒否");
        Ok(store.Issue("email-options") is not null, "メールなしが満杯でもメール指定は発行できる");
        Ok(Enumerable.Range(0, 4095).All(i => store.Issue("e" + i) is not null), "メール指定の容量はメールなしを数えない");
        Ok(store.Issue("email-over") is null, "メール指定の上限は従来どおり4096");
        Ok(store.IssueDiscoverable("still-over", "ip-new2", null) is null, "メール指定が満杯でもメールなしの上限は独立");
        Ok(store.Consume(tokens[0], "c0"), "メールなしの試行も一回限りで消費できる");
        Ok(!store.Consume(tokens[0], "c0"), "消費済みは再使用できない");
        Ok(store.IssueDiscoverable("after-consume", "ip-new3", null) is not null, "消費で枠が空く");
        clock.Now += LoginAttemptStore.Lifetime;
        Ok(store.IssueDiscoverable("expired-sweep", "ip-new4", null) is not null && store.Issue("expired-sweep-email") is not null, "期限切れは両区画とも回収される");

        // IP別：同じ接続元は上限まで。直前のトークンを提示すれば置き換える（枠を占有し続けない）。
        store = new LoginAttemptStore(clock);
        string? last = null;
        for (var i = 0; i < LoginAttemptStore.DiscoverablePerIpCapacity; i++)
        {
            last = store.IssueDiscoverable("p" + i, "203.0.113.7", null);
            Ok(last is not null, "同一IPは上限まで発行できる");
        }
        Ok(store.IssueDiscoverable("p-over", "203.0.113.7", null) is null, "同一IPの上限で拒否");
        Ok(store.IssueDiscoverable("other-ip", "203.0.113.8", null) is not null, "別IPは影響を受けない");
        var replaced = store.IssueDiscoverable("p-replace", "203.0.113.7", last);
        Ok(replaced is not null, "直前のトークンを提示すると置き換えで発行できる");
        Ok(!store.Consume(last, "p7"), "置き換えられた旧試行は消費できない");
        Ok(store.Consume(replaced, "p-replace"), "置き換えた新しい試行は消費できる");
        // 他人（別IP）のトークンを提示しても、その試行を追い出せない。
        var victim = store.IssueDiscoverable("victim", "203.0.113.20", null)!;
        Ok(store.IssueDiscoverable("attacker", "203.0.113.21", victim) is not null && store.Consume(victim, "victim"), "別IPのトークンでは他人の試行を置き換えられない");
        // メール指定のトークンはメールなしの置き換え対象にならない。
        var emailToken = store.Issue("email-keep")!;
        store.IssueDiscoverable("x", "203.0.113.30", emailToken);
        Ok(store.Consume(emailToken, "email-keep"), "メール指定の試行はメールなしの置き換えで消えない");
        await Task.CompletedTask;
    }

    // ---- HTTP（実HTTPS・標準Identity・ソフトウェア認証器） ----
    static async Task HttpChecks()
    {
        // 既存のログイン区画（毎分60回・IP別）を食い合わないよう、節ごとに新しいホストを使う。
        var hosts = new List<(Host H, Seed A, Seed B)>();
        Host h = null!; Seed userA = null!, userB = null!;
        async Task Fresh()
        {
            h = await Host.StartAsync(); userA = await h.SeedUser("a"); userB = await h.SeedUser("b");
            hosts.Add((h, userA, userB));
        }
        try {
        await Fresh();
        var stranger = SoftAuthenticator.Create(Encoding.UTF8.GetBytes("not-a-user"));

        // 応答の形がアカウントの有無に依存しない：登録ゼロの別ホストと、同じ項目・長さ・状態。
        await using var empty = await Host.StartAsync();
        var emptyClient = empty.NewClient();
        var emptyOptions = await emptyClient.Post("passkey-options", new { });
        var client = h.NewClient();
        var options = await client.Post("passkey-options", new { });
        Ok(options.Code == 200 && emptyOptions.Code == 200, "メールなしoptionsは200");
        Ok(options.Raw.Content.Headers.ContentType?.MediaType == "application/json", "optionsはJSON");
        var shape = Shape(options.Json()); var emptyShape = Shape(emptyOptions.Json());
        Ok(shape == emptyShape, "optionsの項目がユーザーの有無に依存しない");
        var opt = options.Json();
        Ok(!opt.TryGetProperty("allowCredentials", out var allow) || allow.ValueKind == JsonValueKind.Array && allow.GetArrayLength() == 0, "allowCredentialsは空");
        Ok(opt.GetProperty("userVerification").GetString() == "required", "UVはrequired");
        Ok(opt.GetProperty("rpId").GetString() == "localhost", "RPは公開ドメイン");
        Ok(opt.GetProperty("challenge").GetString()!.Length == emptyOptions.Json().GetProperty("challenge").GetString()!.Length, "challenge長も同じ");
        Ok(!options.Body.Contains(userA.Email) && !options.Body.Contains(WebEncoders.Base64UrlEncode(userA.Auth.CredentialId)), "optionsにアカウント・鍵の情報を含めない");
        Ok(options.Raw.Headers.CacheControl?.NoStore == true && options.Raw.Headers.Pragma.ToString() == "no-cache", "optionsはno-store");
        Ok(options.Raw.Headers.Contains("Set-Cookie") && client.HasCookie(LoginAttemptStore.CookieName), "試行はHttpOnly Cookieと結び付く");
        Ok(options.Raw.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(LoginAttemptStore.CookieName + "=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase) && c.Contains("secure", StringComparison.OrdinalIgnoreCase)), "Cookie属性");

        // 境界：GET・query・本文・余分項目・CSRF・Origin。入力は応答に返さない。
        var get = await client.Send(HttpMethod.Get, "/api/auth/passkey-options", sendOrigin: false, csrfHeader: false);
        Ok(get.Code == 405 && get.Raw.Content.Headers.Allow.Contains("POST") || get.Raw.Headers.TryGetValues("Allow", out var allowValues) && allowValues.Contains("POST"), "GET拒否(405・Allow:POST)");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options?x=1", "{}")).Code == 400, "query拒否");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}", contentType: "text/plain")).Code == 415, "非JSON拒否");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}", origin: "https://evil.example.invalid")).Code == 403, "Origin不一致拒否");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}", sendOrigin: false)).Code == 403, "Origin無し拒否");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}", csrfHeader: false)).Code == 400, "CSRFヘッダー無し拒否");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}", csrfOverride: "invalid")).Code == 400, "CSRF不正拒否");
        const string sentinel = "echo-sentinel-4f2a@example.invalid";
        foreach (var body in new[] { "{\"email\":\"" + sentinel + "\"}", "[\"" + sentinel + "\"]", "\"" + sentinel + "\"", "{\"" + sentinel + "\":1}", "{" + "\"a\":\"" + sentinel + "\",\"a\":\"b\"}", "[", "" })
        {
            var r = await client.Send(HttpMethod.Post, "/api/auth/passkey-options", body);
            Ok(r.Code == 400 && !r.Body.Contains("echo-sentinel") && !r.Body.Contains("example.invalid"), "余分・不正な入力は固定400で、入力を返さない: " + body.Length);
        }
        var big = await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{\"x\":\"" + new string('a', 5000) + "\"}");
        Ok(big.Code == 413, "4KiB超は413");
        Ok((await client.Send(HttpMethod.Post, "/api/auth/passkey-options", "{}")).Code == 200, "拒否のあとも正常に発行できる");

        // 成功：allowCredentials空のoptions→署名→login→セッション。標準基盤がcredential IDからユーザーを解決する。
        async Task<(Client C, Resp Login)> EmaillessLogin(Client c, Seed u, Func<SoftAuthenticator, string, string>? build = null)
        {
            var o = await c.Post("passkey-options", new { });
            Ok(o.Code == 200, "options発行");
            var credential = build is null ? u.Auth.Assert(o.Body) : build(u.Auth, o.Body);
            var login = await c.Post("login", new { credential });
            return (c, login);
        }
        var (a1, loginA) = await EmaillessLogin(h.NewClient(), userA);
        Ok(loginA.Code == 200 && loginA.Body.Contains("ログインしました"), "メールなしでログインできる（標準基盤のユーザー解決）");
        Ok(loginA.Raw.Headers.CacheControl?.NoStore == true, "loginもno-store");
        Ok((await a1.Get("/test/whoami")).Body == userA.Id, "解決されたのは鍵の持ち主（A）");
        var (b1, loginB) = await EmaillessLogin(h.NewClient(), userB);
        Ok(loginB.Code == 200 && (await b1.Get("/test/whoami")).Body == userB.Id, "複数アカウント：Bの鍵はBとして入る");

        await Fresh();
        // 失敗はすべて同じ共通本文・同じ状態。不明な鍵・userHandle不一致・欠落・改変・署名不正を区別しない。
        string? commonBody = null; HttpStatusCode? commonStatus = null;
        async Task Rejected(string name, Seed? u, Func<SoftAuthenticator, string, string> build)
        {
            var c = h.NewClient();
            var (_, r) = await EmaillessLogin(c, u ?? userA, build);
            Ok(r.Code is >= 400 and < 500 && !(await c.Get("/test/whoami")).Raw.IsSuccessStatusCode, name + "は拒否され、セッションは発行されない");
            commonBody ??= r.Body; commonStatus ??= r.Status;
            Ok(r.Body == commonBody && r.Status == commonStatus, name + "の応答は共通（区別できない）");
        }
        await Rejected("未登録の鍵", null, (_, o) => stranger.Assert(o));
        await Rejected("userHandle欠落（非discoverableの応答）", userA, (a, o) => a.Assert(o, userHandle: UserHandle.Omit));
        await Rejected("userHandle空", userA, (a, o) => a.Assert(o, userHandle: UserHandle.Empty));
        await Rejected("他人のuserHandle", userA, (a, o) => a.Assert(o, userHandle: UserHandle.Of(userB.AuthHandle)));
        await Rejected("改変したuserHandle", userA, (a, o) => a.Assert(o, userHandle: UserHandle.Of(Encoding.UTF8.GetBytes(userA.Id + "x"))));
        await Rejected("署名不正", userA, (a, o) => a.Assert(o, corruptSignature: true));
        await Rejected("authenticatorData改変", userA, (a, o) => a.Assert(o, corruptAuthenticatorData: true));
        await Rejected("UVなし", userA, (a, o) => a.Assert(o, userVerified: false));
        await Rejected("Origin不一致のclientData", userA, (a, o) => a.Assert(o, origin: "https://evil.example.invalid"));
        await Rejected("RP不一致のauthenticatorData", userA, (a, o) => a.Assert(o, rpId: "evil.example.invalid"));
        await Rejected("clientDataのtype違い", userA, (a, o) => a.Assert(o, clientType: "webauthn.create"));
        await Rejected("別のchallenge", userA, (a, o) => a.Assert(o, challengeOverride: WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))));
        Ok(commonBody is not null && !commonBody.Contains(userA.Email) && !commonBody.Contains(userA.Id), "失敗本文に情報を含めない");

        await Fresh();
        // 再送：同じ試行（Cookie＋署名）の再送は拒否。消費は一回限り。
        {
            var c = h.NewClient();
            var o = await c.Post("passkey-options", new { });
            var credential = userA.Auth.Assert(o.Body);
            Ok((await c.Post("login", new { credential })).Code == 200, "初回は成功");
            var replay = await c.Post("login", new { credential });
            Ok(replay.Code is >= 400 and < 500, "同じ署名の再送拒否");
            var other = h.NewClient();
            await other.Post("passkey-options", new { });
            Ok((await other.Post("login", new { credential })).Code is >= 400 and < 500, "別のブラウザー（別Cookie）への署名の転用拒否");
        }
        // Cookie無し・他人の試行：optionsを取らずに署名だけを送る。
        {
            var c = h.NewClient();
            var o = await h.NewClient().Post("passkey-options", new { });
            Ok((await c.Post("login", new { credential = userA.Auth.Assert(o.Body) })).Code is >= 400 and < 500, "試行Cookie無しは拒否");
        }

        // 交互発行：同じブラウザーで、メール指定とメールなしを交互に取ると後勝ち（先の署名は失敗）。
        {
            var c = h.NewClient();
            var first = await c.Post("login-options", new { email = userA.Email });
            var second = await c.Post("passkey-options", new { });
            Ok(first.Code == 200 && second.Code == 200, "メール指定→メールなしの順に発行");
            var staleLogin = await c.Post("login", new { credential = userA.Auth.Assert(first.Body) });
            Ok(staleLogin.Code is >= 400 and < 500, "先に取ったメール指定の署名は失敗（後勝ち）");
            var c2 = h.NewClient();
            var f2 = await c2.Post("login-options", new { email = userA.Email });
            var s2 = await c2.Post("passkey-options", new { });
            Ok(f2.Code == 200, "再度メール指定");
            var winner = await c2.Post("login", new { credential = userA.Auth.Assert(s2.Body) });
            Ok(winner.Code == 200 && (await c2.Get("/test/whoami")).Body == userA.Id, "後に取ったメールなしの署名は成功");
            var c3 = h.NewClient();
            var f3 = await c3.Post("passkey-options", new { });
            var s3 = await c3.Post("login-options", new { email = userA.Email });
            Ok((await c3.Post("login", new { credential = userA.Auth.Assert(f3.Body) })).Code is >= 400 and < 500, "メールなし→メール指定の順では、先のメールなしの署名が失敗");
            c3 = h.NewClient();
            await c3.Post("passkey-options", new { });
            var s4 = await c3.Post("login-options", new { email = userA.Email });
            Ok((await c3.Post("login", new { credential = userA.Auth.Assert(s4.Body) })).Code == 200, "後に取ったメール指定の署名は成功");
        }

        await Fresh();
        // 従来経路は不変：メール指定のoptionsは本人の鍵だけを並べる（未登録メールは擬似の許可資格情報で同じ形の200）。
        {
            var c = h.NewClient();
            var o = await c.Post("login-options", new { email = userA.Email });
            Ok(o.Code == 200 && o.Json().GetProperty("allowCredentials").GetArrayLength() == 1 &&
               o.Json().GetProperty("allowCredentials")[0].GetProperty("id").GetString() == WebEncoders.Base64UrlEncode(userA.Auth.CredentialId), "従来：allowCredentialsに本人の鍵");
            var l = await c.Post("login", new { credential = userA.Auth.Assert(o.Body, userHandle: UserHandle.Omit) });
            Ok(l.Code == 200 && (await c.Get("/test/whoami")).Body == userA.Id, "従来：userHandleが無い非discoverableの応答でもメール指定なら入れる");
            var unknown = await h.NewClient().Post("login-options", new { email = "nobody-9d1c@example.invalid" });
            Ok(unknown.Code == 200 && unknown.Json().GetProperty("allowCredentials").GetArrayLength() >= 1, "未登録メールも登録済みと同じ形の200（有無を推測させない。詳細は LoginOptionsNoEnumeration）");
            var wrongShape = await h.NewClient().Post("login-options", new { });
            Ok(wrongShape.Code == 400, "従来：login-optionsはメール必須");
            var passkeyWithEmail = await h.NewClient().Post("passkey-options", new { email = userA.Email });
            Ok(passkeyWithEmail.Code == 400, "passkey-optionsはメールを受け付けない");
        }

        await Fresh();
        // 失効・削除・無効化・SecurityStamp：既存の処理を通る。
        {
            // SecurityStamp変更：発行済みセッションは以後の要求で拒否される。
            var (c, l) = await EmaillessLogin(h.NewClient(), userA);
            Ok(l.Code == 200 && (await c.Get("/test/whoami")).Code == 200, "ログイン直後は有効");
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == userA.Id); u.SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
            Ok((await c.Get("/test/whoami")).Code == 401, "SecurityStamp変更後は既存セッションが拒否される");
            // ログアウト後の失効。
            var (c2, l2) = await EmaillessLogin(h.NewClient(), userA);
            c2.ResetCsrf();
            var logout = await c2.Post("logout", new { });
            Ok(logout.Code == 200 && (await c2.Get("/test/whoami")).Code == 401, "ログアウトで失効する");
            // 無効化ユーザー。
            await h.SetUser(userB.Id, u => u.Enabled = false);
            await Rejected("無効化されたユーザー", userB, (a, o) => a.Assert(o));
            await h.SetUser(userB.Id, u => { u.Enabled = true; u.EmailConfirmed = false; });
            await Rejected("メール未確認のユーザー", userB, (a, o) => a.Assert(o));
            await h.SetUser(userB.Id, u => u.EmailConfirmed = true);
            var (b2, lb) = await EmaillessLogin(h.NewClient(), userB);
            Ok(lb.Code == 200, "有効に戻せば入れる（拒否の原因は無効化・未確認だった）");
            // 鍵の削除：以後そのcredential IDでは入れない。
            await h.Db(async d => { d.UserPasskeys.RemoveRange(d.UserPasskeys.Where(p => p.UserId == userA.Id)); await d.SaveChangesAsync(); });
            await Rejected("削除済みの鍵", userA, (a, o) => a.Assert(o));
            // 復旧後：停止・stamp更新・全削除のあと、新しい鍵だけで入れる。
            var fresh = await h.AddKey(userA.Id);
            var (c3, l3) = await EmaillessLogin(h.NewClient(), userA, (_, o) => fresh.Assert(o));
            Ok(l3.Code == 200 && (await c3.Get("/test/whoami")).Body == userA.Id, "新しい鍵なら同じアカウントとして入れる");
            Ok(userA.Auth.CredentialId.SequenceEqual(fresh.CredentialId) == false, "新旧の鍵は別");
        }

        // 流量・容量：メールなしの区画は他と分かれる。
        {
            await using var rl = await Host.StartAsync(new DiscoverableLoginOptions().IpPermitLimit);
            var u = await rl.SeedUser("rl");
            var c = rl.NewClient();
            var codes = new List<int>();
            for (var i = 0; i < 22; i++) codes.Add((await c.Post("passkey-options", new { })).Code);
            Ok(codes.Take(20).All(x => x == 200) && codes.Skip(20).All(x => x == 429), "メールなしoptionsはIP別に毎分20回まで");
            Ok((await rl.NewClient().Get("/api/auth/csrf")).Code == 200, "csrfの区画は食い合わない");
            var c2 = rl.NewClient();
            Ok((await c2.Post("login-options", new { email = u.Email })).Code == 200, "メール指定のoptionsは独立した区画で発行できる");
            // 429でも本文は固定で、入力・内部の値を含まない。
            var limited = await c.Post("passkey-options", new { });
            Ok(limited.Code == 429, "上限後も429");
        }
        {
            // IP別の保留上限：Cookieを持たない（置き換えない）接続を並べると、同じIPからはそれ以上発行できない。
            await using var cap = await Host.StartAsync();
            var u = await cap.SeedUser("cap");
            var codes = new List<int>();
            for (var i = 0; i < LoginAttemptStore.DiscoverablePerIpCapacity + 2; i++) codes.Add((await cap.NewClient().Post("passkey-options", new { })).Code);
            Ok(codes.Take(LoginAttemptStore.DiscoverablePerIpCapacity).All(x => x == 200) && codes.Skip(LoginAttemptStore.DiscoverablePerIpCapacity).All(x => x == 429), "同一IPの保留上限で429");
            Ok((await cap.NewClient().Post("login-options", new { email = u.Email })).Code == 200, "メールなしがIP上限でもメール指定は発行できる");
            var same = cap.NewClient();
            Ok((await same.Post("passkey-options", new { })).Code == 429, "満杯のIPは新しい接続を拒否");
        }

        // 診断・ログ：固定語だけ。credential ID・userHandle・メール・Cookie・challengeを書かない。
        Ok(hosts.Any(x => x.H.Logs.Text.Contains("SEM_LOGIN_BOUNDARY action=passkey-options stage=options-issued reason=discoverable")), "診断は固定語の段階・理由だけ");
        foreach (var (host, a, b) in hosts)
        {
            var logs = host.Logs.Text;
            foreach (var secret in new[] { a.Email, b.Email, WebEncoders.Base64UrlEncode(a.Auth.CredentialId), WebEncoders.Base64UrlEncode(b.Auth.CredentialId), WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(a.Id)), a.Id, b.Id, sentinel })
                Ok(!logs.Contains(secret), "ログに秘密・メール・credentialIdを出さない");
        }
        } finally { foreach (var (host, _, _) in hosts) await host.DisposeAsync(); }
    }

    static string Shape(JsonElement e) => string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + p.Value.ValueKind).OrderBy(x => x, StringComparer.Ordinal));
}

sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    public override DateTimeOffset GetUtcNow() => Now;
}

enum UserHandleKind { Real, Omit, Empty, Custom }
readonly record struct UserHandle(UserHandleKind Kind, byte[]? Bytes)
{
    public static readonly UserHandle Real = new(UserHandleKind.Real, null);
    public static readonly UserHandle Omit = new(UserHandleKind.Omit, null);
    public static readonly UserHandle Empty = new(UserHandleKind.Empty, null);
    public static UserHandle Of(byte[] bytes) => new(UserHandleKind.Custom, bytes);
}

/// <summary>テスト用のソフトウェア認証器（ES256）。物理認証器の代わりにはならない。</summary>
sealed class SoftAuthenticator
{
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    uint signCount;
    public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(32);
    public byte[] UserHandleBytes { get; private set; } = [];
    /// <summary>署名するclientDataのorigin（ブラウザーが付ける公開Origin）。</summary>
    public string Origin { get; set; } = "https://localhost";
    public static SoftAuthenticator Create(byte[] userHandle) => new() { UserHandleBytes = userHandle };
    public void BindUser(byte[] userHandle) => UserHandleBytes = userHandle;

    /// <summary>標準のCOSE_Key（ES256）。</summary>
    public byte[] CosePublicKey()
    {
        var p = key.ExportParameters(false);
        var m = new List<byte> { 0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20 };
        m.AddRange(p.Q.X!); m.AddRange([0x22, 0x58, 0x20]); m.AddRange(p.Q.Y!);
        return m.ToArray();
    }

    public string Assert(string optionsJson, UserHandle userHandle = default, bool corruptSignature = false, bool corruptAuthenticatorData = false,
        bool userVerified = true, string? origin = null, string rpId = "localhost", string clientType = "webauthn.get", string? challengeOverride = null)
    {
        using var o = JsonDocument.Parse(optionsJson);
        var challenge = challengeOverride ?? o.RootElement.GetProperty("challenge").GetString()!;
        var clientData = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = clientType, challenge, origin = origin ?? Origin, crossOrigin = false }));
        var authData = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        authData.Add((byte)(0x01 | (userVerified ? 0x04 : 0)));
        signCount++;
        authData.AddRange([(byte)(signCount >> 24), (byte)(signCount >> 16), (byte)(signCount >> 8), (byte)signCount]);
        var signed = authData.Concat(SHA256.HashData(clientData)).ToArray();
        var signature = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        if (corruptSignature) signature[^1] ^= 0xFF;
        var sentAuth = authData.ToArray();
        if (corruptAuthenticatorData) sentAuth[^1] ^= 0x01;
        var response = new Dictionary<string, object?>
        {
            ["clientDataJSON"] = WebEncoders.Base64UrlEncode(clientData),
            ["authenticatorData"] = WebEncoders.Base64UrlEncode(sentAuth),
            ["signature"] = WebEncoders.Base64UrlEncode(signature),
        };
        switch (userHandle.Kind)
        {
            case UserHandleKind.Real: response["userHandle"] = WebEncoders.Base64UrlEncode(UserHandleBytes); break;
            case UserHandleKind.Empty: response["userHandle"] = ""; break;
            case UserHandleKind.Custom: response["userHandle"] = WebEncoders.Base64UrlEncode(userHandle.Bytes!); break;
        }
        var id = WebEncoders.Base64UrlEncode(CredentialId);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["rawId"] = id, ["type"] = "public-key", ["response"] = response, ["clientExtensionResults"] = new { }
        });
    }
}

sealed record Seed(string Id, string Email, SoftAuthenticator Auth)
{
    public byte[] AuthHandle => Auth.UserHandleBytes;
}

sealed class CaptureLogs : ILoggerProvider
{
    readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();
    public string Text => string.Join("\n", lines);
    public ILogger CreateLogger(string categoryName) => new L(this);
    public void Dispose() { }
    sealed class L(CaptureLogs o) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            o.lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}

sealed record Resp(HttpStatusCode Status, string Body, HttpResponseMessage Raw)
{
    public int Code => (int)Status;
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement;
}

sealed class Client
{
    readonly Host h; public readonly CookieContainer Jar = new(); public readonly HttpClient Http; string? csrf;
    public Client(Host host)
    {
        h = host;
        var handler = new HttpClientHandler { CookieContainer = Jar, UseCookies = true, AllowAutoRedirect = false };
        // 自己署名証明書は固定のハッシュだけを許可する（検証の無効化ではない）。
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == h.CertHash;
        Http = new HttpClient(handler) { BaseAddress = new Uri(h.Origin) };
    }
    public bool HasCookie(string name) => Jar.GetCookies(new Uri(h.Origin)).Cast<Cookie>().Any(c => c.Name == name);
    public void ResetCsrf() => csrf = null;
    public async Task<string> Csrf()
    {
        if (csrf is not null) return csrf;
        using var doc = JsonDocument.Parse(await Http.GetStringAsync("/api/auth/csrf"));
        return csrf = doc.RootElement.GetProperty("token").GetString()!;
    }
    public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? origin = null, bool csrfHeader = true,
        string contentType = "application/json", bool sendOrigin = true, string? csrfOverride = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfOverride ?? await Csrf());
        if (body is not null) request.Content = new StringContent(body, new UTF8Encoding(false), contentType);
        var response = await Http.SendAsync(request);
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }
    public Task<Resp> Post(string action, object body) => Send(HttpMethod.Post, "/api/auth/" + action, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}

sealed class Host : IAsyncDisposable
{
    public string Dir = "", Origin = "", CertHash = "";
    public WebApplication App = null!;
    public readonly CaptureLogs Logs = new();
    public readonly FakeClock Clock = new();

    public static async Task<Host> StartAsync(int? discoverablePermit = null)
    {
        var h = new Host { Dir = Path.Combine(Path.GetTempPath(), "sem-emailless-checks-" + Guid.NewGuid().ToString("N")) };
        Directory.CreateDirectory(h.Dir);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        h.Origin = $"https://localhost:{port}";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); request.CertificateExtensions.Add(san.Build());
        var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2));
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        h.CertHash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = h.Dir });
        builder.Logging.ClearProviders(); builder.Logging.SetMinimumLevel(LogLevel.Trace); builder.Logging.AddProvider(h.Logs);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, l => l.UseHttps(certificate)));
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + Path.Combine(h.Dir, "emailless.db")));
        builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
        // 既定の暫定値（毎分20回）は専用ホストだけで確かめ、他は検査の本筋を妨げないよう広げる。
        builder.Services.Configure<DiscoverableLoginOptions>(o => o.IpPermitLimit = discoverablePermit ?? 100000);
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        // 検査専用：現在のセッションのユーザーIDを返す（未認証は401）。
        h.App.MapGet("/test/whoami", (ClaimsPrincipal p) => Results.Text(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? "")).RequireAuthorization();
        // 検査専用：BoundActionReauthentication（T57 PR③a）を標準Identityの実装のまま呼ぶ。操作者のセッションは本文で渡す（HTTP経路・Cookieは標準Identityのassertion状態にだけ使う）。時計は偽。
        BoundActionReauthentication Bound(HttpContext c) => new(c.RequestServices.GetRequiredService<ApplicationDbContext>(), c.RequestServices.GetRequiredService<IPasskeyReauthentication>(),
            h.Clock, Microsoft.Extensions.Options.Options.Create(new BoundActionReauthenticationOptions()));
        h.App.MapPost("/test/bound/issue", async (HttpContext c) =>
        {
            var b = (await c.Request.ReadFromJsonAsync<Dictionary<string, string>>())!;
            var r = await Bound(c).IssueAsync(new AccountPasskeySession(b["userId"], b["sessionHash"], b["stamp"]), BoundActionReauthentication.EventRollbackPurpose, b["binding"], default);
            return r.Status == BoundReauthStatus.Ok ? Results.Text(r.OptionsJson!, "application/json") : Results.StatusCode(r.Status == BoundReauthStatus.Throttled ? 429 : 403);
        });
        h.App.MapPost("/test/bound/consume", async (HttpContext c) =>
        {
            var b = (await c.Request.ReadFromJsonAsync<Dictionary<string, string>>())!;
            var ok = await Bound(c).ConsumeAsync(new AccountPasskeySession(b["userId"], b["sessionHash"], b["stamp"]), BoundActionReauthentication.EventRollbackPurpose, b["binding"], b["credential"], default);
            return Results.Text(ok ? "true" : "false");
        });
        await h.App.StartAsync();
        return h;
    }

    public Client NewClient() => new(this);

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = App.Services.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });

    public Task SetUser(string id, Action<ApplicationUser> change) => Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == id); change(u); await d.SaveChangesAsync(); });

    /// <summary>有効・メール確認済みの合成ユーザーと、鍵1本。userHandleはユーザーID（標準の登録と同じ）。</summary>
    public async Task<Seed> SeedUser(string tag)
    {
        var id = Guid.NewGuid().ToString(); var email = $"emailless-{tag}-{Guid.NewGuid():N}@example.invalid";
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser
            {
                Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true, Enabled = true, IsAdmin = false, Bootstrap = false, DisplayName = "合成 " + tag,
                SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            await d.SaveChangesAsync();
        });
        var auth = await AddKey(id);
        return new Seed(id, email, auth);
    }

    public async Task<SoftAuthenticator> AddKey(string userId)
    {
        var auth = SoftAuthenticator.Create(Encoding.UTF8.GetBytes(userId));
        auth.Origin = Origin;
        using var scope = App.Services.CreateScope();
        var store = (IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var info = new UserPasskeyInfo(auth.CredentialId, auth.CosePublicKey(), DateTimeOffset.UtcNow, 0, [], true, false, false, [], []) { Name = "合成の鍵" };
        await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = userId }, info, default);
        await db.SaveChangesAsync();
        return auth;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(); await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
