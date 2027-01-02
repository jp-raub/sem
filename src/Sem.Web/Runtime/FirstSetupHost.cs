using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 初期化待ちホスト（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1・3.2・4章・8章）。明示の実認証モードで、配置が未初期化
/// （段階A：DBなしで配置が空／段階B：DBはあるが管理者なし）のときだけ立てる最小のWebホスト。メンテナンスホスト（<see cref="MaintenanceHost"/>）と同じく
/// 通常のサービス登録（認証・業務API・ワーカー）をせず、待機中は lease を保持する（運用者コマンドは busy）。
/// PR①＝骨組み、PR②＝一回限りのコード（<see cref="FirstSetupGate"/>）と検証済み限定セッション、PR③＝DB・鍵の作成（<see cref="FirstSetupStorage"/>）、
/// <b>PR④＝初期管理者の作成と、同じプロセスでの通常起動への移行</b>。専用画面（PR⑤）は <c>ProductUI/first-setup.html</c>・<c>first-setup-view.js</c> を公開Originの HTTPS にだけ配る。
/// <list type="bullet">
/// <item><c>GET /api/first-setup/state</c>：<c>{"stage":…}</c>。セッション前は <c>code</c>、他のブラウザーが保持中は <c>busy-elsewhere</c>、
/// この要求のセッションが有効なら段階語（<c>storage</c>、段階B は <c>mail</c>／<c>mail-sent-verify</c>／<c>admin</c>）＝限定セッションの有無。</item>
/// <item><c>GET /api/first-setup/csrf</c>：セッション必須。<c>{"token":…}</c>（セッションに束縛した Antiforgery）。</item>
/// <item><c>POST /api/first-setup/code</c>：<c>{"code":…}</c>。成功 204＋Cookie、失敗 400 <c>invalid-code</c>、429 <c>rate-limited</c>。</item>
/// <item><c>POST /api/first-setup/code/renew</c>：<c>{}</c>。常に 202（発行したか・抑止したかを区別しない）。</item>
/// <item><c>POST /api/first-setup/storage</c>：セッション必須（<see cref="SessionPost"/>）。<c>{"operationId":"&lt;32桁の16進&gt;"}</c>。段階Aだけ。
/// 成功 200 <c>{"stage":…}</c>（段階Bの段階語。上の <c>state</c> と同じ）、確定前の失敗 500 <c>{"stage":"failed","step":…,"retryLeft":n}</c>、停止 500 <c>{"stage":"stopped"}</c>、
/// 409 <c>busy</c>（作成中・CLIが実行中）／<c>state</c>（段階Aでない）／拒否語（<c>database-present</c> など。この場合は初期化待ちを終えて次の起動判定へ進む）。</item>
/// <item><c>POST /api/first-setup/admin</c>：セッション必須。<c>{"operationId":…,"email":…,"displayName":…,"serviceName":…}</c>。段階Bだけ。サービス名は共通設定と同じ規則で、外れたら 400 <c>invalid-input</c>＋<c>field</c>。作成と同じトランザクションで保存する。③が必要な配置で未確認なら 409 <c>mail-required</c>。
/// 成功は 200 <c>{"stage":"mail-sent","mail":"sent"}</c>で、応答を返し終えたらこのホストを止めて同じプロセスで通常起動へ移る（<c>SEM_SETUP_DONE</c>）。400 <c>invalid-input</c>（形式・長さ）、502 <c>mail-failed</c>（作成したが送れない。
/// そのリンクは無効にし、再試行は再発行）、409 <c>busy</c>／<c>state</c>／拒否語（<c>pending-exists</c>・<c>email-in-use</c>・<c>already-initialized</c>・<c>admin-exists</c> など）、500 <c>failed</c>。</item>
/// <item><c>POST /api/first-setup/mail</c>（本文上限 8KiB）・<c>POST /api/first-setup/mail/verify</c>：セッション必須。③のメール設定の保存・確認メールの送信と受信確認
/// （docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md 4章。<see cref="FirstSetupMail"/>）。③が必要なのは、環境変数 <c>SEM_MAIL_*</c> が無いか DB に有効設定がある配置。段階Bだけ（それ以外は 409 <c>state</c>、作成中は <c>busy</c>）。
/// 200 <c>{"stage":"mail-sent-verify"|"mail","result":"&lt;結果コード&gt;"}</c>／確認は 200 <c>{"stage":"admin"}</c>・400 <c>verification</c>。400 <c>invalid-input</c>＋<c>field</c>、429 <c>rate-limited</c>（1分以内）／<c>send-limit</c>（1プロセス10回を使い切った）。</item>
/// </list>
/// これらは HTTPS かつ Host が公開Originの要求だけ（直接の <c>http://…:8080</c> には存在を示さず 404）。POST は本文上限（1KiB）・JSON限定・圧縮拒否→
/// Origin完全一致（403）→厳格JSON の順に検査する（設計 4.6）。作成中の <c>/health/ready</c> は <c>setup-applying</c>、停止状態は <c>setup-failed</c>。セッションの Cookie（<c>__Host-SEM-FirstSetup</c>）と Antiforgery は、鍵がまだ無いので
/// <b>プロセス内の一時鍵</b>（ディスクへ書かない Data Protection）で保護する。<c>/health/ready</c> は 503 <c>{"status":"setup-pending"}</c>、
/// それ以外の <c>/api/**</c>・他メソッドは 503 <c>{"reason":"maintenance"}</c>、画面は <c>first-setup.html</c>（503・Retry-After）とそのscript（200）。ファイルが無い・平文HTTPでは汎用の固定文1枚。
/// 初期化済みの配置ではこのホストを立てないので、<c>/api/first-setup/*</c> は存在しない。拒否は <c>SEM_SETUP_UNAVAILABLE reason=&lt;語&gt;</c> を1行加えて従来どおり
/// <c>SEM_PRODUCT_STARTUP_REJECTED</c>。製品の Program.cs と合成の検査（tests/Sem.Hosting.Checks の FirstSetupChecks.cs・FirstSetupCodeChecks.cs）が同じソースを使う。
/// </summary>
internal static class FirstSetupHost
{
    public const string StateRoute = "/api/first-setup/state";
    public const string CsrfRoute = "/api/first-setup/csrf";
    public const string CodeRoute = "/api/first-setup/code";
    public const string RenewRoute = "/api/first-setup/code/renew";
    public const string StorageRoute = "/api/first-setup/storage";
    public const string AdminRoute = "/api/first-setup/admin";
    public const string MailRoute = "/api/first-setup/mail";
    public const string MailVerifyRoute = "/api/first-setup/mail/verify";
    public const int MailBodyLimit = 8 * 1024;
    public const string SessionCookie = "__Host-SEM-FirstSetup";
    public const string CsrfCookie = "__Host-SEM-FirstSetup-CSRF";
    public const int BodyLimit = 1024;
    public const string ScriptRoute = "/assets/first-setup-view.js";
    /// <summary>画面（PR⑤）のCSP（設計 4.6）。保留画面（<see cref="MaintenanceHost.ContentSecurityPolicy"/>）に同一オリジンのscriptと通信だけを足す。</summary>
    public const string ScreenContentSecurityPolicy = "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    static readonly string UiDirectory = Path.Combine(AppContext.BaseDirectory, "ProductUI");
    const string BindingItem = "sem-first-setup-binding";
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly Regex Hex32 = new("\\A[0-9a-f]{32}\\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 判定（<paramref name="plan"/>）から初期化待ちホストの生存までを行う。戻り値が真なら次の起動処理へ進む（この判定が関与しない）。
    /// 偽なら終わる：起動を拒否した（<c>SEM_PRODUCT_STARTUP_REJECTED</c>・終了コード1）か、初期化待ちホストが停止要求で止まった（終了コード0）。
    /// </summary>
    /// <param name="stop">検査用：in-process の検査がホストを止める口（製品は渡さない。停止要求は SIGTERM など通常の経路）。</param>
    /// <param name="routes">検査用：セッション必須の POST の境界（<see cref="SessionPost"/>）を使う経路を足す口（製品は渡さない。PR③④の作成操作も同じ境界を使う）。</param>
    /// <param name="mailProbe">検査用：③の試し送信の差し込み口（偽SMTP。製品は渡さない）。</param>
    public static async Task<bool> RunStartupAsync(string[] args, FirstSetupStartup startup, Func<Task<FirstSetupPlan>> plan, Func<string?, object> version, TextWriter error,
        CancellationToken stop = default, Action<WebApplication, SessionPost>? routes = null, SetupMailProbeHooks? mailProbe = null)
    {
        FirstSetupPlan first;
        try { first = await plan(); }
        catch (Exception e) when (e is not OperationCanceledException) { return Reject(error, null); }
        if (first.Path == FirstSetupPath.NotApplicable) return true;
        if (first.Path == FirstSetupPath.Rejected) return Reject(error, first.Reason);

        var stage = first.Stage!.Value;
        var lease = startup.TryHoldLease(stage);
        if (lease is null) return Reject(error, "busy");
        WebApplication? app = null;
        FirstSetupStorage? storage = null;
        FirstSetupMail? mail = null;
        try {
            // lease を取った後に同じ判定をやり直す（TOCTOU）。初期化済みになっていれば lease を手放して既存の起動へ進む。
            var again = startup.RecheckUnderLease(stage);
            if (again.Path == FirstSetupPath.NotApplicable) { lease.Dispose(); lease = null; return true; }
            if (again.Path == FirstSetupPath.Rejected) return Reject(error, again.Reason);
            var gate = new FirstSetupGate(startup.Clock, error);
            // ③のメール設定はメモリだけに持つ。限定セッションが終われば捨てる。
            mail = new FirstSetupMail(startup, error, mailProbe);
            gate.SessionEnded = mail.Clear;
            // lease は作成操作（PR③）へ渡す：作成の間だけ手放し、終わったら持ち直す（設計 3.3）。
            storage = new FirstSetupStorage(startup, again.Stage!.Value, lease, error, mail); lease = null;
            try { app = Build(args, startup.Product, version, gate, storage, mail, routes); await app.StartAsync(); }
            catch (Exception) { return Reject(error, null); }
            error.WriteLine("SEM_SETUP_WAITING stage=" + again.StageWord);
            gate.Start(); // SEM_SETUP_CODE（コードを含む唯一の行）
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            using var stopping = stop.Register(lifetime.StopApplication);
            // 停止要求まで lease を持ったまま待つ（再起動の繰り返しにしない。QSETUP10）。
            var shutdown = app.WaitForShutdownAsync();
            if (await Task.WhenAny(shutdown, storage.Finished) != storage.Finished) return false;
            // 作成の結果で初期化待ちを終えた：このホストを止め（処理中の要求＝作成の応答は返し終えるまで待つ）、ポートと lease を手放してから進む
            // （メンテナンスホストの Applied と同じ経路。設計 3.2⑤）。停止要求（SIGTERM など）を先に受けていたら、通常起動へは進まずに終わる。
            var requested = lifetime.ApplicationStopping.IsCancellationRequested;
            await app.StopAsync();
            await storage.DisposeAsync();
            if (storage.Rejected is { } rejected) return Reject(error, rejected); // 作成後に lease を持ち直せない（他のプロセスが同じ配置を使っている）
            if (requested) return false;
            // 初期管理者を作成した（確認メール／ブラウザーへトークン）：同じプロセスで通常起動へ渡す。続きの段階Bの判定は関与しない（Web 発行の待機中を再開待ちと取り違えない）。
            // database-present・already-initialized など：同じプロセスで次の起動判定（migration 判定→段階Bか通常起動）へ進む。
            if (storage.HandedOff) { startup.HandedOff = true; error.WriteLine("SEM_SETUP_DONE"); }
            return true;
        } finally {
            mail?.Clear();
            if (storage is not null) await storage.DisposeAsync();
            lease?.Dispose();
            if (app is not null) await app.DisposeAsync();
        }
    }

    // 配置の拒否語（固定語）があれば SEM_SETUP_UNAVAILABLE を1行加える（値・パスは出さない）。続けて従来どおりの拒否行。
    static bool Reject(TextWriter error, string? reason)
    {
        if (reason is not null) error.WriteLine("SEM_SETUP_UNAVAILABLE reason=" + reason);
        error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return false;
    }

    /// <summary>
    /// セッション必須の POST の境界（設計 4.6）。<see cref="BoundaryAsync"/> の前半（404・413・415・403 origin・400 input）→限定セッション（無い・他のセッションは 403 <c>session</c>）
    /// →<c>X-CSRF-TOKEN</c>＋Antiforgery（一時鍵・セッションに束縛。400 <c>csrf</c>）→厳格JSON（400 <c>input</c>）。応答を書いたら null。
    /// </summary>
    internal delegate Task<Dictionary<string, string>?> SessionPost(HttpContext c, string[] names);

    static WebApplication Build(string[] args, ProductSettings product, Func<string?, object> version, FirstSetupGate gate, FirstSetupStorage storage, FirstSetupMail mail,
        Action<WebApplication, SessionPost>? routes)
    {
        var builder = WebApplication.CreateBuilder(args);
        // 配置URL・DB／鍵パスを起動ログや例外へ出さない（製品の実認証モードと同じ）。
        builder.Logging.ClearProviders();
        var settings = product.Authentication;
        // 信頼プロキシ1段だけの X-Forwarded-*（製品・MaintenanceAdmin と共通の TrustedProxyList.Apply）。未設定なら接続そのもので判断する。
        builder.Services.Configure<ForwardedHeadersOptions>(o => TrustedProxyList.Apply(o, settings));
        // 製品の鍵は待機の開始時点では無い（作るのは PR③の作成操作。作成後もこのホストでは使わない）。限定セッションの Cookie と Antiforgery は、プロセス内の一時鍵（ディスクへ書かない）で保護する。
        // アプリ名も製品と分け、この鍵で守った値が製品側で意味を持たないようにする。プロセスが落ちればセッションも消える（設計 3.4）。
        builder.Services.AddDataProtection().SetApplicationName("Sem.FirstSetup").UseEphemeralDataProtectionProvider();
        builder.Services.AddAntiforgery(o => {
            o.HeaderName = "X-CSRF-TOKEN"; o.Cookie.Name = CsrfCookie;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Strict;
        });
        builder.Services.AddSingleton<IAntiforgeryAdditionalDataProvider, SessionBinding>();
        builder.Services.AddSingleton(mail); // 経路は引数の mail を使う（登録は検査がホストの保持を読むため）
        var app = builder.Build();
        var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Sem.FirstSetup.Session");
        app.UseForwardedHeaders();
        app.Use(async (c, next) => {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.Pragma = "no-cache";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            c.Response.Headers["Content-Security-Policy"] = MaintenanceHost.ContentSecurityPolicy;
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.MapGet("/health/live", () => Results.Json(new { status = "live" }));
        app.MapGet("/health/ready", (HttpContext c) => !Probe(c, out _) ? Results.BadRequest() : Results.Json(new { status = storage.Ready }, statusCode: StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/api/version", (HttpContext c) => Probe(c, out var p) ? Results.Json(version(p)) : Results.BadRequest());

        // 状態（段階語だけ）。セッションの有無は段階語で表す（storage／applying／failed／stopped／admin＝この要求のセッションが有効、busy-elsewhere＝他が保持、
        // code＝セッション前）。failed だけは失敗した段階の固定語と残りの再試行回数を添える（設計 7章）。
        app.MapGet(StateRoute, Guard(async c => {
            if (!SameOrigin(c.Request, settings.PublicOrigin) || c.Request.QueryString.HasValue) { NotFound(c); return; }
            var state = gate.Access(ReadSession(c, protector)) switch {
                FirstSetupAccess.Verified => storage.State(), FirstSetupAccess.BusyElsewhere => new { stage = "busy-elsewhere" }, _ => (object)new { stage = "code" },
            };
            await c.Response.WriteAsJsonAsync(state);
        }));
        // CSRF トークン（セッション必須）。トークンはこのセッションに束縛する（SessionBinding）。
        app.MapGet(CsrfRoute, Guard(async c => {
            if (!SameOrigin(c.Request, settings.PublicOrigin)) { NotFound(c); return; }
            if (c.Request.QueryString.HasValue) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
            var session = ReadSession(c, protector);
            if (gate.Access(session) != FirstSetupAccess.Verified) { await Code(c, StatusCodes.Status403Forbidden, "session"); return; }
            c.Items[BindingItem] = Binding(session!);
            var tokens = c.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(c);
            await c.Response.WriteAsJsonAsync(new { token = tokens.RequestToken });
        }));
        // コードの照合（セッション前なので CSRF トークンを持てない。Origin完全一致・JSON限定・SameSite=Strict で守る。設計 4.6）。
        app.MapPost(CodeRoute, Guard(async c => {
            if (await BoundaryAsync(c, settings, ["code"]) is not { } values) return;
            var client = Client(c);
            switch (gate.Verify(values["code"], client, out var session)) {
                case FirstSetupVerify.Accepted:
                    c.Response.Cookies.Append(SessionCookie, protector.Protect(session!), new CookieOptions {
                        Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
                    });
                    c.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                case FirstSetupVerify.RateLimited: await Code(c, StatusCodes.Status429TooManyRequests, "rate-limited"); return;
                default: await Code(c, StatusCodes.Status400BadRequest, "invalid-code"); return;
            }
        }));
        // 新しいコードの発行（未認証で押せる）。発行したか・抑止したかを応答で区別しない（常に 202）。
        app.MapPost(RenewRoute, Guard(async c => {
            if (await BoundaryAsync(c, settings, []) is null) return;
            gate.Renew();
            c.Response.StatusCode = StatusCodes.Status202Accepted;
        }));
        // セッション必須の操作の境界（DB・鍵の作成＝PR③、管理者の作成＝PR④）。検査も同じ境界を通す経路を足せる。
        async Task<bool> SessionBoundaryAsync(HttpContext c, int limit)
        {
            if (!await PreconditionsAsync(c, settings, limit)) return false;
            var session = ReadSession(c, protector);
            if (gate.Access(session) != FirstSetupAccess.Verified) { await Code(c, StatusCodes.Status403Forbidden, "session"); return false; }
            c.Items[BindingItem] = Binding(session!);
            if (!c.Request.Headers.TryGetValue("X-CSRF-TOKEN", out var csrf) || csrf.Count != 1 || string.IsNullOrWhiteSpace(csrf[0])) { await Code(c, StatusCodes.Status400BadRequest, "csrf"); return false; }
            try { await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c); }
            catch (AntiforgeryValidationException) { await Code(c, StatusCodes.Status400BadRequest, "csrf"); return false; }
            return true;
        }
        SessionPost sessionPost = async (c, names) => await SessionBoundaryAsync(c, BodyLimit) ? await JsonAsync(c, names) : null;
        // ③メール設定の保存と確認メールの送信。同じ境界で、本文上限だけ 8KiB・型のある解析（port は数値）。
        app.MapPost(MailRoute, Guard(async c => {
            if (!await SessionBoundaryAsync(c, MailBodyLimit)) return;
            using var document = await DocumentAsync(c, MailBodyLimit);
            if (document is null) return;
            // 本文を読む間に限定セッションが終わっていれば受け付けない（終了で保持を捨てた後に、古いセッションの値を残さない）。
            if (gate.Access(ReadSession(c, protector)) != FirstSetupAccess.Verified) { await Code(c, StatusCodes.Status403Forbidden, "session"); return; }
            if (!storage.AcceptsMail) { await Code(c, StatusCodes.Status409Conflict, storage.Applying ? "busy" : "state"); return; }
            string operationId; SetupMailInput input;
            try { (operationId, input) = MailSettingsRules.ParseFirstSetup(document.RootElement); }
            catch (MailSettingsInputException e) when (e.Code != "body") {
                c.Response.StatusCode = StatusCodes.Status400BadRequest;
                await c.Response.WriteAsJsonAsync(new { code = "invalid-input", field = e.Code });
                return;
            }
            catch (Exception e) when (e is MailSettingsInputException or InvalidOperationException) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; } // InvalidOperation＝不正なサロゲート
            // 送信は要求から切り離す（切断しても途中で止めない。送信自体の期限は SetupMailProbe.Timeout）。
            var reply = await mail.SaveAndSendAsync(operationId, input, CancellationToken.None).WaitAsync(c.RequestAborted);
            c.Response.StatusCode = reply.Status;
            await c.Response.WriteAsJsonAsync(reply.Body);
        }));
        // ③受信確認（一回限り）。
        app.MapPost(MailVerifyRoute, Guard(async c => {
            if (await sessionPost(c, ["token"]) is not { } values) return;
            var reply = mail.Verify(values["token"]);
            c.Response.StatusCode = reply.Status;
            await c.Response.WriteAsJsonAsync(reply.Body);
        }));
        // 初期管理者の作成（PR④。設計 3.2④・3.4・5章）：段階B（段階Aで作成した後を含む）だけ。入力はサービス名と、メールアドレス・表示名（setup-privileged と同じ検証）。
        // 応答は固定語だけで、入力の値を返さない。成功したら同じプロセスで通常起動へ移る。
        app.MapPost(AdminRoute, Guard(async c => {
            if (await sessionPost(c, ["operationId", "email", "displayName", "serviceName"]) is not { } values) return;
            if (!Hex32.IsMatch(values["operationId"])) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
            if (!FirstSetupStartup.ValidAdminInput(values["email"], values["displayName"])) { await Code(c, StatusCodes.Status400BadRequest, "invalid-input"); return; }
            if (ServiceNameRules.Normalize(values["serviceName"]) is not { } serviceName) {
                c.Response.StatusCode = StatusCodes.Status400BadRequest;
                await c.Response.WriteAsJsonAsync(new { code = "invalid-input", field = "serviceName" });
                return;
            }
            var reply = await storage.StartAdminAsync(values["operationId"], values["email"], values["displayName"], serviceName).WaitAsync(c.RequestAborted);
            c.Response.StatusCode = reply.Status;
            await c.Response.WriteAsJsonAsync(reply.Body);
        }));
        // DB・鍵の作成（PR③。設計 3.3・4.4）：段階Aだけ。作成は要求から切り離して1つだけ実行し、この要求はその結果を待つ（切断しても作成は止めない）。
        app.MapPost(StorageRoute, Guard(async c => {
            if (await sessionPost(c, ["operationId"]) is not { } values) return;
            if (!Hex32.IsMatch(values["operationId"])) { await Code(c, StatusCodes.Status400BadRequest, "input"); return; }
            var reply = await storage.StartAsync(values["operationId"]).WaitAsync(c.RequestAborted);
            c.Response.StatusCode = reply.Status;
            await c.Response.WriteAsJsonAsync(reply.Body);
        }));
        routes?.Invoke(app, sessionPost);
        // それ以外は全て 503（どのメソッドも）。APIは固定のJSON、画面はメンテナンスホストと同じ汎用の固定文1枚（未初期化であることも、パス・理由も出さない）。
        app.MapFallback("{*path}", async (HttpContext c) => {
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
            if (c.Request.Path.StartsWithSegments("/api") || !(HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method))) {
                await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
                return;
            }
            // 画面（PR⑤）：公開Originの HTTPS だけ first-setup.html とそのscript。ファイルが無い・平文HTTPの直接アクセスは汎用の固定文（存在を示さない）。
            var script = c.Request.Path.Equals(ScriptRoute, StringComparison.Ordinal);
            var file = Path.Combine(UiDirectory, script ? "first-setup-view.js" : "first-setup.html");
            if (SameOrigin(c.Request, settings.PublicOrigin) && File.Exists(file)) {
                c.Response.Headers["Content-Security-Policy"] = ScreenContentSecurityPolicy;
                if (script) { c.Response.StatusCode = StatusCodes.Status200OK; c.Response.Headers.Remove("Retry-After"); }
                c.Response.ContentType = script ? "text/javascript; charset=utf-8" : "text/html; charset=utf-8";
                await c.Response.SendFileAsync(file);
                return;
            }
            c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync(MaintenanceHost.Page);
        });
        return app;
    }

    // 応答を書き始める前の想定外は 503 maintenance（汎用と同じ形）。例外本文は出さない。
    static RequestDelegate Guard(Func<HttpContext, Task> handler) => async c => {
        try { await handler(c); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        catch (Exception) when (!c.Response.HasStarted) {
            c.Response.Clear();
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
            c.Response.Headers.CacheControl = "no-store";
            await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
        }
    };

    static void NotFound(HttpContext c) => c.Response.StatusCode = StatusCodes.Status404NotFound;

    static async Task Code(HttpContext c, int status, string code)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(new { code });
    }

    static bool SameOrigin(HttpRequest r, string origin) =>
        r.IsHttps && string.Equals("https://" + r.Host.ToUriComponent(), origin, StringComparison.OrdinalIgnoreCase);

    // 流量計算だけに使う接続元（信頼プロキシ1段を適用した後）。ログ・応答へ出さない。
    static string Client(HttpContext c)
    {
        var ip = c.Connection.RemoteIpAddress;
        if (ip is null) return "-";
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    // Cookie（一時鍵で保護）からセッション値を取り出す。無い・複数・復号できないなら null。
    static string? ReadSession(HttpContext c, IDataProtector protector)
    {
        var values = c.Request.Cookies.Keys.Count(k => k == SessionCookie);
        if (values != 1 || c.Request.Cookies[SessionCookie] is not { Length: > 0 and <= 512 } raw) return null;
        try { return protector.Unprotect(raw); }
        catch (CryptographicException) { return null; }
    }

    static string Binding(string session) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("sem-first-setup-csrf:" + session)));

    /// <summary>Antiforgery のトークンを限定セッションへ束縛する（別のセッション・セッションなしのトークンは無効）。</summary>
    sealed class SessionBinding : IAntiforgeryAdditionalDataProvider
    {
        public string GetAdditionalData(HttpContext context) => context.Items[BindingItem] as string ?? "";
        public bool ValidateAdditionalData(HttpContext context, string additionalData) =>
            context.Items[BindingItem] is string expected && expected.Length > 0 && additionalData is { Length: > 0 } &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(additionalData));
    }

    // POST の境界検査（設計 4.6）：公開Originの HTTPS でなければ 404 → 本文上限（413）・JSON限定・圧縮拒否（415）→ Origin完全一致（403）→ クエリ（400）
    // → 厳格JSON（項目名が names と完全一致・全て文字列・重複なし。400 input）。応答を書いたら null。
    static async Task<Dictionary<string, string>?> BoundaryAsync(HttpContext c, AuthenticationSettings settings, string[] names) =>
        await PreconditionsAsync(c, settings) ? await JsonAsync(c, names) : null;

    static async Task<bool> PreconditionsAsync(HttpContext c, AuthenticationSettings settings, int limit = BodyLimit)
    {
        if (!SameOrigin(c.Request, settings.PublicOrigin)) { NotFound(c); return false; }
        if (c.Request.ContentLength is long length && length > limit) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return false; }
        if (!JsonContentType(c.Request.ContentType)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return false; }
        var encoding = c.Request.Headers.ContentEncoding;
        if (encoding.Count > 1 || encoding.Count == 1 && !string.Equals(encoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return false; }
        if (!string.Equals(c.Request.Headers.Origin.ToString(), settings.PublicOrigin, StringComparison.Ordinal)) { await Code(c, StatusCodes.Status403Forbidden, "origin"); return false; }
        if (c.Request.QueryString.HasValue) { await Code(c, StatusCodes.Status400BadRequest, "input"); return false; }
        return true;
    }

    static async Task<Dictionary<string, string>?> JsonAsync(HttpContext c, string[] names)
    {
        using var doc = await DocumentAsync(c, BodyLimit);
        if (doc is null) return null;
        try {
            var props = doc.RootElement.EnumerateObject().ToArray();
            if (props.Length != names.Length || props.Any(p => p.Value.ValueKind != JsonValueKind.String) ||
                !props.Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal)) throw new JsonException();
            return props.ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        } catch (Exception e) when (e is JsonException or ArgumentException) { await Code(c, StatusCodes.Status400BadRequest, "input"); return null; }
    }

    // 本文（上限つき・BOMなしの UTF-8）を厳格JSONのオブジェクトとして読む。応答を書いたら null。
    static async Task<JsonDocument?> DocumentAsync(HttpContext c, int limit)
    {
        var size = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = limit;
        try {
            var body = await ReadBodyAsync(c.Request, limit, c.RequestAborted);
            if (body is null) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return null; }
            var doc = JsonDocument.Parse(StrictUtf8.GetString(body), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 2 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            throw new JsonException();
        } catch (Exception e) when (e is JsonException or DecoderFallbackException or ArgumentException) { await Code(c, StatusCodes.Status400BadRequest, "input"); return null; }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return null; }
    }

    static bool JsonContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var media) || !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var parameters = media.Parameters.ToArray();
        return parameters.Length == 0 || parameters.Length == 1 && string.Equals(parameters[0].Name, "charset", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parameters[0].Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[1024];
        while (true) {
            var read = await request.Body.ReadAsync(buffer, ct);
            if (read == 0) break;
            output.Write(buffer, 0, read);
            if (output.Length > limit) return null;
        }
        var bytes = output.ToArray();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) throw new JsonException();
        return bytes;
    }

    // Program.cs の /api/version・/health/ready と同じ照合（probe は32桁の16進1つだけ、他のクエリは 400）。
    static bool Probe(HttpContext c, out string? probe)
    {
        probe = null;
        if (c.Request.Query.Keys.Any(k => k != "probe")) return false;
        if (!c.Request.Query.TryGetValue("probe", out var values)) return true;
        if (values.Count != 1 || values[0] is not string value || !Regex.IsMatch(value, "\\A[0-9a-f]{32}\\z")) return false;
        probe = value; return true;
    }
}
