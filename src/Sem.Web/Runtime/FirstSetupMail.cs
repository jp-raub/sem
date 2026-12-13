using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Sem.Authentication.Mail;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 初回設定の③（docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md 4.2・4.4）：メール設定の「保存して確認メールを送る」と受信確認。<b>保持はメモリだけ</b>で、DBへは書かない
/// （④の管理者の作成が、確認済みの内容を同じトランザクションで有効化する）。
/// <list type="bullet">
/// <item>保持するのは、接続の設定（パスワードは製品の鍵で保護した値だけ）・確認トークンの SHA-256・期限・確認済みの印。平文のパスワードと宛先は送信の間だけ。</item>
/// <item>送信は同時に1件、1分に1回・1プロセス10回まで。同じ <c>operationId</c>・同じ内容の再送は直前の結果を返す（内容が違えば新しい保存）。</item>
/// <item>トークンは256bit・一回限り・30分。保存し直すと、送信の開始で前のリンクは無効になり、確認済みも消える。</item>
/// <item>限定セッションが終われば <see cref="Clear"/> で全部捨てる（送信中だった結果も反映しない）。送信の回数は戻さない。</item>
/// </list>
/// 出力は固定語だけ：<c>SEM_SETUP_MAIL result=&lt;結果コード&gt;</c>・<c>SEM_SETUP_MAIL_VERIFIED</c>。ホスト・ユーザー名・パスワード・アドレス・トークン・例外本文は出さない。
/// </summary>
internal sealed class FirstSetupMail(FirstSetupStartup startup, TextWriter log, SetupMailProbeHooks? probe = null)
{
    public const int SendLimit = 10;
    public static readonly TimeSpan SendInterval = TimeSpan.FromMinutes(1), TokenLifetime = TimeSpan.FromMinutes(30);

    readonly object gate = new();
    SetupMailActivation? held;
    byte[]? tokenHash; // 未確認のリンクがある間だけ
    DateTimeOffset tokenExpires, lastSent;
    bool verified, sending;
    int sent, epoch; // epoch：Clear のたびに進める（送信中に保持を捨てたら、その結果を反映しない）
    (string OperationId, byte[] Input, FirstSetupStorage.Reply Reply)? last; // Input：入力の MAC（平文もパスワードのハッシュも残さない）
    readonly byte[] inputKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>確認済みの内容（④が有効化する）。未確認なら null。保護済みパスワードは写しを返す（<see cref="Clear"/> で消されない）。</summary>
    public SetupMailActivation? Verified
    {
        get { lock (gate) return verified && held is not null ? held with { ProtectedPassword = held.ProtectedPassword?.ToArray() } : null; }
    }

    /// <summary><c>mail</c>＝入力待ち、<c>mail-sent-verify</c>＝確認待ち、<c>verified</c>＝確認済み。</summary>
    public string Stage
    {
        get { lock (gate) return verified ? "verified" : tokenHash is not null && startup.Clock.GetUtcNow() < tokenExpires ? "mail-sent-verify" : "mail"; }
    }

    public async Task<FirstSetupStorage.Reply> SaveAndSendAsync(string operationId, SetupMailInput input, CancellationToken ct)
    {
        int started;
        var serialized = JsonSerializer.SerializeToUtf8Bytes(input);
        var fingerprint = HMACSHA256.HashData(inputKey, serialized);
        CryptographicOperations.ZeroMemory(serialized);
        lock (gate) {
            if (sending) return Code(StatusCodes.Status409Conflict, "busy");
            if (last is { } previous && string.Equals(previous.OperationId, operationId, StringComparison.Ordinal) && CryptographicOperations.FixedTimeEquals(previous.Input, fingerprint))
                return previous.Reply;
            // 上限は待っても回復しないので、1分の制限と別の固定語にする（画面が次の操作を言い分ける）。
            if (sent >= SendLimit) return Code(StatusCodes.Status429TooManyRequests, "send-limit");
            if (sent > 0 && startup.Clock.GetUtcNow() - lastSent < SendInterval) return Code(StatusCodes.Status429TooManyRequests, "rate-limited");
            sending = true; started = epoch;
        }
        try {
            byte[]? protectedPassword = null;
            if (input.Password is not null) {
                var plain = Encoding.UTF8.GetBytes(input.Password);
                // 製品の鍵を読めない：送信も保持もしない（鍵は作らない）。例外本文は出さない。
                try { protectedPassword = startup.CreateMailProtector().Protect(plain); }
                catch (Exception) { return new(StatusCodes.Status503ServiceUnavailable, new { reason = "maintenance" }); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var hash = Hash(token);
            var mail = new OutgoingEmail(SemMessageId.For("first-setup-mail", Convert.ToHexStringLower(hash)), input.Recipient, "SEM 初期設定：メール送信の確認",
                Body(startup.Product.Authentication.PublicOrigin + "/#mail-verify=" + token));
            // 保存し直しは送信の開始で前のリンク・確認済み・直前の結果を捨てる（送信中に古いリンクや古い設定が使われないように）。
            lock (gate) { sent++; lastSent = startup.Clock.GetUtcNow(); last = null; Discard(); }
            var result = await SetupMailProbe.SendAsync(input, mail, probe, ct);
            log.WriteLine("SEM_SETUP_MAIL result=" + result);
            var accepted = result == "accepted";
            lock (gate) {
                if (epoch != started) return Code(StatusCodes.Status409Conflict, "state"); // 送信中にセッションが終わった：何も保持しない
                Discard();
                held = new(input.Host, input.Port, input.Security, input.Username, protectedPassword, input.FromAddress, input.FromDisplayName);
                if (accepted) { tokenHash = hash; tokenExpires = startup.Clock.GetUtcNow() + TokenLifetime; }
                var reply = new FirstSetupStorage.Reply(StatusCodes.Status200OK, new { stage = accepted ? "mail-sent-verify" : "mail", result });
                last = (operationId, fingerprint, reply);
                return reply;
            }
        } finally {
            lock (gate) sending = false;
        }
    }

    /// <summary>受信確認。一致して期限内なら確認済みにする（一回限り）。違い・期限切れ・使用済み・送信前は区別しない。</summary>
    public FirstSetupStorage.Reply Verify(string token)
    {
        var candidate = Hash(token);
        lock (gate) {
            if (tokenHash is null || startup.Clock.GetUtcNow() >= tokenExpires || !CryptographicOperations.FixedTimeEquals(candidate, tokenHash))
                return Code(StatusCodes.Status400BadRequest, "verification");
            tokenHash = null; verified = true;
        }
        log.WriteLine("SEM_SETUP_MAIL_VERIFIED");
        return new(StatusCodes.Status200OK, new { stage = "admin" });
    }

    /// <summary>保持を全て捨てる（限定セッションの終了・④の成功・ホストの停止）。</summary>
    public void Clear()
    {
        lock (gate) { epoch++; last = null; Discard(); }
    }

    // ロック内。
    void Discard()
    {
        if (held?.ProtectedPassword is { } password) CryptographicOperations.ZeroMemory(password);
        held = null; tokenHash = null; verified = false;
    }

    static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    static FirstSetupStorage.Reply Code(int status, string code) => new(status, new { code });

    static string Body(string link) =>
        "SEM の初期設定で、メール送信の確認メールを送りました。\n\n" +
        "このメールが届いたことを確認するため、初期設定を始めたブラウザーで次のリンクを開き、画面のボタンで受信を確認してください。\n" +
        link + "\n\nこのリンクは送信から30分以内に1回だけ有効です。心当たりがない場合は、このメールを破棄してください。\n";
}
