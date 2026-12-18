using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>検査専用の規則：loopbackの偽サーバーだけを許す。本番のDI・設定からは到達できない（tests内にだけ存在する）。</summary>
sealed class LoopbackTestPolicy(int port, bool hostName = false) : IPushEndpointPolicy
{
    public bool AllowsEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.Port == port && (hostName ? u.Host == "localhost" : u.Host == "127.0.0.1");
    // hostName＝true のときは接続先アドレスの検査に本番の規則を使う（許可ホストのDNSが内部を指す場合の遮断を確認する）。
    public bool AllowsAddress(IPAddress address) => hostName ? ProductionPushEndpointPolicy.Instance.AllowsAddress(address) : IPAddress.IsLoopback(address);
}

sealed record Seen(string Method, string Path, Dictionary<string, string> Headers, long BodyLength, byte[] Body);

/// <summary>loopbackの偽HTTPサーバー（HttpListener）。受けた要求を記録し、指定の状態コード・遅延・リダイレクトで応答する。</summary>
sealed class FakePushServer : IDisposable
{
    readonly HttpListener listener = new();
    public readonly int Port;
    public readonly ConcurrentQueue<Seen> Requests = new();
    public int Status = 201;
    public TimeSpan Delay = TimeSpan.Zero;
    public string? RedirectTo;
    public FakePushServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{Port}/"); listener.Prefixes.Add($"http://localhost:{Port}/"); listener.Start();
        _ = Task.Run(Loop);
    }
    async Task Loop()
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                try
                {
                    var headers = c.Request.Headers.AllKeys.ToDictionary(k => k!, k => c.Request.Headers[k]!, StringComparer.OrdinalIgnoreCase);
                    using var ms = new MemoryStream(); await c.Request.InputStream.CopyToAsync(ms);
                    Requests.Enqueue(new Seen(c.Request.HttpMethod, c.Request.Url!.AbsolutePath, headers, ms.Length, ms.ToArray()));
                    if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
                    if (RedirectTo is not null) { c.Response.StatusCode = 302; c.Response.RedirectLocation = RedirectTo; }
                    else c.Response.StatusCode = Status;
                    await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("response-body-secret"));
                    c.Response.Close();
                }
                catch (Exception) { }
            });
        }
    }
    public string Url(string path = "/push/abc") => $"http://127.0.0.1:{Port}{path}";
    public void Dispose() { try { listener.Close(); } catch (Exception) { } }
}

/// <summary>HttpPushSender／VAPID／SSRFの検査。loopbackの偽サーバーと合成鍵だけ（実Pushサービスへは接続しない）。</summary>
static partial class HttpSenderChecks
{
    static (PushVapidSettings Settings, ECDsa Key, string KeyFile, string Dir) NewSettings(string subject = "mailto:ops@example.invalid")
    {
        var dir = Path.Combine(Path.GetTempPath(), "sem-vapid-checks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var file = Path.Combine(dir, "vapid.pem"); File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
        var p = key.ExportParameters(false);
        var pub = Base64Url.EncodeToString([0x04, .. p.Q.X!, .. p.Q.Y!]);
        return (new PushVapidSettings(file, subject, pub), key, file, dir);
    }

    static byte[] Decode(string s) => Base64Url.DecodeFromChars(s);

    public static async Task RunAsync()
    {
        var (settings, key, keyFile, dir) = NewSettings();
        try
        {
            await SettingsAsync(settings, key, keyFile, dir);
            await RequestAsync(settings, key);
            await StatusAsync(settings);
            await RedirectTimeoutAsync(settings);
            await NotConfiguredAsync(settings, dir);
            await SsrfAsync(settings);
            await PayloadAsync(settings, dir); // T71 PR②：本文あり（暗号化）の経路。上の検査は本文なしの従来経路
        }
        finally { key.Dispose(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    static Task SettingsAsync(PushVapidSettings s, ECDsa key, string keyFile, string dir)
    {
        string? E(string? file, string? subject, string? pub, string name) => name switch { PushVapidSettings.PrivateKeyFileSetting => file, PushVapidSettings.SubjectSetting => subject, PushVapidSettings.PublicKeySetting => pub, _ => null };
        Check(PushVapidSettings.Load(n => E(keyFile, "mailto:ops@example.invalid", s.PublicKey, n)) is not null, "設定が揃えば読める");
        Check(PushVapidSettings.Load(n => E(keyFile, "https://example.invalid/contact", s.PublicKey, n)) is not null, "件名は https: でもよい");
        Check(PushVapidSettings.Load(n => E(null, "mailto:ops@example.invalid", s.PublicKey, n)) is null, "鍵ファイルなしは null");
        Check(PushVapidSettings.Load(n => E(keyFile, null, s.PublicKey, n)) is null && PushVapidSettings.Load(n => E(keyFile, "ops@example.invalid", s.PublicKey, n)) is null && PushVapidSettings.Load(n => E(keyFile, "http://example.invalid", s.PublicKey, n)) is null &&
              PushVapidSettings.Load(n => E(keyFile, "mailto:bad subject@example.invalid", s.PublicKey, n)) is null, "件名なし・mailto/https以外・空白入りは null");
        Check(PushVapidSettings.Load(n => E(keyFile, "mailto:ops@example.invalid", null, n)) is null && PushVapidSettings.Load(n => E(keyFile, "mailto:ops@example.invalid", "not-a-key", n)) is null, "公開鍵なし・不正は null");
        Check(!s.ToString().Contains(keyFile) && !s.ToString().Contains(s.PublicKey), "設定のToStringに値を出さない");
        _ = key; _ = dir;
        return Task.CompletedTask;
    }

    static async Task RequestAsync(PushVapidSettings settings, ECDsa key)
    {
        using var server = new FakePushServer(); var clock = new FakeClock();
        using var sender = new HttpPushSender(settings, clock, new LoopbackTestPolicy(server.Port), TimeSpan.FromSeconds(5));
        var result = await sender.SendAsync(new PushTarget(server.Url("/wpush/token-123"), 120, "high"), CancellationToken.None);
        Check(result.Outcome == PushSendOutcome.Accepted && server.Requests.Count == 1, "201 は Accepted（要求は1回）");
        var seen = server.Requests.Single();
        Check(seen.Method == "POST" && seen.Path == "/wpush/token-123", "POST・endpointのパス");
        Check(seen.BodyLength == 0 && seen.Headers.GetValueOrDefault("Content-Length") == "0" && !seen.Headers.ContainsKey("Content-Encoding") && !seen.Headers.ContainsKey("Content-Type") && !seen.Headers.ContainsKey("Topic"), "本文なし（本文0バイト・Content-Length 0・暗号化なし。T71後も本文なしの経路は従来どおり）");
        Check(seen.Headers["TTL"] == "120" && seen.Headers["Urgency"] == "high", "TTL・Urgency ヘッダー");
        var auth = seen.Headers["Authorization"];
        Check(auth.StartsWith("vapid t=") && auth.Contains(", k=" + settings.PublicKey) && auth.Count(c => c == ',') == 1, "Authorization は vapid t=<JWT>, k=<公開鍵>");
        var jwt = auth["vapid t=".Length..auth.IndexOf(", k=", StringComparison.Ordinal)];
        var parts = jwt.Split('.');
        Check(parts.Length == 3 && parts.All(p => p.Length > 0 && !p.Contains('=') && !p.Contains('+') && !p.Contains('/')), "JWTは3部分のbase64url（パディングなし）");
        using var header = JsonDocument.Parse(Decode(parts[0])); using var claims = JsonDocument.Parse(Decode(parts[1]));
        Check(header.RootElement.GetProperty("alg").GetString() == "ES256" && header.RootElement.GetProperty("typ").GetString() == "JWT", "alg＝ES256・typ＝JWT");
        Check(claims.RootElement.GetProperty("aud").GetString() == $"http://127.0.0.1:{server.Port}", "aud＝endpointのorigin（パスを含まない）");
        var exp = claims.RootElement.GetProperty("exp").GetInt64();
        Check(exp > clock.Unix && exp - clock.Unix <= 12 * 3600 && exp - clock.Unix == 3600, "exp は未来で12時間以内（1時間）");
        Check(claims.RootElement.GetProperty("sub").GetString() == "mailto:ops@example.invalid", "sub＝設定の件名");
        var signature = Decode(parts[2]);
        Check(signature.Length == 64 && key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "ES256署名（R||S 64バイト）が合成鍵の公開鍵で検証できる");
        Check(!key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1] + "x"), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "対照：改ざんした内容は検証に失敗する");
        // audは別オリジンのendpointで変わる（別ポートの同ホスト）。同じ署名器で異なる aud。
        clock.Advance(TimeSpan.FromHours(1));
        await sender.SendAsync(new PushTarget(server.Url("/other"), 0), CancellationToken.None);
        var second = server.Requests.Last().Headers["Authorization"]; var exp2 = JsonDocument.Parse(Decode(second.Split("t=")[1].Split('.')[1])).RootElement.GetProperty("exp").GetInt64();
        Check(exp2 - clock.Unix == 3600 && server.Requests.Last().Headers["TTL"] == "0" && server.Requests.Last().Headers["Urgency"] == "normal", "expは送信時刻から計算する・TTL 0・既定のUrgency normal");
    }

    static async Task StatusAsync(PushVapidSettings settings)
    {
        using var server = new FakePushServer();
        using var sender = new HttpPushSender(settings, new FakeClock(), new LoopbackTestPolicy(server.Port), TimeSpan.FromSeconds(5));
        var table = new (int Status, PushSendOutcome Outcome)[]
        {
            (200, PushSendOutcome.Accepted), (201, PushSendOutcome.Accepted), (202, PushSendOutcome.Accepted),
            (404, PushSendOutcome.Gone), (410, PushSendOutcome.Gone),
            (408, PushSendOutcome.Transient), (429, PushSendOutcome.Transient), (500, PushSendOutcome.Transient), (502, PushSendOutcome.Transient), (503, PushSendOutcome.Transient), (504, PushSendOutcome.Transient),
            (400, PushSendOutcome.Permanent), (401, PushSendOutcome.Permanent), (403, PushSendOutcome.Permanent), (413, PushSendOutcome.Permanent), (422, PushSendOutcome.Permanent), (304, PushSendOutcome.Permanent)
        };
        foreach (var (status, outcome) in table)
        {
            server.Status = status;
            Check((await sender.SendAsync(new PushTarget(server.Url(), 60), CancellationToken.None)).Outcome == outcome, $"HTTP {status} は {outcome}");
        }
        Check(server.Requests.Count == table.Length, "各状態を1回ずつ送った（自動再送なし）");
        // 応答本文は読まない・例外にも出さない（戻り値は結果だけ）。
        server.Status = 400;
        var r = await sender.SendAsync(new PushTarget(server.Url(), 60), CancellationToken.None);
        Check(!r.ToString().Contains("secret"), "応答本文は結果に含まれない");
    }

    static async Task RedirectTimeoutAsync(PushVapidSettings settings)
    {
        using var server = new FakePushServer();
        using (var sender = new HttpPushSender(settings, new FakeClock(), new LoopbackTestPolicy(server.Port), TimeSpan.FromSeconds(5)))
        {
            server.RedirectTo = server.Url("/second");
            var r = await sender.SendAsync(new PushTarget(server.Url("/first"), 60), CancellationToken.None);
            Check(r.Outcome == PushSendOutcome.Permanent && server.Requests.Count == 1 && server.Requests.Single().Path == "/first", "リダイレクトは追従せず Permanent（遷移先へは1回も送らない）");
            server.RedirectTo = null;
        }
        using (var sender = new HttpPushSender(settings, new FakeClock(), new LoopbackTestPolicy(server.Port), TimeSpan.FromMilliseconds(300)))
        {
            server.Delay = TimeSpan.FromSeconds(3); server.Status = 201;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await sender.SendAsync(new PushTarget(server.Url("/slow"), 60), CancellationToken.None);
            Check(r.Outcome == PushSendOutcome.Transient && sw.Elapsed < TimeSpan.FromSeconds(2.5), "タイムアウトは Transient（待ち続けない）");
            using var cts = new CancellationTokenSource(); cts.CancelAfter(100);
            var cancelled = false;
            try { await sender.SendAsync(new PushTarget(server.Url("/slow2"), 60), cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "呼び出し側のキャンセルは例外として伝える（Transientにしない）");
            server.Delay = TimeSpan.Zero;
        }
        var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); var deadPort = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
        using (var sender = new HttpPushSender(settings, new FakeClock(), new LoopbackTestPolicy(deadPort), TimeSpan.FromSeconds(5)))
            Check((await sender.SendAsync(new PushTarget($"http://127.0.0.1:{deadPort}/x", 60), CancellationToken.None)).Outcome == PushSendOutcome.Transient, "接続できない（拒否）は Transient");
    }

    static async Task NotConfiguredAsync(PushVapidSettings settings, string dir)
    {
        using var server = new FakePushServer();
        var policy = new LoopbackTestPolicy(server.Port);
        var target = new PushTarget(server.Url(), 60);
        Check((await new DisabledPushSender().SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured, "DisabledPushSender は常に NotConfigured");
        using (var missing = new HttpPushSender(new PushVapidSettings(Path.Combine(dir, "none.pem"), settings.Subject, settings.PublicKey), new FakeClock(), policy, TimeSpan.FromSeconds(2)))
            Check((await missing.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured, "鍵ファイルが無ければ NotConfigured");
        var garbage = Path.Combine(dir, "garbage.pem"); File.WriteAllText(garbage, "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n");
        using (var bad = new HttpPushSender(new PushVapidSettings(garbage, settings.Subject, settings.PublicKey), new FakeClock(), policy, TimeSpan.FromSeconds(2)))
            Check((await bad.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured, "読めない鍵は NotConfigured");
        var (other, otherKey, _, otherDir) = NewSettings();
        using (var mismatch = new HttpPushSender(new PushVapidSettings(other.PrivateKeyFile, settings.Subject, settings.PublicKey), new FakeClock(), policy, TimeSpan.FromSeconds(2)))
            Check((await mismatch.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured, "公開鍵が秘密鍵と一致しなければ NotConfigured（送信時に確認）");
        // 修正後は再起動なしで送れる（失敗は保持しない）。
        var late = Path.Combine(dir, "late.pem");
        using (var lateSender = new HttpPushSender(new PushVapidSettings(late, settings.Subject, settings.PublicKey), new FakeClock(), policy, TimeSpan.FromSeconds(2)))
        {
            Check((await lateSender.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured, "鍵が無い間は NotConfigured");
            File.Copy(settings.PrivateKeyFile, late);
            Check((await lateSender.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.Accepted, "鍵を置けば再起動なしで Accepted");
        }
        Check(server.Requests.Count == 1, "NotConfigured のときは外部へ1回も送らない");
        otherKey.Dispose(); try { Directory.Delete(otherDir, true); } catch (IOException) { }
    }

    static async Task SsrfAsync(PushVapidSettings settings)
    {
        using var server = new FakePushServer();
        using var sender = new HttpPushSender(settings, new FakeClock()); // 本番の構成（ProductionPushEndpointPolicy）
        string[] rejected =
        [
            $"https://127.0.0.1:{server.Port}/x", $"http://127.0.0.1:{server.Port}/x", $"https://localhost:{server.Port}/x", "https://localhost/x", "https://10.0.0.5/x", "https://192.168.1.1/x", "https://172.16.0.1/x",
            "https://[::1]/x", "https://169.254.169.254/latest", "https://100.64.0.1/x", "https://0.0.0.0/x", "https://[fe80::1]/x", "https://[fc00::1]/x", "https://[::ffff:127.0.0.1]/x",
            "http://fcm.googleapis.com/fcm/send/x", "https://fcm.googleapis.com:8443/fcm/send/x", "https://user@fcm.googleapis.com/fcm/send/x", "https://fcm.googleapis.com/", "https://fcm.googleapis.com/fcm/send/x?y=1",
            "https://evil.example/x", "https://fcm.googleapis.com.evil.example/x", "https://sub.fcm.googleapis.com/x", "ftp://fcm.googleapis.com/x", "file:///etc/passwd", "not a url"
        ];
        for (var i = 0; i < rejected.Length; i++)
            Check((await sender.SendAsync(new PushTarget(rejected[i], 60), CancellationToken.None)).Outcome == PushSendOutcome.Permanent, $"本番の規則で拒否（Permanent）：宛先{i + 1}/{rejected.Length}");
        Check(server.Requests.IsEmpty, "拒否した宛先へは1回も接続しない（loopbackの偽サーバーに届かない）");

        var policy = ProductionPushEndpointPolicy.Instance;
        foreach (var bad in new[] { "127.0.0.1", "127.1.2.3", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.0.1", "169.254.1.1", "100.64.0.1", "100.127.255.255", "0.0.0.0", "0.1.2.3", "224.0.0.1", "255.255.255.255", "192.0.0.1", "198.18.0.1", "::1", "::", "fe80::1", "fec0::1", "fc00::1", "fd12::1", "ff02::1", "::ffff:10.0.0.1", "::ffff:127.0.0.1", "2001:db8::1" })
            Check(!policy.AllowsAddress(IPAddress.Parse(bad)), "本番の規則は接続先 " + bad + " を拒否する");
        foreach (var good in new[] { "8.8.8.8", "142.250.0.1", "172.15.0.1", "172.32.0.1", "100.63.0.1", "2607:f8b0:4004::1" })
            Check(policy.AllowsAddress(IPAddress.Parse(good)), "本番の規則は公開アドレス " + good + " を拒否しない");

        // 許可ホストのDNSが内部を指す場合（localhost→127.0.0.1）：endpointの検査を通っても、接続先アドレスの検査で遮断する。
        using var rebinding = new HttpPushSender(settings, new FakeClock(), new LoopbackTestPolicy(server.Port, hostName: true), TimeSpan.FromSeconds(5));
        var r = await rebinding.SendAsync(new PushTarget($"http://localhost:{server.Port}/x", 60), CancellationToken.None);
        Check(r.Outcome == PushSendOutcome.Permanent && server.Requests.IsEmpty, "名前解決先が内部アドレスなら接続せず Permanent（DNS rebinding対策）");
        Check(ProductionPushEndpointPolicy.Instance.AllowsEndpoint("https://fcm.googleapis.com/fcm/send/abc") && !ProductionPushEndpointPolicy.Instance.AllowsEndpoint("https://example.com/fcm/send/abc"), "本番のendpoint規則は PushDeviceRules と同じ（許可ホストの完全一致）");
    }
}
