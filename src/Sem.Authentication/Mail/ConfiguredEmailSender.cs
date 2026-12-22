using System.Globalization;
using System.Net.Mail;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Data;
namespace Sem.Authentication.Mail;

// DBの有効改訂を送信用に検査した値（docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md 3.1・10章②）。パスワードは保護済みのバイト列のまま持つ。
internal sealed record StoredMailTarget(string RevisionId, string Host, int Port, MailSecurity Security, string? Username, byte[]? ProtectedPassword, string FromAddress, string FromDisplayName)
{
    public override string ToString() => "StoredMailTarget(redacted)";
}

// 検査用の差し込み口（平文の偽SMTP・短いタイムアウト・DB改訂の接続先ポート、または改訂ポート→偽SMTPのポートの写像）。製品は渡さない。
// 差し込み口を使う経路は、Connect を渡したときだけ接続先の検査付き接続（loopbackを許す検査用の規則）を使う。製品の経路は常に MailEndpointGuard の製品規則で検査する。
internal sealed record MailTransportOverride(SecureSocketOptions Security, TimeSpan Timeout, int? DatabasePort = null, Func<int, int>? PortMap = null,
    Func<string, int, CancellationToken, Task<System.Net.Sockets.Socket>>? Connect = null);

/// <summary>
/// 実行中に差し替えられる送信器（MAIL-SETTINGS-WEB-DESIGN 10章②）。読み先の順序：
/// ① DBの有効設定（<c>MailSettingsState.ActiveRevisionId</c> が指す検証済みの改訂）→ ② 無ければ環境変数 <c>SEM_MAIL_*</c>（現行どおりの <see cref="SmtpEmailSender"/>）→ ③ 無ければ <see cref="EmailSendOutcome.NotConfigured"/>。
/// 送信のたびに状態表の <c>Epoch</c>・有効改訂IDを確かめ、変わっていれば改訂を読み直す（再起動不要）。送信中の1通は開始時点の設定で送る。
/// DBに有効設定があるのに使えない（未検証・値の不正・鍵が無く復号できない）ときは環境変数へ戻らず <c>NotConfigured</c>（成功扱いにしない）。
/// DBを読めないときも <c>NotConfigured</c>。ログは出さず、ホスト・ユーザー名・パスワード・宛先を例外・結果へ含めない。
/// </summary>
public sealed class ConfiguredEmailSender : ISemEmailSender
{
    /// <summary>SMTPパスワードを保護する Data Protection の目的（設計 3.2・3.3）。</summary>
    public const string ProtectionPurpose = "SEM.MailSettings.v1";
    /// <summary>環境変数 SEM_MAIL_* が配置に残っているときの固定語（起動時に1行）。値は読まず、送信はDBの有効設定だけ（Q45=A）。</summary>
    public const string EnvironmentRetiredNotice = "SEM_MAIL_ENV_RETIRED";
    /// <summary>（PR-5で削除）DBの有効設定と環境変数の両方があるとき、起動時に1行だけ出す固定語（値は出さない）。</summary>
    public const string EnvironmentIgnoredNotice = "SEM_MAIL_ENV_IGNORED";
    /// <summary>環境変数の設定で送信していて、DBに有効設定が無いとき、起動時に1行だけ出す固定語（値は出さない。設計 6章③・10章⑥）。</summary>
    public const string EnvironmentInUseNotice = "SEM_MAIL_ENV_IN_USE";

    sealed record Cached(long Epoch, string RevisionId, ISemEmailSender Sender);

    readonly IServiceScopeFactory? scopes;
    readonly IDataProtector? protector;
    readonly ISemEmailSender? environment;
    readonly MailTransportOverride? transport;
    volatile Cached? cached;

    public ConfiguredEmailSender(IServiceProvider services, MailSettings? environment)
        : this(services.GetService<IServiceScopeFactory>(), services.GetService<IDataProtectionProvider>(), environment, null) { }

    internal ConfiguredEmailSender(IServiceScopeFactory? scopes, IDataProtectionProvider? protection, MailSettings? environment, MailTransportOverride? transport)
    {
        this.scopes = scopes;
        protector = protection?.CreateProtector(ProtectionPurpose);
        this.transport = transport;
        this.environment = environment is null ? null
            : transport is null ? new SmtpEmailSender(environment) : new SmtpEmailSender(environment, transport.Security, transport.Timeout);
    }

    public override string ToString() => "ConfiguredEmailSender(redacted)";

    /// <summary>送信設定があるか（環境変数がある、またはDBに有効設定がある）。業務側の「メールを使えるか」の判定に使う（<see cref="SemMail.IsAvailable"/>）。</summary>
    public bool IsConfigured
    {
        get
        {
            if (environment is not null) return true;
            if (scopes is null) return false;
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetService<ApplicationDbContext>();
                return db is not null && db.MailSettingsStates.AsNoTracking().Any(s => s.Id == 1 && s.ActiveRevisionId != null);
            }
            catch (Exception e) when (e is not OperationCanceledException) { return false; } // 読めないときは「使えない」側へ倒す
        }
    }

    /// <summary>DBに有効設定があるか。起動時の <see cref="EnvironmentIgnoredNotice"/> の判定に使う。読めなければ false。</summary>
    public async Task<bool> DatabaseActiveAsync(CancellationToken ct)
    {
        if (scopes is null) return false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<ApplicationDbContext>();
            return db is not null && await db.MailSettingsStates.AsNoTracking().AnyAsync(s => s.Id == 1 && s.ActiveRevisionId != null, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    /// <summary>起動時の運用者向け警告の固定語。環境変数の設定が無ければ null。DBに有効設定があれば <see cref="EnvironmentIgnoredNotice"/>（環境変数は使われない）、無ければ <see cref="EnvironmentInUseNotice"/>（環境変数で動作中）。</summary>
    public async Task<string?> EnvironmentNoticeAsync(CancellationToken ct) =>
        environment is null ? null : await DatabaseActiveAsync(ct) ? EnvironmentIgnoredNotice : EnvironmentInUseNotice;

    public async Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken)
    {
        ISemEmailSender? sender;
        try { sender = await ResolveAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return EmailSendOutcome.NotConfigured; } // DBを読めない：どの設定で送るか決められないので送らない（例外本文は出さない）
        return sender is null ? EmailSendOutcome.NotConfigured : await sender.SendAsync(mail, cancellationToken);
    }

    // DBの有効改訂→環境変数→null（NotConfigured）。改訂は Epoch・改訂IDが同じ間はキャッシュを使う。
    async Task<ISemEmailSender?> ResolveAsync(CancellationToken ct)
    {
        if (scopes is null) return environment;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<ApplicationDbContext>();
        if (db is null) return environment;
        var state = await db.MailSettingsStates.AsNoTracking().Where(s => s.Id == 1)
            .Select(s => new { s.Epoch, s.ActiveRevisionId }).FirstOrDefaultAsync(ct);
        if (state?.ActiveRevisionId is null) { cached = null; return environment; }
        var current = cached;
        if (current is not null && current.Epoch == state.Epoch && current.RevisionId == state.ActiveRevisionId) return current.Sender;
        var revision = await db.MailSettingsRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == state.ActiveRevisionId, ct);
        var target = revision is null ? null : Validate(revision);
        ISemEmailSender sender = target is null ? new DisabledEmailSender()
            : transport is null ? new SmtpEmailSender(target, protector, SmtpEmailSender.Options(target.Security), TimeSpan.FromSeconds(15), connect: MailEndpointGuard.ConnectAsync)
            : new SmtpEmailSender(target, protector, transport.Security, transport.Timeout, transport.PortMap?.Invoke(target.Port) ?? transport.DatabasePort, transport.Connect);
        cached = new(state.Epoch, state.ActiveRevisionId, sender);
        return sender;
    }

    // DBの CHECK に加え、送信側でも値を検査する（ヘッダー注入・未検証の改訂を通さない）。不正なら null（値は出さない）。
    internal static StoredMailTarget? Validate(Sem.Web.Core.MailSettingsRevision r)
    {
        if (r.VerifiedAt is null || r.State == "Draft") return null; // 検証済みの改訂だけを有効にする
        if (!ValidText(r.Host, 253) || Uri.CheckHostName(r.Host) == UriHostNameType.Unknown) return null;
        if (r.Port is not (587 or 465 or 2525)) return null;
        var security = r.Security switch { 0 => MailSecurity.StartTls, 1 => MailSecurity.SslOnConnect, _ => (MailSecurity?)null };
        if (security is null) return null;
        if ((r.Username is null) != (r.ProtectedPassword is null)) return null;
        if (r.Username is not null && (!ValidText(r.Username, 256) || r.ProtectedPassword is not { Length: > 0 })) return null;
        if (!ValidAddress(r.FromAddress) || !ValidDisplayName(r.FromDisplayName)) return null;
        return new(r.Id, r.Host, r.Port, security.Value, r.Username, r.ProtectedPassword, r.FromAddress, r.FromDisplayName);
    }

    static bool ValidText(string? value, int max) =>
        value is { Length: > 0 } && value.Length <= max && !value.Any(Unsafe);

    // 差出人アドレスは表示名なしのアドレスだけ（環境変数の MailSettings.Load と同じ規則）。
    internal static bool ValidAddress(string? value) =>
        ValidText(value, 254) && value!.Length >= 3 && MailAddress.TryCreate(value, out var a) && a.Address == value && a.DisplayName.Length == 0;

    // 差出人名は1〜64字・改行／制御文字／行区切りなし・空白だけは不可。符号化は MimeKit に任せる。
    internal static bool ValidDisplayName(string? value) =>
        ValidText(value, 64) && !string.IsNullOrWhiteSpace(value);

    static bool Unsafe(char c) => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}

/// <summary>業務側の「メール送信を使えるか」の判定。未登録・<see cref="DisabledEmailSender"/>・設定の無い <see cref="ConfiguredEmailSender"/> は使えない。</summary>
public static class SemMail
{
    public static bool IsAvailable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ISemEmailSender? mail) => mail switch
    {
        null or DisabledEmailSender => false,
        ConfiguredEmailSender configured => configured.IsConfigured,
        _ => true,
    };
}
