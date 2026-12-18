using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// Push本文の暗号化（T71 PR①）。RFC 8291 付録A・§5 のテストベクター（RFC本文から写した値）との一致と、
/// 受信側（ブラウザー相当）の復号を検査内に別実装して往復する自己整合の検査。合成データだけ・通信なし。
/// RFC 8188 側の独立したテストベクターは未実施（8291の付録Aは8188の手順を通して含む）。
/// </summary>
static class PushPayloadEncryptionChecks
{
    static byte[] B(string s) => Base64Url.DecodeFromChars(s.Replace(" ", "").Replace("\n", ""));

    // ---- RFC 8291 付録A・§5（https://www.rfc-editor.org/rfc/rfc8291.txt から転記。空白は除去） ----
    const string Plain = "V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24";
    const string AsPublic = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    const string AsPrivate = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
    const string UaPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    const string UaPrivate = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
    const string Salt = "DGv6ra1nlYgDCS1FRnbzlw";
    const string AuthSecret = "BTBZMqHH6r4Tts7J_aSIgg";
    const string EcdhSecret = "kyrL1jIIOHEzg3sM2ZWRHDRB62YACZhhSlknJ672kSs";
    const string PrkKey = "Snr3JMxaHVDXHWJn5wdC52WjpCtd2EIEGBykDcZW32k";
    const string Ikm = "S4lYMb_L0FxCeq0WhDx813KgSYqU26kOyzWUdsXYyrg";
    const string Prk = "09_eUZGrsvxChDCGRCdkLiDXrReGOEVeSCdCcPBSJSc";
    const string CekInfoB64 = "Q29udGVudC1FbmNvZGluZzogYWVzMTI4Z2NtAA";
    const string Cek = "oIhVW04MRdy2XN9CiKLxTg";
    const string NonceInfoB64 = "Q29udGVudC1FbmNvZGluZzogbm9uY2UA";
    const string Nonce = "4h_95klXJ5E_qnoN";
    const string Header = "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    const string Ciphertext = "8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ";
    const string Section5Body =
        "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" +
        "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" +
        "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    static byte[] Hmac(byte[] key, params byte[][] parts) { using var h = new HMACSHA256(key); return h.ComputeHash(parts.SelectMany(x => x).ToArray()); }

    /// <summary>受信側の復号（検査用の別実装。HKDFは使わずHMACで直に書く）。ua_private と本文から平文を返す。</summary>
    static byte[] Decrypt(byte[] body, byte[] uaPrivate, byte[] uaPublic, byte[] auth)
    {
        var salt = body[..16]; var rs = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)); var idlen = body[20]; var asPublic = body[21..(21 + idlen)];
        if (rs != 4096 || idlen != 65) throw new Exception("header");
        using var me = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = uaPrivate, Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..] } });
        using var them = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] } });
        var ecdh = me.DeriveRawSecretAgreement(them.PublicKey);
        var prkKey = Hmac(auth, ecdh);
        var ikm = Hmac(prkKey, Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic, [1]);
        var prk = Hmac(salt, ikm);
        var cek = Hmac(prk, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"), [1])[..16];
        var nonce = Hmac(prk, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"), [1])[..12];
        var record = body[(21 + idlen)..]; var ct = record[..^16]; var tag = record[^16..]; var data = new byte[ct.Length];
        using var aes = new AesGcm(cek, 16); aes.Decrypt(nonce, ct, tag, data);
        var end = data.Length; while (end > 0 && data[end - 1] == 0) end--; // 末尾の0はパディング。直前が最後のレコードの区切り0x02
        if (end == 0 || data[end - 1] != 0x02) throw new Exception("delimiter");
        return data[..(end - 1)];
    }

    static bool Throws<T>(Action a, string word) where T : Exception { try { a(); return false; } catch (T e) { return e.Message == word; } }

    public static void Run()
    {
        // ======== 付録A：RFC 8291 のテストベクターとの照合 ========
        var plain = B(Plain); var uaPub = B(UaPublic); var auth = B(AuthSecret);
        Check(Encoding.ASCII.GetString(plain) == "When I grow up, I want to be a watermelon" && uaPub.Length == 65 && B(AsPublic).Length == 65 && B(Header).Length == 86, "付録Aの入力値の形（平文は ASCII の既知文・公開鍵は65バイト・見出しは86バイト）");

        // 中間値（検査内の独立したHMAC実装が、RFCの値を再現する）
        using (var me = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = B(AsPrivate), Q = new ECPoint { X = B(AsPublic)[1..33], Y = B(AsPublic)[33..] } }))
        using (var them = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = uaPub[1..33], Y = uaPub[33..] } }))
        {
            var ecdh = me.DeriveRawSecretAgreement(them.PublicKey);
            Check(ecdh.SequenceEqual(B(EcdhSecret)), "付録A：ecdh_secret が一致");
            var prkKey = Hmac(auth, ecdh); Check(prkKey.SequenceEqual(B(PrkKey)), "付録A：PRK_key が一致");
            var ikm = Hmac(prkKey, Encoding.ASCII.GetBytes("WebPush: info\0"), uaPub, B(AsPublic), [1]); Check(ikm.SequenceEqual(B(Ikm)), "付録A：IKM（key_info＝144バイト）が一致");
            var prk = Hmac(B(Salt), ikm); Check(prk.SequenceEqual(B(Prk)), "付録A：PRK が一致");
            Check(Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0").SequenceEqual(B(CekInfoB64)) && Encoding.ASCII.GetBytes("Content-Encoding: nonce\0").SequenceEqual(B(NonceInfoB64)), "付録A：cek_info・nonce_info のバイト列が一致");
            Check(Hmac(prk, B(CekInfoB64), [1])[..16].SequenceEqual(B(Cek)), "付録A：CEK が一致");
            Check(Hmac(prk, B(NonceInfoB64), [1])[..12].SequenceEqual(B(Nonce)), "付録A：NONCE が一致");
        }

        // 部品の出力（決定的な版）
        var body = PushPayloadEncryption.EncryptDeterministic(plain, uaPub, auth, B(AsPrivate), B(AsPublic), B(Salt), 0);
        Check(body.AsSpan(0, 86).SequenceEqual(B(Header)), "付録A：見出し86バイトが一致");
        Check(body.AsSpan(86).SequenceEqual(B(Ciphertext)) && body.Length == 144, "付録A：暗号文（タグ込み）が一致・全体144バイト（86+41+1+16。RFC §5 の Content-Length: 145 の表記とは1ずれる。本文のbase64url 192文字＝144バイトが正）");
        Check(body.SequenceEqual(B(Section5Body)) && Base64Url.EncodeToString(body) == Section5Body, "§5：本文全体（base64url 192文字）がバイト単位で一致");
        Check(Decrypt(B(Section5Body), B(UaPrivate), uaPub, auth).SequenceEqual(plain), "§5：RFCの本文を、検査内の受信側の復号で平文に戻せる");

        // ======== 自己整合：本番用 ========
        var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256); var up = ua.ExportParameters(true);
        var uaPubX = new byte[65]; uaPubX[0] = 4; up.Q.X!.CopyTo(uaPubX, 1); up.Q.Y!.CopyTo(uaPubX, 33);
        var authX = RandomNumberGenerator.GetBytes(16); var msg = Encoding.UTF8.GetBytes("{\"title\":\"SEM\",\"body\":\"テスト通知です\"}");
        var b1 = PushPayloadEncryption.Encrypt(msg, uaPubX, authX); var b2 = PushPayloadEncryption.Encrypt(msg, uaPubX, authX);
        Check(Decrypt(b1, up.D!, uaPubX, authX).SequenceEqual(msg) && Decrypt(b2, up.D!, uaPubX, authX).SequenceEqual(msg), "本番用：同じ鍵で往復して平文に戻る（日本語を含む）");
        Check(!b1.AsSpan(0, 16).SequenceEqual(b2.AsSpan(0, 16)) && !b1.AsSpan(21, 65).SequenceEqual(b2.AsSpan(21, 65)) && !b1.SequenceEqual(b2), "本番用：salt・使い捨て公開鍵・本文が毎回変わる");
        Check(b1[20] == 65 && b1[21] == 0x04 && BinaryPrimitives.ReadUInt32BigEndian(b1.AsSpan(16)) == 4096 && b1.Length <= 4096, "本番用：見出し（rs=4096・idlen=65・keyid＝非圧縮点）と全体長が4096以下");
        Check((b1.Length - 86 - 16) % 64 == 0 && b1.Length == 86 + 16 + (msg.Length + 1 + 63) / 64 * 64, "本番用：平文＋区切りが64の倍数へパディングされる");
        var wrongAuth = RandomNumberGenerator.GetBytes(16);
        Check(ThrowsType<AuthenticationTagMismatchException>(() => Decrypt(b1, up.D!, uaPubX, wrongAuth)), "別のauth_secretでは復号できない（タグの不一致）");
        var tampered = (byte[])b1.Clone(); tampered[^1] ^= 1; Check(ThrowsType<AuthenticationTagMismatchException>(() => Decrypt(tampered, up.D!, uaPubX, authX)), "改ざんすると復号できない（タグの不一致）");

        // パディング：決定的な版で pad を指定
        var padded = PushPayloadEncryption.EncryptDeterministic(plain, uaPub, auth, B(AsPrivate), B(AsPublic), B(Salt), 10);
        Check(padded.Length == 144 + 10 && Decrypt(padded, B(UaPrivate), uaPub, auth).SequenceEqual(plain), "パディングを指定しても往復で平文に戻る");

        // 上限
        var max = RandomNumberGenerator.GetBytes(PushPayloadEncryption.MaxAppPlaintextLength);
        var bm = PushPayloadEncryption.Encrypt(max, uaPubX, authX);
        Check(PushPayloadEncryption.MaxPlaintextLength == 3993 && bm.Length <= 4096 && Decrypt(bm, up.D!, uaPubX, authX).SequenceEqual(max), "アプリ上限（1024バイト）ちょうどは暗号化でき、往復で戻る");
        Check(Throws<ArgumentException>(() => PushPayloadEncryption.Encrypt(new byte[1025], uaPubX, authX), "payload-too-large"), "アプリ上限を超えると固定語の例外");
        var theo = PushPayloadEncryption.EncryptDeterministic(new byte[3993], uaPub, auth, B(AsPrivate), B(AsPublic), B(Salt), 0);
        Check(theo.Length == 4096, "理論上の上限（3993バイト）は全体4096ちょうど");
        Check(Throws<ArgumentException>(() => PushPayloadEncryption.EncryptDeterministic(new byte[3994], uaPub, auth, B(AsPrivate), B(AsPublic), B(Salt), 0), "payload-too-large"), "理論上の上限を超えると固定語の例外");
        Check(Throws<ArgumentException>(() => PushPayloadEncryption.EncryptDeterministic(new byte[10], uaPub, auth, B(AsPrivate), B(AsPublic), B(Salt), int.MaxValue), "payload-too-large"), "巨大なパディング長でも桁あふれせず固定語の例外");
        { var badPub = B(AsPublic); badPub[0] = 0x05; Check(Throws<ArgumentException>(() => PushPayloadEncryption.EncryptDeterministic(new byte[10], uaPub, auth, B(AsPrivate), badPub, B(Salt), 0), "invalid-input"), "送信側の公開鍵の先頭が0x04でなければ固定語の例外"); }

        // 不正入力：固定語・値を含まない
        Check(Throws<ArgumentException>(() => PushPayloadEncryption.Encrypt(msg, uaPubX[..64], authX), "invalid-input"), "ua_public の長さ違いは固定語の例外");
        Check(Throws<ArgumentException>(() => PushPayloadEncryption.Encrypt(msg, uaPubX, authX[..15]), "invalid-input"), "auth_secret の長さ違いは固定語の例外");
        var bad = (byte[])uaPubX.Clone(); bad[40] ^= 1; bad[64] ^= 1; // 曲線上にない点
        Check(Throws<CryptographicException>(() => PushPayloadEncryption.Encrypt(msg, bad, authX), "invalid-key"), "曲線上にない公開鍵は固定語の例外（鍵の値を含まない）");
        string leak = "";
        try { PushPayloadEncryption.Encrypt(msg, bad, authX); } catch (Exception e) { leak = e.ToString(); }
        Check(!leak.Contains(Base64Url.EncodeToString(authX)) && !leak.Contains(Convert.ToHexString(uaPubX)) && !leak.Contains("テスト通知"), "例外に鍵・平文が含まれない");
    }

    static bool ThrowsType<T>(Action a) where T : Exception { try { a(); return false; } catch (T) { return true; } catch { return false; } } // 例外の型だけを確かめる（文面はOSで違う）
    static bool ThrowsAny(Action a) { try { a(); return false; } catch { return true; } }
}
