using System.Buffers.Binary;
using System.Security.Cryptography;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// Web Pushの本文の暗号化（T71 PR①。RFC 8291・RFC 8188 aes128gcm の送信側だけ）。純粋関数で、通信・時計・ログ・設定・保存を持たない。呼び出し元はまだ無い（送信器への接続は PR②）。
/// 本番用 <see cref="Encrypt(ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> は使い捨てのP-256鍵と乱数saltを毎回作る。
/// 決定的な版 <see cref="EncryptDeterministic"/> は RFC 8291 付録Aのテストベクターの照合専用（本番のコードから呼ばない）。
/// 鍵・salt・平文・中間値を例外メッセージへ出さない（例外は固定語）。
/// </summary>
public static class PushPayloadEncryption
{
    public const int RecordSize = 4096, SaltLength = 16, KeyIdLength = 65, HeaderLength = SaltLength + 4 + 1 + KeyIdLength, TagLength = 16, AuthSecretLength = 16, PrivateKeyLength = 32;
    /// <summary>1レコードに収まる理論上の平文の上限（4096 − 86 − 16 − 区切り1）＝3993。</summary>
    public const int MaxPlaintextLength = RecordSize - HeaderLength - TagLength - 1;
    /// <summary>アプリとしての平文の上限（設計書4章）。</summary>
    public const int MaxAppPlaintextLength = 1024;
    public const int PadMultiple = 64;

    /// <summary>この環境で AES-GCM が使えるか。偽なら暗号化できない（呼び出し側は成功にせず NotConfigured とする）。</summary>
    public static bool IsSupported => AesGcm.IsSupported;

    static readonly byte[] KeyInfoPrefix = "WebPush: info\0"u8.ToArray(), CekInfo = "Content-Encoding: aes128gcm\0"u8.ToArray(), NonceInfo = "Content-Encoding: nonce\0"u8.ToArray();

    /// <summary>本番用。使い捨て鍵と乱数saltを作る。平文＋区切りを64の倍数へ切り上げるパディングを付ける。</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret)
    {
        if (plaintext.Length > MaxAppPlaintextLength) throw new ArgumentException("payload-too-large");
        using var asKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = asKey.ExportParameters(true);
        var asPrivate = p.D!; var asPublic = new byte[KeyIdLength];
        try
        {
            asPublic[0] = 0x04; p.Q.X!.CopyTo(asPublic, 1); p.Q.Y!.CopyTo(asPublic, 33);
            Span<byte> salt = stackalloc byte[SaltLength]; RandomNumberGenerator.Fill(salt);
            var pad = (plaintext.Length + 1 + PadMultiple - 1) / PadMultiple * PadMultiple - (plaintext.Length + 1);
            return EncryptCore(plaintext, uaPublic, authSecret, asPrivate, asPublic, salt, pad);
        }
        finally { CryptographicOperations.ZeroMemory(asPrivate); CryptographicOperations.ZeroMemory(p.Q.X); CryptographicOperations.ZeroMemory(p.Q.Y); }
    }

    /// <summary>付録Aのベクター照合専用。as_private・as_public・salt・パディング長を外から渡す。本番のコードから呼ばない（静的検査で固定）。</summary>
    public static byte[] EncryptDeterministic(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret, ReadOnlySpan<byte> asPrivate, ReadOnlySpan<byte> asPublic, ReadOnlySpan<byte> salt, int padLength)
    {
        if (asPrivate.Length != PrivateKeyLength || asPublic.Length != KeyIdLength || asPublic[0] != 0x04 || salt.Length != SaltLength) throw new ArgumentException("invalid-input");
        return EncryptCore(plaintext, uaPublic, authSecret, asPrivate, asPublic, salt, padLength);
    }

    static byte[] EncryptCore(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> uaPublic, ReadOnlySpan<byte> authSecret, ReadOnlySpan<byte> asPrivate, ReadOnlySpan<byte> asPublic, ReadOnlySpan<byte> salt, int padLength)
    {
        if (uaPublic.Length != KeyIdLength || uaPublic[0] != 0x04 || authSecret.Length != AuthSecretLength || padLength < 0) throw new ArgumentException("invalid-input");
        if ((long)plaintext.Length + 1 + padLength > RecordSize - HeaderLength - TagLength) throw new ArgumentException("payload-too-large");
        if (!AesGcm.IsSupported) throw new CryptographicException("unsupported");

        Span<byte> ecdh = stackalloc byte[32], prkKey = stackalloc byte[32], ikm = stackalloc byte[32], prk = stackalloc byte[32], cek = stackalloc byte[16], nonce = stackalloc byte[12];
        Span<byte> keyInfo = stackalloc byte[KeyInfoPrefix.Length + KeyIdLength * 2];
        try
        {
            var ecdhBytes = DeriveSharedSecret(asPrivate, asPublic, uaPublic);
            try { ecdhBytes.CopyTo(ecdh); } finally { CryptographicOperations.ZeroMemory(ecdhBytes); }
            HKDF.Extract(HashAlgorithmName.SHA256, ecdh, authSecret, prkKey);
            KeyInfoPrefix.CopyTo(keyInfo); uaPublic.CopyTo(keyInfo[KeyInfoPrefix.Length..]); asPublic.CopyTo(keyInfo[(KeyInfoPrefix.Length + KeyIdLength)..]);
            HKDF.Expand(HashAlgorithmName.SHA256, prkKey, ikm, keyInfo);
            HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt, prk);
            HKDF.Expand(HashAlgorithmName.SHA256, prk, cek, CekInfo);
            HKDF.Expand(HashAlgorithmName.SHA256, prk, nonce, NonceInfo);

            var body = new byte[HeaderLength + plaintext.Length + 1 + padLength + TagLength];
            salt.CopyTo(body); BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(SaltLength), RecordSize); body[SaltLength + 4] = KeyIdLength; asPublic.CopyTo(body.AsSpan(SaltLength + 5));
            var data = new byte[plaintext.Length + 1 + padLength];
            try
            {
                plaintext.CopyTo(data); data[plaintext.Length] = 0x02; // 最後（唯一）のレコードの区切り。後ろは0x00のパディング
                using var aes = new AesGcm(cek, TagLength);
                aes.Encrypt(nonce, data, body.AsSpan(HeaderLength, data.Length), body.AsSpan(HeaderLength + data.Length, TagLength));
            }
            finally { CryptographicOperations.ZeroMemory(data); }
            return body;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdh); CryptographicOperations.ZeroMemory(prkKey); CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(prk); CryptographicOperations.ZeroMemory(cek); CryptographicOperations.ZeroMemory(nonce);
        }
    }

    static byte[] DeriveSharedSecret(ReadOnlySpan<byte> asPrivate, ReadOnlySpan<byte> asPublic, ReadOnlySpan<byte> uaPublic)
    {
        var d = asPrivate.ToArray(); // 秘密鍵の複製。使い終えたら必ず消す
        try
        {
            using var mine = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = new ECPoint { X = asPublic[1..33].ToArray(), Y = asPublic[33..].ToArray() } });
            using var theirs = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = uaPublic[1..33].ToArray(), Y = uaPublic[33..].ToArray() } });
            return mine.DeriveRawSecretAgreement(theirs.PublicKey);
        }
        catch (CryptographicException) { throw new CryptographicException("invalid-key"); }
        finally { CryptographicOperations.ZeroMemory(d); }
    }
}
