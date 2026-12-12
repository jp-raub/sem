using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>初回設定の起動判定の進み方。NotApplicable＝この判定は関与しない（既存の起動へ進む）、Rejected＝従来どおり起動を拒否、Waiting＝初期化待ちホストで生存。</summary>
public enum FirstSetupPath { NotApplicable, Rejected, Waiting }

/// <summary>初期化待ちの段階（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1）。Storage＝段階A（DB・鍵から）、Admin＝段階B（管理者から。再開を含む）。</summary>
public enum FirstSetupStage { Storage, Admin }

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
/// PR③で、検証済み限定セッションからの明示の操作に限り <see cref="CreateStorageAsync"/>（CLI と同じ初期化器）を足した。利用者・SiteStates は引き続き作らない。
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
    /// <summary>Web 発行の確認トークン行の接頭辞（設計 3.4。発行は PR④）。この接頭辞だけが残る待機中は「再開待ち」と判定する。</summary>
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
        if (!OperatingSystem.IsLinux() || webDisabled) return Task.FromResult(FirstSetupPlan.NotApplicable);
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
