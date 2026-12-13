using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Hosting;

/// <summary>初回設定の起動判定の進み方。NotApplicable＝この判定は関与しない（既存の起動へ進む）、Rejected＝従来どおり起動を拒否、Waiting＝初期化待ちホストで生存。</summary>
public enum FirstSetupPath { NotApplicable, Rejected, Waiting }

/// <summary>初期化待ちの段階（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1）。Storage＝段階A（DB・鍵から）、Admin＝段階B（管理者から。再開を含む）。</summary>
public enum FirstSetupStage { Storage, Admin }

/// <summary>
/// 初期管理者の作成（PR④）の結果。<c>MailSent</c>＝確認メールを送った、
/// <c>MailFailed</c>＝作成したが送信に失敗（そのトークンは無効にした。再試行は再発行になる）、<c>Rejected</c>＝何も変えていない（<see cref="FirstSetupAdminResult.Reason"/> は固定語）、
/// <c>Busy</c>＝lease を他が持つ、<c>Failed</c>＝想定外（何も確定していない）。
/// </summary>
public enum FirstSetupAdminOutcome { MailSent, MailFailed, Rejected, Busy, Failed }

/// <summary>初期管理者の作成の結果。メールアドレス・表示名・利用者ID・トークンは持たない。</summary>
public sealed record FirstSetupAdminResult(FirstSetupAdminOutcome Outcome, string? Reason = null, bool Reissued = false)
{
    public override string ToString() => "FirstSetupAdminResult(redacted)";
}

/// <summary>起動判定の結果。<see cref="Reason"/>は拒否の固定語（<c>init-storage</c> の拒否語）だけで、パス・例外本文を持たない。</summary>
public sealed record FirstSetupPlan(FirstSetupPath Path, FirstSetupStage? Stage = null, string? Reason = null)
{
    public static readonly FirstSetupPlan NotApplicable = new(FirstSetupPath.NotApplicable);
    public static FirstSetupPlan Waiting(FirstSetupStage stage) => new(FirstSetupPath.Waiting, stage);
    public static FirstSetupPlan Rejected(string reason) => new(FirstSetupPath.Rejected, Reason: reason);

    /// <summary>ログの <c>stage=</c> に出す固定語。</summary>
    public string StageWord => Stage == FirstSetupStage.Storage ? "storage" : "admin";
}

/// <summary>
/// 初回設定のWeb化（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md）の PR①：起動判定（3.1）と、初期化待ちホストの lease 保持。判定は<b>作成操作を持たない</b>
/// （DB・鍵・利用者・SiteStates を作らない。作るのは段階Aで待機するための DB の親ディレクトリ〔0700〕と lease のファイルだけ。設計 3.3 の1）。
/// PR③で、検証済み限定セッションからの明示の操作に限り <see cref="CreateStorageAsync"/>（CLI と同じ初期化器）を、PR④で <see cref="CreateAdminAsync"/>（CLI と同じ
/// <see cref="PrivilegedSetupOperator"/>）を足した。<c>Initialized=1</c> にするのは従来どおり公開API の complete（UV必須のパスキー登録）だけ。
/// 明示の実認証モードの起動時だけ使う（demoでは呼ばない）。判定はどれも読み取り専用：
/// <list type="bullet">
/// <item>DBが無い：<c>init-storage --check</c> と同じ前提検査（<see cref="ProductStorageInitializer.InitializeAsync"/> の <c>checkOnly</c>）が通れば段階A、拒否なら拒否語つきで起動拒否。</item>
/// <item>DBがあり migration が最新（既存の判定を通った後）：列名を固定した読み取り専用SQL（EFのモデルを読み込まない）で、<c>Initialized=0</c>・全体管理者なし・
/// 特権アカウントなしなら段階B。待機中（<c>PendingAdminId</c>）は 3.4 の再開規則：期限切れ、または有効な確認トークンが Web 発行（<c>psw:</c>）だけ／無いなら段階B、
/// CLI・メールのリンク（<c>pst:</c>・接頭辞なし）や確認後の限定セッション（<c>pstg:</c>・接頭辞なし）が有効なら通常起動。</item>
/// <item>初期化済み（<c>Initialized=1</c>・全体管理者あり）・判定できない（表が無い・読めない・不整合）なら関与しない（初期化待ちホストは<b>決して</b>立てない）。</item>
/// </list>
/// <c>SEM_SETUP_WEB=disabled</c> なら常に関与せず、従来どおりの起動（未初期化なら <c>SEM_PRODUCT_STARTUP_REJECTED</c>）になる。
/// </summary>
public sealed class FirstSetupStartup(ProductSettings product, bool webDisabled, TimeProvider? clock = null)
{
    public const string VariableName = "SEM_SETUP_WEB";
    /// <summary><c>/health/ready</c> の 503 に出す固定語（設計 3.2 ①②）。</summary>
    public const string Pending = "setup-pending";
    /// <summary>
    /// 旧版が発行した Web 発行の確認トークン行の接頭辞（設計 3.4。今は発行しない）。この接頭辞だけが残る待機中は「再開待ち」と判定する。
    /// 公開API側（Sem.Authentication の確認処理の WebTicketPrefix）と同じ値（運用者側は公開API側の型を参照しない。一致は scripts/authentication-source-checks.py が確かめる）。
    /// </summary>
    public const string WebTicketPrefix = "psw:";
    const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public ProductSettings Product => product;
    /// <summary>初期化待ちホストのコード・限定セッションの期限に使う時計（検査は偽の時計を注入する。PR②）。</summary>
    public TimeProvider Clock => clock ?? TimeProvider.System;
    public bool WebDisabled => webDisabled;

    /// <summary>検査用：root 判定の差し替え・失敗注入（製品は実プロセスで判定し、失敗注入なし）。</summary>
    internal StorageInitHooks? InitHooks { get; set; }

    /// <summary>検査用：初期化待ちホストが lease を手放した直後（作成の直前）に呼ぶ口（割り込んだ CLI の模擬。製品は渡さない）。</summary>
    internal Func<Task>? AfterLeaseReleased { get; set; }

    /// <summary>
    /// PR③：DB・鍵の作成（設計 3.3）。呼び出し側（初期化待ちホスト）が自分の lease を<b>手放してから</b>呼ぶ。CLI の <c>init-storage --confirm</c> と同じ
    /// <see cref="ProductStorageInitializer.InitializeAsync"/>（<c>checkOnly: false</c>）で、lease の取り直し・前提検査のやり直し・作業領域・検証・鍵→DB の確定・巻き戻しはそちらが行う。
    /// 結果の固定語（拒否語・段階名・スナップショットID）は形式を確かめ、外れたら総称にする（パス・例外本文を持たない）。
    /// </summary>
    public async Task<StorageInitResult> CreateStorageAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux() || webDisabled) return new(StorageInitOutcome.Rejected, Reason: "unsupported-platform");
        if (AfterLeaseReleased is { } hook) await hook();
        var r = await ProductStorageInitializer.InitializeAsync(product, InitHooks, checkOnly: false, ct);
        return r with {
            Reason = r.Reason is null ? null : Word(r.Reason),
            Stage = r.Stage is null ? null : Word(r.Stage),
            SnapshotId = r.SnapshotId is { Length: > 0 and <= 80 } id && id.All(ch => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-') ? id : null,
        };
    }

    /// <summary>検査用：確認メールの送信器の差し替え（運用者コマンドの <see cref="HostOperatorEnvironment.MailFactory"/> と同じ。製品は渡さない＝DBの有効設定→環境変数の実送信器）。</summary>
    internal Func<ISemEmailSender, ISemEmailSender>? MailFactory { get; set; }

    /// <summary>
    /// 初期化待ちホストで作成・通常起動へ渡したか（PR④）。真なら、同じプロセスの続きの段階Bの判定（<see cref="PlanAfterMigrationAsync"/>）は関与しない
    /// （Web 発行のトークン〔<c>psw:</c>〕だけが残る待機中は、次の<b>起動</b>では再開待ちだが、渡した直後のこのプロセスでは通常起動へ進む）。
    /// </summary>
    public bool HandedOff { get; set; }

    /// <summary>
    /// 初回設定の③がSMTPパスワードを保護する器（FIRST-SETUP-MAIL-FIRST-DESIGN 4.2）。初期化待ちホスト自身の一時鍵ではなく<b>製品の鍵</b>
    /// （製品と同じアプリ名・鍵ディレクトリ・purpose。鍵は作らない）。呼ぶたびに作る（②で作った鍵をそのまま読む）。
    /// </summary>
    public IDataProtector CreateMailProtector() =>
        DataProtectionProvider.Create(new DirectoryInfo(product.Authentication.KeysDirectory),
                b => b.SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).DisableAutomaticKeyGeneration())
            .CreateProtector(ConfiguredEmailSender.ProtectionPurpose);

    /// <summary>
    /// ③（メール設定の確認）が必要な配置か（FIRST-SETUP-MAIL-FIRST-DESIGN 4.1）。飛ばせるのは、環境変数 <c>SEM_MAIL_*</c> があり、かつ DB に有効設定が無いときだけ
    /// （送信は DB の有効設定が優先されるため）。読み取り専用SQLで確かめ、読めなければ必要とみなす。
    /// </summary>
    public bool MailStepRequired()
    {
        if (product.Mail is null) return true;
        try {
            using var c = new SqliteConnection(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadOnly)); c.Open();
            return Long(c, "SELECT COUNT(*) FROM \"MailSettingsState\" WHERE \"ActiveRevisionId\" IS NOT NULL;") != 0;
        } catch (Exception e) when (e is SqliteException or InvalidOperationException or InvalidCastException or FormatException or IOException or UnauthorizedAccessException) {
            return true;
        }
    }

    /// <summary>
    /// 初期管理者（特権アカウント）の入力検証。運用者コマンド <c>setup-privileged</c> と同じ：メールは <see cref="JoinService.ValidEmail"/>、表示名は1〜60字・制御文字なし
    /// （どちらも前後の空白を除いてから）。値はどこへも出さない。
    /// </summary>
    public static bool ValidAdminInput(string email, string displayName)
    {
        email = email.Trim(); displayName = displayName.Trim();
        return JoinService.ValidEmail(email) && displayName.Length is >= 1 and <= 60 && !displayName.Any(char.IsControl);
    }

    /// <summary>
    /// PR④：初期管理者（特権アカウント）の作成（設計 3.2④・3.4・5章）。呼び出し側（初期化待ちホスト）が自分の lease を<b>手放してから</b>呼ぶ。
    /// CLI の <c>setup-privileged</c> と同じく <see cref="ProductStorage.OpenAsync"/>（lease の取得・検証・起動保全）→<see cref="PrivilegedSetupOperator"/>（1つの BEGIN IMMEDIATE）で作り、
    /// 戻る前に lease を手放す（呼び出し側が持ち直すか、通常起動へ渡す）。
    /// <list type="bullet">
    /// <item><paramref name="mail"/>（③で受信を確認した設定）があれば、発行と同じトランザクションで有効化し、確認メールはその設定で送る。</item>
    /// <item><paramref name="mail"/> が無く③が必要な配置（<see cref="MailStepRequired"/>）は <c>mail-required</c> で拒否する（何も作らない）。</item>
    /// <item>発行は通常の発行（メールのリンク）。送信はコミット後。送れなければそのトークンを無効にして <c>MailFailed</c>（次の再試行・次の起動の段階Bは再発行になる）。</item>
    /// <item>待機中（<c>PendingAdminId</c>）があれば再発行（同じ利用者行の更新・旧トークンの無効化・SecurityStamp の更新）。ただし Web 発行以外の有効なリンク・グラントがあれば
    /// <c>pending-exists</c>。初期化済み・管理者ありは <c>already-initialized</c>／<c>admin-exists</c>（起動判定に加えた二重の拒否）。</item>
    /// </list>
    /// 結果・ログ・例外にメールアドレス・表示名・トークン・パス・例外本文を出さない。
    /// </summary>
    public async Task<FirstSetupAdminResult> CreateAdminAsync(string email, string displayName, TextWriter log, CancellationToken ct = default, SetupMailActivation? mail = null)
    {
        if (!OperatingSystem.IsLinux() || webDisabled) return new(FirstSetupAdminOutcome.Rejected, "unsupported-platform");
        email = email.Trim(); displayName = displayName.Trim();
        if (!ValidAdminInput(email, displayName)) return new(FirstSetupAdminOutcome.Rejected, "invalid-input");
        email = email.ToLowerInvariant();
        try {
            if (AfterLeaseReleased is { } hook) await hook();
            if (mail is null && MailStepRequired()) return new(FirstSetupAdminOutcome.Rejected, "mail-required");
            ProductStorage storage;
            try { storage = await ProductStorage.OpenAsync(product, ct); }
            catch (InvalidOperationException) { return LeaseBusy() ? new(FirstSetupAdminOutcome.Busy, "busy") : new(FirstSetupAdminOutcome.Rejected, "storage-not-ready"); }
            using (storage) {
                PrivilegedSetupIssue issued;
                var services = new ServiceCollection();
                services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database)));
                services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
                await using (var provider = services.BuildServiceProvider()) {
                    await using var scope = provider.CreateAsyncScope();
                    var op = new PrivilegedSetupOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), Clock, new PrivilegedSetupOptions());
                    issued = await op.IssueAsync(email, displayName, false, ct, terminal: false, web: true, mail);
                    // 待機中（落ちた後の再開・期限切れ・送信失敗の後）：再発行として同じ行を更新する。Web 発行以外の有効なリンク・グラントがあれば拒否のまま。
                    if (issued.Result == PrivilegedSetupIssueResult.PendingExists) issued = await op.IssueAsync(email, displayName, true, ct, terminal: false, web: true, mail);
                }
                var reason = issued.Result switch {
                    PrivilegedSetupIssueResult.AlreadyInitialized => "already-initialized",
                    PrivilegedSetupIssueResult.AdminExists => "admin-exists",
                    PrivilegedSetupIssueResult.PendingExists => "pending-exists",
                    PrivilegedSetupIssueResult.EmailInUse => "email-in-use",
                    PrivilegedSetupIssueResult.Inconsistent or PrivilegedSetupIssueResult.NoPending or PrivilegedSetupIssueResult.TerminalLinkActive => "inconsistent-state",
                    _ => null,
                };
                if (reason is not null) return new(FirstSetupAdminOutcome.Rejected, reason);
                if (issued.Result is not (PrivilegedSetupIssueResult.Created or PrivilegedSetupIssueResult.Reissued) || issued.Token is null || issued.TicketId is null)
                    return new(FirstSetupAdminOutcome.Failed, "transaction");
                var reissued = issued.Result == PrivilegedSetupIssueResult.Reissued;
                // 送信はコミット後。リンクは設定済みOriginだけから作る（要求のHostは使わない）。本文・件名は運用者コマンドと同じ。
                var sent = false;
                try {
                    await using var mailServices = HostOperator.OperatorMailServices(product);
                    var sender = await HostOperator.OperatorMailAsync(mailServices, product, MailFactory is null ? null : new HostOperatorEnvironment(MailFactory: MailFactory), log, ct);
                    var link = product.Authentication.PublicOrigin + "/#/account/setup?token=" + issued.Token;
                    sent = await sender.SendAsync(new OutgoingEmail(SemMessageId.For("privileged-setup", issued.TicketId), email, "SEM 初期設定のご案内", HostOperator.Body(link)), ct) == EmailSendOutcome.Accepted;
                } catch (Exception e) when (e is not OperationCanceledException) { sent = false; }
                if (sent) return new(FirstSetupAdminOutcome.MailSent, Reissued: reissued);
                // 届かなかったリンクは無効にする（次の起動の判定が「有効な CLI・メールのリンク」と取り違えて通常起動へ進まないように。再試行は再発行になる）。
                await RevokeAsync(issued.TicketId, ct);
                return new(FirstSetupAdminOutcome.MailFailed, Reissued: reissued);
            }
        } catch (Exception e) when (e is not OperationCanceledException) {
            return new(FirstSetupAdminOutcome.Failed, "unexpected"); // 例外本文（メール・パス）は出さない
        }
    }

    // ProductStorage.OpenAsync が失敗したとき、lease を他が持っているか（busy）を区別する（それ以外は storage-not-ready）。
    bool LeaseBusy()
    {
        try { using var probe = StorageLease.Acquire(Path.GetDirectoryName(product.Database)!); return false; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return true; }
    }

    async Task RevokeAsync(string ticketId, CancellationToken ct)
    {
        await using var c = new SqliteConnection(ProductStorage.ConnectionString(product.Database));
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE \"EmailTickets\" SET \"Used\" = 1 WHERE \"Id\" = $id;";
        cmd.Parameters.AddWithValue("$id", ticketId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// <c>SEM_SETUP_WEB</c>（秘密でない設定値）を読む。未設定・空＝有効（QSETUP1）、<c>disabled</c>＝無効。それ以外の値は打ち間違いで有効のまま公開しないよう、
    /// 配置の誤りとして拒否する（呼び出し側が <c>SEM_PRODUCT_STARTUP_REJECTED</c>）。
    /// </summary>
    public static bool LoadDisabled(Func<string, string?> env) => env(VariableName) switch {
        null or "" => false,
        "disabled" => true,
        _ => throw new InvalidOperationException("SEM_PRODUCT_INVALID_CONFIGURATION"),
    };

    /// <summary>migration判定の前に行う判定（段階A）。DBがあれば関与しない（既存の migration 判定へ進む）。何も作らない。</summary>
    public async Task<FirstSetupPlan> PlanBeforeMigrationAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux() || webDisabled) return FirstSetupPlan.NotApplicable;
        var db = product.Database;
        if (File.Exists(db) || Directory.Exists(db)) return FirstSetupPlan.NotApplicable;
        StorageInitResult r;
        try { r = await ProductStorageInitializer.InitializeAsync(product, InitHooks, checkOnly: true, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return FirstSetupPlan.Rejected("invalid-layout"); }
        return r.Outcome == StorageInitOutcome.ReadyToInitialize ? FirstSetupPlan.Waiting(FirstSetupStage.Storage) : FirstSetupPlan.Rejected(Word(r.Reason));
    }

    /// <summary>migration判定を通った後（最新、または適用済み）に行う判定（段階B）。読み取り専用SQLだけ。</summary>
    public Task<FirstSetupPlan> PlanAfterMigrationAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux() || webDisabled || HandedOff) return Task.FromResult(FirstSetupPlan.NotApplicable);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(AdminMissing() ? FirstSetupPlan.Waiting(FirstSetupStage.Admin) : FirstSetupPlan.NotApplicable);
    }

    /// <summary>
    /// 初期化待ちホストの lease（<c>sem.runtime.lock</c>）を取る。段階Aで DB の親ディレクトリが無ければ 0700 で作る（設計 3.3 の1。前提検査は空の data と lock だけを許す）。
    /// 他が保持していれば null（busy）。保持中は運用者コマンド（<c>init-storage --confirm</c>・<c>setup-privileged</c> など）が busy／storage-not-ready になる。
    /// </summary>
    public IDisposable? TryHoldLease(FirstSetupStage stage)
    {
        var data = Path.GetDirectoryName(product.Database)!;
        try {
            if (!OperatingSystem.IsLinux()) return null;
            if (stage == FirstSetupStage.Storage && !Directory.Exists(data)) Directory.CreateDirectory(data, Dir700);
            return StorageLease.Acquire(data);
        } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return null; }
    }

    /// <summary>lease を取った後に同じ判定をやり直す（判定から lease 取得までの変化〔TOCTOU〕の吸収。設計 3.1）。何も作らない。</summary>
    public FirstSetupPlan RecheckUnderLease(FirstSetupStage stage)
    {
        if (!OperatingSystem.IsLinux() || webDisabled) return FirstSetupPlan.NotApplicable;
        if (stage == FirstSetupStage.Storage) {
            string? reason;
            try { reason = ProductStorageInitializer.PrecheckHeld(product, InitHooks); }
            catch (Exception) { reason = "invalid-layout"; }
            return reason is null ? FirstSetupPlan.Waiting(FirstSetupStage.Storage) : FirstSetupPlan.Rejected(Word(reason));
        }
        return AdminMissing() ? FirstSetupPlan.Waiting(FirstSetupStage.Admin) : FirstSetupPlan.NotApplicable;
    }

    // 拒否語は固定語だけ（念のため形式を確かめ、外れたら配置の誤りの総称にする）。
    static string Word(string? reason) =>
        reason is { Length: > 0 and <= 40 } r && r.All(ch => ch is (>= 'a' and <= 'z') or '-') ? r : "invalid-layout";

    /// <summary>
    /// 段階Bか（管理者がいない、または待機中の再開待ち）。列名を固定した読み取り専用SQLで判定する。表が無い・読めない・不整合なら偽（初期化待ちホストを立てない）。
    /// </summary>
    bool AdminMissing()
    {
        try {
            if (!File.Exists(product.Database)) return false;
            using var c = new SqliteConnection(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadOnly)); c.Open();
            if (Long(c, "SELECT COUNT(*) FROM \"AspNetUsers\" WHERE \"IsAdmin\" = 1;") != 0) return false;
            var bootstrap = Long(c, "SELECT COUNT(*) FROM \"AspNetUsers\" WHERE \"Bootstrap\" = 1;");
            bool initialized = false; string? pendingId = null; long pendingUntil = 0;
            using (var cmd = c.CreateCommand()) {
                cmd.CommandText = "SELECT \"Initialized\", \"PendingAdminId\", \"PendingUntil\" FROM \"SiteStates\" WHERE \"Id\" = 1 LIMIT 2;";
                using var r = cmd.ExecuteReader();
                var rows = 0;
                while (r.Read()) {
                    rows++;
                    initialized = r.GetInt64(0) != 0;
                    pendingId = r.IsDBNull(1) ? null : r.GetString(1);
                    pendingUntil = r.GetInt64(2);
                }
                if (rows > 1) return false;
            }
            if (initialized) return false;
            if (pendingId is null) return bootstrap == 0; // 特権アカウントだけがあって待機の印が無いのは不整合：関与しない
            var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
            if (pendingUntil <= now) return true; // 待機の期限切れ（どの経路でも）：再発行として段階B
            // 期限内：Web 発行（psw:）以外の有効な確認トークン・限定セッションがあれば、そのリンク・セッションで続けられるので通常起動。
            using var tickets = c.CreateCommand();
            tickets.CommandText = "SELECT COUNT(*) FROM \"EmailTickets\" WHERE \"UserId\" = $id AND \"Used\" = 0 AND \"Expires\" > $now AND substr(\"Id\", 1, 4) <> $web;";
            tickets.Parameters.AddWithValue("$id", pendingId);
            tickets.Parameters.AddWithValue("$now", now);
            tickets.Parameters.AddWithValue("$web", WebTicketPrefix);
            return Convert.ToInt64(tickets.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0;
        } catch (Exception e) when (e is SqliteException or InvalidOperationException or InvalidCastException or FormatException or IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    static long Long(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
