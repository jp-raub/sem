using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Authentication;

public enum BoundReauthStatus { Ok, Rejected, Throttled }

/// <summary>
/// 対象に束縛するパスキー再認証の調整値（EVENT-ROLLBACK-EXECUTE-DESIGN 3.4）。他フローの調整値（<see cref="MailSettingsOptions"/> など）とは共有しない。
/// </summary>
public sealed class BoundActionReauthenticationOptions
{
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>利用者ごと・用途を問わず、未使用で有効な challenge の上限。</summary>
    public int MaxOutstandingChallenges { get; set; } = 5;
}

/// <summary>
/// 用途・操作者（セッション）・対象に束縛した、一度きり・短時間のパスキー再認証（EVENT-ROLLBACK-EXECUTE-DESIGN 3章、T57 PR③a）。
/// options の challenge を使い切りトークンとして扱い、<c>EmailTickets</c>（接頭辞 <c>arq:</c>）へ<b>束縛ハッシュだけ</b>を保存する（平文の challenge は保存しない）。
/// 消費は <c>Used=0→1</c> の条件付きUPDATEが1行のときだけ続行し、その後 <see cref="IPasskeyReauthentication.VerifyAsync"/>（標準Identity。UV必須）で署名等を検証、
/// <c>Succeeded &amp;&amp; UserVerified &amp;&amp; UserId == 操作者</c> のときだけ成功にする。どこで外れても理由は区別しない（false）。
/// セッションは発行しない。管理権限の判定は呼び出し側が行う（発行はトランザクション内の確認を <c>authorizeInTransaction</c> で渡す）。
/// credential・challenge・束縛・ハッシュはログ・例外・応答へ出さない（このクラスはログを書かない）。
/// </summary>
public sealed class BoundActionReauthentication(ApplicationDbContext db, IPasskeyReauthentication reauthentication, TimeProvider clock, IOptions<BoundActionReauthenticationOptions> options)
{
    /// <summary>受け付ける用途は <see cref="EventRollbackPurpose"/>・<see cref="MailTemplatePurpose"/>・<see cref="ServiceRestorePurpose"/> だけ。</summary>
    public const string EventRollbackPurpose = "event-rollback";
    /// <summary>リンクつき認証メールの文面の保存（T30 ⑤ 段階B-2）。束縛は種類・版・操作番号・文面のハッシュ。</summary>
    public const string MailTemplatePurpose = "mail-template";
    /// <summary>サービス全体の復旧の予約（docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）。束縛は復旧元の名前と、そのコピーの検証ファイルのSHA-256。</summary>
    public const string ServiceRestorePurpose = "service-restore";
    const string TicketPrefix = "arq:";

    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    BoundActionReauthenticationOptions Options => options.Value;

    static void RequirePurpose(string purpose)
    {
        if (purpose is not (EventRollbackPurpose or MailTemplatePurpose or ServiceRestorePurpose)) throw new ArgumentException("purpose", nameof(purpose));
    }

    // 区切り文字の衝突を避けるため、JSON配列で直列化してからハッシュする（束縛はイベントIDなど任意文字列を含む）。
    static string BoundHash(string purpose, string sessionHash, string binding, string challenge) =>
        AuthenticationSession.Hash("bound-reauth:" + JsonSerializer.Serialize(new[] { purpose, sessionHash, binding, challenge }));

    /// <summary>
    /// 本人の鍵だけを許可したUV必須のoptionsを発行し、challenge を束縛ハッシュとして保存する（一回限り・既定5分）。
    /// 本人が有効・メール確認済み・stamp一致であることを確かめる。<paramref name="authorizeInTransaction"/> は書込みトランザクション内で呼ばれ、falseなら Rejected（何も保存しない）。
    /// BEGIN IMMEDIATE の中で、この利用者の <c>arq:</c> の期限切れ・使用済みを削除→未使用の件数が上限なら Throttled→追加。
    /// </summary>
    public async Task<(BoundReauthStatus Status, string? OptionsJson, DateTimeOffset ExpiresAt)> IssueAsync(
        AccountPasskeySession s, string purpose, string binding, CancellationToken ct, Func<CancellationToken, Task<bool>>? authorizeInTransaction = null)
    {
        RequirePurpose(purpose);
        if (!await OwnerValidAsync(s, ct)) return (BoundReauthStatus.Rejected, null, default);
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(user);
        var hash = BoundHash(purpose, s.SessionHash, binding, AccountPasskeyService.ChallengeOf(optionsJson));

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            var now = Now;
            if (!await OwnerValidAsync(s, ct) || authorizeInTransaction is not null && !await authorizeInTransaction(ct))
            {
                await transaction.RollbackAsync(ct);
                return (BoundReauthStatus.Rejected, null, default);
            }
            await db.EmailTickets.Where(t => t.UserId == s.UserId && t.Id.StartsWith(TicketPrefix) && (t.Expires <= now || t.Used)).ExecuteDeleteAsync(ct);
            if (await db.EmailTickets.CountAsync(t => t.UserId == s.UserId && t.Id.StartsWith(TicketPrefix), ct) >= Options.MaxOutstandingChallenges)
            {
                await transaction.CommitAsync(ct); // 掃除だけを確定する
                return (BoundReauthStatus.Throttled, null, default);
            }
            var expires = now + (long)Options.ChallengeLifetime.TotalSeconds;
            db.EmailTickets.Add(new EmailTicket { Id = TicketPrefix + Guid.NewGuid().ToString("N"), UserId = s.UserId, Hash = hash, Expires = expires });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (BoundReauthStatus.Ok, optionsJson, DateTimeOffset.FromUnixTimeSeconds(expires));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// credential から challenge を読む→束縛ハッシュ一致・未使用・期限内・本人の行を条件付きUPDATEで Used=1（1行のときだけ続行）→標準Identityで検証
    /// →<c>Succeeded &amp;&amp; UserVerified &amp;&amp; UserId == 操作者</c>。どこで外れても false（理由は区別しない。失敗の回数は呼び出し側が数える）。
    /// 標準Identityの検証は成功時に署名カウンターをDBへ書くため、呼び出し側は別接続のトランザクションを開く前に呼ぶこと。
    /// </summary>
    public async Task<bool> ConsumeAsync(AccountPasskeySession s, string purpose, string binding, string credential, CancellationToken ct)
    {
        RequirePurpose(purpose);
        if (!AccountPasskeyService.TryReadChallenge(credential, out var challenge)) return false;
        var now = Now; var hash = BoundHash(purpose, s.SessionHash, binding, challenge);
        var consumed = await db.EmailTickets.Where(t => t.Hash == hash && t.UserId == s.UserId && t.Id.StartsWith(TicketPrefix) && !t.Used && t.Expires > now)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
        if (consumed != 1) return false;
        PasskeyReauthenticationResult verified;
        try { verified = await reauthentication.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException) { return false; }
        return verified.Succeeded && verified.UserVerified && verified.UserId == s.UserId;
    }

    Task<bool> OwnerValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct);
}
