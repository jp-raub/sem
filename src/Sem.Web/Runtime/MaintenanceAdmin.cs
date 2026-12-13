using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sem.Authentication;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 保留時の Web（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 4章・5.1⑤。接続の契約は docs/runtime/MIGRATION-WEB-CONNECTION.ja.md）。
/// メンテナンスホスト（<see cref="MaintenanceHost"/>）の中だけで動く、特権管理者（Bootstrap）・全体管理者（IsAdmin）向けの保留画面と実行API。
/// 認証は W2（設計 4.2）：通常の Identity パイプライン・EF のモデルを読み込まず、製品と同じ Data Protection 鍵（自動生成なし）で
/// ログインCookie（<c>__Host-SEM-Auth</c>）を検証し、利用者の Id・Enabled・EmailConfirmed・SecurityStamp・IsAdmin・Bootstrap と
/// 失効済みセッションだけを<b>列名を固定した読み取り専用SQL</b>で毎回照合する（旧schemaでも動く範囲）。HTTPS・公開Originの Host でない要求は管理者として扱わない。
/// 再認証は確認語の入力だけ（QMIG7）。実行は 202 で受け付けてバックグラウンドの単一実行器で適用コア（<see cref="MigrationWeb"/>、trigger=web）を呼ぶ。
/// 適用中は原DBが入れ替わるのでDBを読まず、実行を受け付けた管理者のセッション（同じ利用者・同じセッション）だけを通す。
/// 管理者以外（未ログイン・一般・担当管理者・停止・失効・平文HTTP）には存在を示さない：APIは 404、画面は汎用メンテナンス画面のまま。
/// ログインできなくても、起動ログの一回限りコードのセッション（MaintenanceAdmin.Code.cs）で同じ画面・APIを使える。
/// 応答は固定語・migration ID・件数・バックアップ名・UTC時刻だけで、パス・例外本文・利用者情報を出さない。ログはコードの経路の固定語の行だけ。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class MaintenanceAdmin(MigrationStartup startup, MaintenanceHost.State state, TextWriter? codeLog) : IDisposable
{
    public const string AuthCookie = "__Host-SEM-Auth";
    public const string CsrfCookie = "__Host-SEM-CSRF";
    public const string StatusRoute = "/api/maintenance/migrations";
    public const string RunsRoute = "/api/maintenance/migrations/runs";
    public const string CsrfRoute = "/api/maintenance/csrf";
    public const string ScriptRoute = "/assets/migration-view.js";
    public const int BodyLimit = 1024;
    /// <summary>流量（管理者ごと・1分）。読取はポーリング（2秒ごと）を含む。書込みは既存の管理者の書込み制限と同程度。</summary>
    public const int ReadPermit = 120, CsrfPermit = 60, WritePermit = 20;
    /// <summary>保留画面のCSP（同じ出所のスクリプト・通信だけ。外部・インラインのスクリプトなし）。</summary>
    public const string ContentSecurityPolicy = "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    static readonly Regex Hex32 = new("^[0-9a-f]{32}\\z", RegexOptions.CultureInvariant);
    static readonly Regex Hex64 = new("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly ClaimsIdentityOptions Claims = new IdentityOptions().ClaimsIdentity;

    readonly MigrationWeb web = new(startup);
    readonly ProductSettings product = startup.Product;
    readonly string ui = Path.Combine(AppContext.BaseDirectory, "ProductUI");
    readonly object gate = new();
    readonly Dictionary<string, (long Window, int Count)> counts = new(StringComparer.Ordinal);
    // このプロセスでDBと照合して管理者と確認できたログイン（利用者とセッション）。適用中はDBを読めないので、固定文を出してよい相手の判断にだけ使う。
    readonly HashSet<(string UserId, string SessionHash)> confirmed = [];
    readonly TaskCompletionSource applied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    MigrationWebAssessment? assessment;
    Run? run;
    IDisposable? lease;
    IHostApplicationLifetime? lifetime;
    Task worker = Task.CompletedTask;
    bool ready; // lease を保持して生存を始めた後だけ受け付ける（起動時の判定・自動の経路の途中では受け付けない）

    sealed class Run(string operationId, string runId, string actorId, string sessionHash, DateTimeOffset startedAt)
    {
        public string OperationId { get; } = operationId;
        public string RunId { get; } = runId;
        public string ActorId { get; } = actorId;
        public string SessionHash { get; } = sessionHash;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public string State = "queued"; // queued／running／applied／failed／held／refused／busy
        public string? Stage, Reason, Backup;
        public bool Active => State is "queued" or "running";
    }

    // Busy＝適用中で、本人は確認できるが実行者ではない（APIは Unavailable と同じ 503。画面とコードの送信だけが固定文を出す）。
    enum Access { None, Unavailable, Busy, Admin }
    sealed record Admin(string UserId, string SessionHash, bool ByCode = false);

    /// <summary>Webからの適用に成功したら完了する（メンテナンスホストを止めて同じプロセスで通常起動へ進む合図）。</summary>
    public Task Applied => applied.Task;
    /// <summary>生存を始めて（<see cref="Hold"/>）画面・APIを受け付けられる。</summary>
    public bool Ready { get { lock (gate) return ready; } }
    /// <summary>失敗後に lease を持ち直せなかった（他のプロセスが同じ配置を使い始めた）。従来どおり起動を拒否して終わる。</summary>
    public bool LeaseLost { get; private set; }

    public void AddServices(IServiceCollection services)
    {
        var settings = product.Authentication;
        // 製品と同じ鍵リング（アプリ名・保存先）。メンテナンスホストは鍵を作らない（読めなければ管理者を確かめられず、汎用画面のまま）。
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName)
            .PersistKeysToFileSystem(new DirectoryInfo(settings.KeysDirectory)).DisableAutomaticKeyGeneration();
        services.Configure<ForwardedHeadersOptions>(o => TrustedProxyList.Apply(o, settings));
        // ログインCookieの検証だけ（既定スキームにしない・発行も延長もしない）。スキーム名とCookie名は製品の Identity と同じ。
        services.AddAuthentication().AddCookie(IdentityConstants.ApplicationScheme, o => {
            o.Cookie.Name = AuthCookie; o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Lax;
            o.SlidingExpiration = false;
        });
        services.AddAntiforgery(o => {
            o.HeaderName = "X-CSRF-TOKEN"; o.Cookie.Name = CsrfCookie;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.HttpOnly = true; o.Cookie.Path = "/";
        });
    }

    public void Map(WebApplication app)
    {
        app.UseForwardedHeaders();
        app.MapGet(CsrfRoute, Guard(CsrfAsync));
        app.MapGet(StatusRoute, Guard(StatusAsync));
        app.MapPost(RunsRoute, Guard(RunAsync));
        MapCode(app);
    }

    // 応答を書き始める前の想定外（鍵・DBの読込など）は 503 maintenance（汎用と同じ形）。例外本文は出さない。
    static RequestDelegate Guard(Func<HttpContext, Task> handler) => async c => {
        try { await handler(c); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        catch (Exception) when (!c.Response.HasStarted) { c.Response.Clear(); await Maintenance(c); }
    };

    static async Task Maintenance(HttpContext c)
    {
        c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
        c.Response.Headers.CacheControl = "no-store";
        await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
    }

    static Task NotFound(HttpContext c) { c.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; }

    static async Task Code(HttpContext c, int status, string code)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(new { code });
    }

    // ---- 起動統合からの呼び出し --------------------------------------------------------------------------------------

    /// <summary>保留画面の判定を読み直す（読み取り専用。自分の lease を持つ前・手放している間に呼ぶ）。</summary>
    public async Task PrepareAsync()
    {
        MigrationWebAssessment? a = null;
        try { a = await web.AssessAsync(); } catch (Exception) { }
        lock (gate) assessment = a;
    }

    public void Hold(IDisposable held, IHostApplicationLifetime host)
    {
        lock (gate) { lease = held; lifetime = host; ready = true; }
    }

    /// <summary>停止要求のとき、実行中の適用を打ち切らずに終わるまで待つ。</summary>
    public Task DrainAsync() { lock (gate) return worker; }

    public void Dispose()
    {
        lock (gate) { lease?.Dispose(); lease = null; }
    }

    // ---- W2：管理者の確認 --------------------------------------------------------------------------------------------

    bool SameOrigin(HttpRequest r) =>
        r.IsHttps && string.Equals("https://" + r.Host.ToUriComponent(), product.Authentication.PublicOrigin, StringComparison.OrdinalIgnoreCase);

    // ログインCookie（W2）と起動ログのコードのセッション（DBを読まない）のうち、この要求で使う識別を決める。片方だけ有効ならそれ。
    // 両方有効なら、いまの判定で止められていない方（どちらも止まる・どちらも止まらないときは Cookie）。CSRF の発行・状態・実行は全てこの選び方を通る。
    async Task<(Access, Admin?)> CheckAsync(HttpContext c)
    {
        var cookie = await CheckCookieAsync(c);
        var cookieUser = c.User;
        var (codeAccess, code) = CheckCode(c); // 通ると c.User をコードのセッションの識別にする
        if (codeAccess != Access.Admin) return cookie;
        var admin = cookie.Item1 == Access.Admin ? cookie.Item2 : null;
        var s = admin is null ? null : web.Status();
        lock (gate) {
            if (state.Status == MigrationStartup.Applying) {
                // 適用中は、実行を受け付けた本人だけを通す（どちらの識別でも）。
                if (IsRunner(code!.UserId, code.SessionHash)) return (Access.Admin, code);
                if (admin is null || !IsRunner(admin.UserId, admin.SessionHash)) return (Access.Busy, null);
            } else if (admin is null || Blocked(assessment, s, state.Status, admin.ByCode) is not null && Blocked(assessment, s, state.Status, code!.ByCode) is null) {
                return (Access.Admin, code);
            }
        }
        c.User = cookieUser;
        return cookie;
    }

    // 実行を受け付けた本人か（gate の中で呼ぶ）。成功の直後は、ホストが止まるまでの間も本人には結果（applied）を読ませる。
    bool IsRunner(string actorId, string sessionHash) =>
        run is { } r && (r.Active || r.State == "applied") && r.ActorId == actorId && r.SessionHash == sessionHash;

    async Task<(Access, Admin?)> CheckCookieAsync(HttpContext c)
    {
        if (!SameOrigin(c.Request) || !c.Request.Cookies.Keys.Any(k => k.StartsWith(AuthCookie, StringComparison.Ordinal))) return (Access.None, null);
        AuthenticateResult result;
        try { result = await c.AuthenticateAsync(IdentityConstants.ApplicationScheme); }
        catch (Exception) { return (Access.None, null); } // 鍵リングを読めない等：管理者を確かめられない
        if (!result.Succeeded || result.Principal is not { } principal) return (Access.None, null);
        var id = AuthenticationSession.SingleClaim(principal, Claims.UserIdClaimType);
        var stamp = AuthenticationSession.SingleClaim(principal, Claims.SecurityStampClaimType);
        var session = AuthenticationSession.SingleClaim(principal, AuthenticationSession.SessionClaim);
        if (id is null || stamp is null || session is null || id.Length > 450) return (Access.None, null);
        var hash = AuthenticationSession.Hash(session);
        lock (gate) {
            // 適用中は原DBが退避・入れ替えされるので読まない。実行を受け付けた管理者の同じセッションだけを通す（受付時にDBで確認済み）。
            if (state.Status == MigrationStartup.Applying) {
                if (IsRunner(id, hash)) { c.User = principal; return (Access.Admin, new(id, hash)); }
                return (confirmed.Contains((id, hash)) ? Access.Busy : Access.Unavailable, null);
            }
        }
        try {
            using var db = new SqliteConnection(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadOnly));
            await db.OpenAsync(c.RequestAborted);
            bool ok;
            using (var cmd = db.CreateCommand()) {
                cmd.CommandText = "SELECT \"Enabled\", \"EmailConfirmed\", \"SecurityStamp\", \"IsAdmin\", \"Bootstrap\" FROM \"AspNetUsers\" WHERE \"Id\" = $id LIMIT 2;";
                cmd.Parameters.AddWithValue("$id", id);
                using var row = await cmd.ExecuteReaderAsync(c.RequestAborted);
                if (!await row.ReadAsync(c.RequestAborted)) return (Access.None, null);
                ok = row.GetBoolean(0) && row.GetBoolean(1) && !row.IsDBNull(2) && row.GetString(2) == stamp && (row.GetBoolean(3) || row.GetBoolean(4));
                if (await row.ReadAsync(c.RequestAborted)) return (Access.None, null);
            }
            if (!ok) return (Access.None, null);
            using (var cmd = db.CreateCommand()) {
                cmd.CommandText = "SELECT COUNT(*) FROM \"RevokedAuthSessions\" WHERE \"TokenHash\" = $hash;";
                cmd.Parameters.AddWithValue("$hash", hash);
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync(c.RequestAborted)) != 0) return (Access.None, null);
            }
        } catch (SqliteException) { return (Access.Unavailable, null); }
        c.User = principal;
        lock (gate) confirmed.Add((id, hash));
        return (Access.Admin, new(id, hash));
    }

    bool Allow(string key, int permit)
    {
        var window = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() / 60;
        lock (gate) {
            if (counts.Count > 1024) counts.Clear();
            var current = counts.TryGetValue(key, out var v) && v.Window == window ? v.Count : 0;
            if (current >= permit) return false;
            counts[key] = (window, current + 1);
            return true;
        }
    }

    // 管理者か（API用）。管理者以外は 404、DBを読めない（適用中・入れ替え中）は 503 maintenance。応答を書いたら null。
    async Task<Admin?> AdminOrRejectAsync(HttpContext c, string kind, int permit)
    {
        var (access, admin) = await CheckAsync(c);
        if (access == Access.None) { await NotFound(c); return null; }
        if (access is Access.Unavailable or Access.Busy) { await Maintenance(c); return null; }
        if (!Allow(kind + ":" + admin!.UserId, permit)) { await Code(c, StatusCodes.Status429TooManyRequests, "throttled"); return null; }
        return admin;
    }

    // ---- 画面 --------------------------------------------------------------------------------------------------------

    // 適用中に、本人は確認できるが実行者ではない人へ返す固定の画面（汎用画面の文だけを差し替える。scriptなし）。
    static readonly string BusyPage = MaintenanceHost.Page.Replace("しばらくお待ちください。時間をおいて再読み込みしてください。", "別の操作を処理中です。時間をおいて再読み込みしてください。", StringComparison.Ordinal);

    /// <summary>管理者なら保留画面（HTML）またはそのスクリプト（保留画面内のコードの入力欄の分も）を返して真。管理者以外・ファイルが無いときは偽。</summary>
    public async Task<bool> TryScreenAsync(HttpContext c)
    {
        var access = (await CheckAsync(c)).Item1;
        var path = c.Request.Path;
        if (access == Access.Busy && !path.Equals(CodeScriptRoute, StringComparison.Ordinal)) {
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
            c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync(BusyPage);
            return true;
        }
        if (access != Access.Admin) return false;
        return await SendScreenAsync(c, path.Equals(ScriptRoute, StringComparison.Ordinal) ? "migration-view.js"
            : path.Equals(CodeScriptRoute, StringComparison.Ordinal) ? "maintenance-view.js" : "migration-view.html");
    }

    // ProductUI の画面（503）またはスクリプト（200）を返す。ファイルが無ければ偽。
    async Task<bool> SendScreenAsync(HttpContext c, string name)
    {
        var file = Path.Combine(ui, name);
        if (!File.Exists(file)) return false;
        c.Response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        if (name.EndsWith(".js", StringComparison.Ordinal)) {
            c.Response.StatusCode = StatusCodes.Status200OK;
            c.Response.ContentType = "text/javascript; charset=utf-8";
        } else {
            // 画面もメンテナンス中（503）。保留の詳細はスクリプトが管理者用APIから読む。
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
            c.Response.ContentType = "text/html; charset=utf-8";
        }
        await c.Response.SendFileAsync(file);
        return true;
    }

    // ---- API ---------------------------------------------------------------------------------------------------------

    async Task CsrfAsync(HttpContext c)
    {
        if (await AdminOrRejectAsync(c, "csrf", CsrfPermit) is null) return;
        if (c.Request.QueryString.HasValue) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
        var tokens = c.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(c);
        await c.Response.WriteAsJsonAsync(new { token = tokens.RequestToken });
    }

    async Task StatusAsync(HttpContext c)
    {
        if (await AdminOrRejectAsync(c, "read", ReadPermit) is not { } admin) return;
        if (c.Request.QueryString.HasValue || c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
        await c.Response.WriteAsJsonAsync(Body(admin));
    }

    static string Phase(string status) => status switch {
        MigrationStartup.Applying => "applying", MigrationStartup.Failed => "failed", MigrationStartup.Refused => "refused", _ => "held",
    };

    /// <summary>確認語（QMIG7：未適用件数と「適用する」）。</summary>
    public static string ConfirmWord(int pending) => pending.ToString(System.Globalization.CultureInfo.InvariantCulture) + "件を適用する";

    // Web から実行できない理由（固定語）。null なら実行できる（適用中・実行中は別に判定する）。
    string? Blocked(MigrationWebAssessment? a, MigrationStatusSummary? s, string status, bool byCode)
    {
        if (!ready) return "unavailable";
        if (status == MigrationStartup.Refused || a?.Decision == "refused") return "refused";
        if (a is null) return "unavailable";
        if (a.Decision is not ("held" or "auto")) return a.Decision == "busy" ? "busy" : "state";
        if (a.Decision == "held" && !MigrationWeb.Overridable(a.Reason)) return "precondition"; // backup-not-configured など（QMIG10）：CLIも含め環境の用意が先
        // コードのセッションでは、中断と台帳の不一致は CLI だけ（docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md 4.2）。状態を読めない・作業領域の残りは、中断した適用を隠しうるので同じ扱い。
        if (byCode && a.Reason is "interrupted" or "ledger-mismatch" or "status-unreadable" or "staging-present") return "cli-only";
        // 認証に使う表・列へ触れる未適用分は、W2（ログインCookie）では確かめられないので CLI だけ。コードのセッションはDBを読まないので、台帳が一致していれば実行できる。
        if (!a.AuthSafe && !(byCode && a.LedgerMatched)) return "auth-unsafe";
        if ((s?.Attempts ?? 0) > MigrationWeb.AttemptLimit) return "attempts"; // QMIG8：失敗後のWeb再実行は2回まで
        return null;
    }

    object Body(Admin admin)
    {
        var s = web.Status();
        lock (gate) {
            var status = state.Status;
            var a = assessment;
            var blocked = Blocked(a, s, status, admin.ByCode);
            var active = run is { Active: true };
            var now = TimeProvider.System.GetUtcNow();
            // 管理者のログインだけでは越えられず、起動ログのコードなら越えられる（画面がコードの入力欄を出す）。
            var codeEntry = codeStarted && !admin.ByCode && blocked is not null && Blocked(a, s, status, byCode: true) is null;
            return new {
                state = Phase(status),
                reason = a?.Reason,
                pending = (a?.Pending ?? []).Select(p => new { id = p.Id, @class = p.Class }).ToArray(),
                pendingDigest = a?.PendingDigest,
                confirmWord = a is null ? null : ConfirmWord(a.Pending.Count),
                runnable = blocked is null && !active && status is MigrationStartup.Held or MigrationStartup.Failed,
                blocked,
                codeEntry,
                attempts = s?.Attempts ?? 0,
                attemptLimit = MigrationWeb.AttemptLimit,
                last = s is null ? null : new { state = s.State, stage = s.Stage, trigger = s.Trigger, backup = s.Backup, finishedAt = s.FinishedAt, rollback = s.Rollback },
                run = run is not { } r ? null : new {
                    runId = r.RunId, state = r.State,
                    stage = r.Active ? (s?.RunId == r.RunId && s.State == "applying" ? s.Stage : null) : r.Stage,
                    reason = r.Reason, backup = r.Backup ?? (s?.RunId == r.RunId ? s.Backup : null),
                    startedAt = r.StartedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                    elapsedSeconds = (long)Math.Max(0, (now - r.StartedAt).TotalSeconds),
                },
            };
        }
    }

    // POST /api/maintenance/migrations/runs：{operationId, pendingDigest, confirm}。
    // 検査の順：本文上限・Content-Type・圧縮拒否・Origin完全一致（403）→管理者（以外は404）→流量→X-CSRF-TOKEN＋Antiforgery（400）→厳格JSON（400）
    // →同じ operationId の再送（200）→実行中（409 busy）→状態（409 state／attempts／blocked）→未適用一覧のずれ（409 stale）→確認語（400 confirm）→受付（202）。
    // 管理者の確認を CSRF より先にするのは、管理者以外へ CSRF の有無にかかわらず同じ 404 を返す（存在を示さない）ため。
    async Task RunAsync(HttpContext c)
    {
        if (c.Request.ContentLength is long length && length > BodyLimit) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return; }
        if (!JsonContentType(c.Request.ContentType)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return; }
        var encoding = c.Request.Headers.ContentEncoding;
        if (encoding.Count > 1 || encoding.Count == 1 && !string.Equals(encoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return; }
        if (!string.Equals(c.Request.Headers.Origin.ToString(), product.Authentication.PublicOrigin, StringComparison.Ordinal)) { await Code(c, StatusCodes.Status403Forbidden, "origin"); return; }
        if (await AdminOrRejectAsync(c, "write", WritePermit) is not { } admin) return;
        if (c.Request.QueryString.HasValue) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
        if (!c.Request.Headers.TryGetValue("X-CSRF-TOKEN", out var csrf) || csrf.Count != 1 || string.IsNullOrWhiteSpace(csrf[0])) { await Code(c, StatusCodes.Status400BadRequest, "csrf"); return; }
        var size = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = BodyLimit;
        try { await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c); }
        catch (AntiforgeryValidationException) { await Code(c, StatusCodes.Status400BadRequest, "csrf"); return; }

        string operationId, digest, confirm;
        try {
            var body = await ReadBodyAsync(c.Request, c.RequestAborted);
            if (body is null) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return; }
            using var doc = JsonDocument.Parse(StrictUtf8.GetString(body), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 2 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            var props = root.EnumerateObject().ToArray();
            if (props.Length != 3 || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 3 || props.Any(p => p.Value.ValueKind != JsonValueKind.String)) throw new JsonException();
            var values = props.ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
            if (!values.TryGetValue("operationId", out operationId!) || !values.TryGetValue("pendingDigest", out digest!) || !values.TryGetValue("confirm", out var typed)) throw new JsonException();
            confirm = typed.Trim().Normalize(NormalizationForm.FormKC);
            if (!Hex32.IsMatch(operationId) || !Hex64.IsMatch(digest) || confirm.Length is < 1 or > 32 || confirm.Any(char.IsControl)) throw new JsonException();
        } catch (Exception e) when (e is JsonException or DecoderFallbackException or ArgumentException) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return; }

        var s = web.Status();
        int status; object response;
        lock (gate) {
            (status, response) = Accept(admin, operationId, digest, confirm, s);
        }
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(response);
    }

    (int, object) Accept(Admin admin, string operationId, string digest, string confirm, MigrationStatusSummary? s)
    {
        // 同じ operationId の再送：最初の受付と同じ runId と今の状態（二重に実行しない）。再起動後は状態ファイルの記録で答える。
        if (run is { } same && same.OperationId == operationId) return (StatusCodes.Status200OK, new { runId = same.RunId, state = same.State });
        if (s?.OperationId == operationId && s.RunId is not null) return (StatusCodes.Status200OK, new { runId = s.RunId, state = s.State == "applying" ? "running" : s.State ?? "unknown" });
        if (run is { Active: true } || state.Status == MigrationStartup.Applying) return (StatusCodes.Status409Conflict, new { code = "busy" });
        var blocked = Blocked(assessment, s, state.Status, admin.ByCode);
        if (blocked is not null) return (StatusCodes.Status409Conflict, new { code = blocked switch { "refused" or "state" => "state", "attempts" => "attempts", "busy" => "busy", _ => "blocked" } });
        if (state.Status is not (MigrationStartup.Held or MigrationStartup.Failed)) return (StatusCodes.Status409Conflict, new { code = "state" });
        var a = assessment!;
        if (!string.Equals(digest, a.PendingDigest, StringComparison.Ordinal)) return (StatusCodes.Status409Conflict, new { code = "stale" });
        if (!string.Equals(confirm, ConfirmWord(a.Pending.Count), StringComparison.Ordinal)) return (StatusCodes.Status400BadRequest, new { code = "confirm" });
        var accepted = new Run(operationId, Guid.NewGuid().ToString("N"), admin.UserId, admin.SessionHash, TimeProvider.System.GetUtcNow());
        run = accepted;
        state.Status = MigrationStartup.Applying;
        worker = Task.Run(() => ExecuteAsync(accepted));
        return (StatusCodes.Status202Accepted, new { runId = accepted.RunId, state = accepted.State });
    }

    // バックグラウンドの単一実行器。lease を手放して適用コア（trigger=web）を呼び、成功なら通常起動へ、失敗なら判定を読み直して lease を持ち直す。
    async Task ExecuteAsync(Run r)
    {
        lock (gate) { lease?.Dispose(); lease = null; r.State = "running"; }
        MigrationResult result;
        try { result = await web.RunAsync(r.ActorId, r.OperationId, r.RunId); }
        catch (Exception) { result = new("failed", null, "precheck"); }
        if (result.State is "applied" or "partial" or "up-to-date") {
            lock (gate) { r.State = "applied"; r.Backup = result.Backup; }
            // 進捗のポーリングが「適用しました」を読めるよう少し待ってから止める（止めた後の読取は通常ホストが答える）。
            try { await Task.Delay(TimeSpan.FromSeconds(1.5)); } catch (Exception) { }
            applied.TrySetResult();
            return;
        }
        await PrepareAsync();
        var held = startup.TryHoldLease();
        IHostApplicationLifetime? host;
        lock (gate) {
            r.State = result.State is "failed" or "held" or "refused" or "busy" ? result.State : "failed";
            r.Stage = result.Stage; r.Reason = result.Reason; r.Backup = result.Backup;
            state.Status = result.State switch { "failed" => MigrationStartup.Failed, "refused" => MigrationStartup.Refused, _ => MigrationStartup.Held };
            lease = held; host = lifetime;
            if (held is null) LeaseLost = true;
        }
        // 他のプロセスが同じ配置を使い始めた：生存を続けず、従来どおり起動拒否として終わる。
        if (held is null) host?.StopApplication();
    }

    static bool JsonContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var media) || !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var parameters = media.Parameters.ToArray();
        return parameters.Length == 0 || parameters.Length == 1 && string.Equals(parameters[0].Name, "charset", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parameters[0].Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[1024];
        while (true) {
            var read = await request.Body.ReadAsync(buffer, ct);
            if (read == 0) break;
            output.Write(buffer, 0, read);
            if (output.Length > BodyLimit) return null;
        }
        var bytes = output.ToArray();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) throw new JsonException();
        return bytes;
    }
}
