using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// T71 PR②：HttpPushSender の本文あり（RFC 8291 aes128gcm）の経路。loopbackの偽Pushサービスが受けた本文を、検査側の受信者（合成のp256dh／auth）で復号して平文に戻す。
/// 暗号そのもの（付録Aのベクター・往復・境界）は Sem.Push.Checks の PushPayloadEncryptionChecks。ここは送信器の組立て（ヘッダー・分類・秘密を出さない・本文なしの不変）を見る。
/// </summary>
static partial class HttpSenderChecks
{
    static byte[] Hmac(byte[] key, params byte[][] parts) { using var h = new HMACSHA256(key); return h.ComputeHash(parts.SelectMany(x => x).ToArray()); }

    /// <summary>受信側の復号（検査用の別実装。HMACで直に書く）。</summary>
    static byte[] ReceiverDecrypt(byte[] body, ECParameters ua, byte[] auth)
    {
        var salt = body[..16]; var rs = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)); var idlen = body[20]; var asPublic = body[21..(21 + idlen)];
        if (rs != 4096 || idlen != 65) throw new InvalidOperationException("header");
        var uaPublic = new byte[] { 0x04 }.Concat(ua.Q.X!).Concat(ua.Q.Y!).ToArray();
        using var me = ECDiffieHellman.Create(ua);
        using var them = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] } });
        var ecdh = me.DeriveRawSecretAgreement(them.PublicKey);
        var prkKey = Hmac(auth, ecdh);
        var ikm = Hmac(prkKey, Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic, [1]);
        var prk = Hmac(salt, ikm);
        var cek = Hmac(prk, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"), [1])[..16];
        var nonce = Hmac(prk, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"), [1])[..12];
        var record = body[(21 + idlen)..]; var ct = record[..^16]; var tag = record[^16..]; var data = new byte[ct.Length];
        using var aes = new AesGcm(cek, 16); aes.Decrypt(nonce, ct, tag, data);
        var end = data.Length; while (end > 0 && data[end - 1] == 0) end--;
        if (end == 0 || data[end - 1] != 0x02) throw new InvalidOperationException("delimiter");
        return data[..(end - 1)];
    }

    static async Task PayloadAsync(PushVapidSettings settings, string dir)
    {
        using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = ua.ExportParameters(true);
        var p256dh = new byte[] { 0x04 }.Concat(uaParams.Q.X!).Concat(uaParams.Q.Y!).ToArray();
        var auth = RandomNumberGenerator.GetBytes(16);
        var plain = Encoding.UTF8.GetBytes("{\"v\":1,\"kind\":\"test\",\"title\":\"SEM\",\"body\":\"テスト通知です。この端末で通知を受け取れます。\"}");

        using var server = new FakePushServer(); var clock = new FakeClock();
        using var sender = new HttpPushSender(settings, clock, new LoopbackTestPolicy(server.Port), TimeSpan.FromSeconds(5));
        var target = new PushTarget(server.Url("/wpush/token-456"), 60, "normal", new PushContent(plain, p256dh, auth));
        var result = await sender.SendAsync(target, CancellationToken.None);
        Check(result.Outcome == PushSendOutcome.Accepted && server.Requests.Count == 1, "本文あり：201 は Accepted（要求は1回）");
        var seen = server.Requests.Single();
        Check(seen.Method == "POST" && seen.Path == "/wpush/token-456", "本文あり：POST・endpointのパス");
        Check(seen.Headers["Content-Encoding"] == "aes128gcm" && seen.Headers["Content-Type"] == "application/octet-stream", "Content-Encoding: aes128gcm・Content-Type: application/octet-stream");
        Check(seen.Headers["Content-Length"] == seen.BodyLength.ToString() && seen.BodyLength is > 86 + 17 and <= 4096, "Content-Length は暗号文の長さ（見出し86＋区切り・タグより大きく4096以下）");
        Check(seen.Headers["TTL"] == "60" && seen.Headers["Urgency"] == "normal", "TTL・Urgency は従来どおり");
        Check(!seen.Headers.ContainsKey("Topic") && !seen.Headers.ContainsKey("Crypto-Key") && !seen.Headers.ContainsKey("Encryption"), "Topic・Crypto-Key・Encryption は付けない（旧方式のヘッダーを使わない）");
        var authz = seen.Headers["Authorization"];
        Check(authz.StartsWith("vapid t=") && authz.Contains(", k=" + settings.PublicKey) && authz.Count(c => c == ',') == 1, "Authorization（VAPID）は従来どおり");
        Check(seen.Body[..16].Length == 16 && BinaryPrimitives.ReadUInt32BigEndian(seen.Body.AsSpan(16)) == 4096 && seen.Body[20] == 65 && seen.Body[21] == 0x04, "見出し：salt16・rs=4096・idlen=65・keyidは非圧縮点");
        Check(ReceiverDecrypt(seen.Body, uaParams, auth).SequenceEqual(plain), "受けた本文を検査側の受信者で復号すると、送った平文に戻る");
        Check(!Encoding.UTF8.GetString(seen.Body).Contains("テスト通知") && !Encoding.UTF8.GetString(seen.Body).Contains("kind"), "送信される本文に平文が現れない（暗号化されている）");

        // 送信ごとに暗号化をやり直す：同じ PushTarget を2回送ると salt と keyid が異なる。
        await sender.SendAsync(target, CancellationToken.None);
        var second = server.Requests.Last();
        Check(!second.Body[..16].SequenceEqual(seen.Body[..16]) && !second.Body[21..86].SequenceEqual(seen.Body[21..86]) && ReceiverDecrypt(second.Body, uaParams, auth).SequenceEqual(plain), "再送では salt と使い捨て鍵が新しくなる（再利用しない）・同じく復号できる");

        // 本文なし（Content = null）は従来どおり：本文0・Content-Encoding／Content-Type／Topic なし。
        var before = server.Requests.Count;
        await sender.SendAsync(new PushTarget(server.Url("/plain"), 60, "normal", null), CancellationToken.None);
        var plainSeen = server.Requests.Last();
        Check(server.Requests.Count == before + 1 && plainSeen.BodyLength == 0 && plainSeen.Headers["Content-Length"] == "0" && !plainSeen.Headers.ContainsKey("Content-Encoding") && !plainSeen.Headers.ContainsKey("Content-Type"), "Content が null なら従来どおりの空本文（暗号化しない）");

        // 応答の分類は本文ありでも同じ。
        foreach (var (status, outcome) in new[] { (404, PushSendOutcome.Gone), (410, PushSendOutcome.Gone), (429, PushSendOutcome.Transient), (500, PushSendOutcome.Transient), (413, PushSendOutcome.Permanent), (400, PushSendOutcome.Permanent) })
        {
            server.Status = status;
            Check((await sender.SendAsync(target, CancellationToken.None)).Outcome == outcome, $"本文あり：HTTP {status} は {outcome}");
        }
        server.Status = 201;

        // 入力の誤り：PushContent の構築で拒否（鍵の形・長さ）。値は例外に出ない。
        string? leaked = null;
        void Rejects(Func<PushContent> make, string name)
        {
            try { make(); Check(false, name); }
            catch (ArgumentException e) { Check(e.Message == "Invalid push content." && !e.Message.Contains("テスト"), name); leaked ??= e.ToString(); }
        }
        Rejects(() => new PushContent([], p256dh, auth), "平文が空は拒否");
        Rejects(() => new PushContent(new byte[1025], p256dh, auth), "平文 1025 バイトは拒否（上限 1024）");
        Check(new PushContent(new byte[1024], p256dh, auth) is not null, "平文 1024 バイトちょうどは受け付ける");
        Rejects(() => new PushContent(plain, p256dh[..64], auth), "p256dh が65バイトでなければ拒否");
        Rejects(() => new PushContent(plain, [0x02, .. p256dh[1..]], auth), "p256dh の先頭が 0x04 でなければ拒否");
        Rejects(() => new PushContent(plain, p256dh, auth[..15]), "auth が16バイトでなければ拒否");

        // 曲線上にない点：PushContent は形だけ見るので通り、送信器の暗号化で失敗し Permanent（要求は送らない・例外を外へ出さない・秘密を出さない）。
        var offCurve = new byte[65]; offCurve[0] = 0x04; offCurve[1] = 1; offCurve[33] = 2;
        var badTarget = new PushTarget(server.Url("/offcurve"), 60, "normal", new PushContent(plain, offCurve, auth));
        before = server.Requests.Count;
        var bad = await sender.SendAsync(badTarget, CancellationToken.None);
        Check(bad.Outcome == PushSendOutcome.Permanent && server.Requests.Count == before, "曲線上にない鍵は Permanent（外部へ送らない）");
        var text = badTarget.ToString() + bad + badTarget.Content + leaked;
        Check(!text.Contains(Convert.ToBase64String(auth)) && !text.Contains("テスト通知") && badTarget.Content!.ToString() == "PushContent(redacted)" && badTarget.ToString() == "PushTarget(redacted)", "ToString・戻り値・例外に鍵・平文が出ない");

        // 設定なし・SSRF：本文ありでも従来の判定が先（暗号化の前に NotConfigured／Permanent で止まり、外部へ送らない）。
        var disabled = await new DisabledPushSender().SendAsync(target, CancellationToken.None);
        Check(disabled.Outcome == PushSendOutcome.NotConfigured, "DisabledPushSender は本文ありでも NotConfigured");
        before = server.Requests.Count;
        using (var missing = new HttpPushSender(new PushVapidSettings(Path.Combine(dir, "none.pem"), settings.Subject, settings.PublicKey), clock, new LoopbackTestPolicy(server.Port), TimeSpan.FromSeconds(2)))
            Check((await missing.SendAsync(target, CancellationToken.None)).Outcome == PushSendOutcome.NotConfigured && server.Requests.Count == before, "VAPID設定が無ければ本文ありでも NotConfigured（送らない）");
        using (var prod = new HttpPushSender(settings, clock))
            Check((await prod.SendAsync(new PushTarget("https://evil.example/x", 60, "normal", new PushContent(plain, p256dh, auth)), CancellationToken.None)).Outcome == PushSendOutcome.Permanent && server.Requests.Count == before, "許可されない宛先は本文ありでも Permanent（送らない）");
    }
}
