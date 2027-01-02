using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using Sem.Web.Runtime;
using Sem.Hosting;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
using Microsoft.EntityFrameworkCore;

if (args.Length == 1 && args[0] == "--build-info") {
    Console.WriteLine(JsonSerializer.Serialize(RuntimeBuildInfo.Current.Payload(null))); return;
}
if (args.Length > 0 && args[0] == "--host-operator") {
    // ホスト運用者のコマンド。Webホストへは進まず、固定の結果コードで終わる。
    Environment.ExitCode = await HostOperator.RunAsync(args[1..], Environment.GetEnvironmentVariable, Console.Out, Console.Error); return;
}
ProductSettings? product;
BackupSettings? backup;
ProductStorage? storage;
FirstSetupStartup? firstSetup;
var setupWebDisabled = true;
try {
    product = ProductSettings.Load(Environment.GetEnvironmentVariable);
    backup = BackupSettings.Load(Environment.GetEnvironmentVariable, product); // 未設定なら null＝バックアップ機能なし。demoで設定があれば混在として拒否
    // 初回設定のWeb化（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md）。実認証モードだけ。SEM_SETUP_WEB=disabled で無効（QSETUP1）。demoでは読まない。
    // 同じ指定で、保留時のメンテナンスホストの起動ログのコードも出さない。
    setupWebDisabled = product is null || FirstSetupStartup.LoadDisabled(Environment.GetEnvironmentVariable);
    firstSetup = product is null ? null : new FirstSetupStartup(product, setupWebDisabled);
} catch (Exception) {
    Console.Error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return;
}
// 初期化待ちホスト（同 3.1）。段階A：DBが無く、init-storage --check と同じ前提検査が通る配置だけ。
// 前提検査の拒否は SEM_SETUP_UNAVAILABLE reason=<語> を1行加えて従来どおり拒否。DBがあればここは関与せず、migration判定の後で段階Bを判定する。
// 検証済み限定セッションから DB・鍵（PR③）と初期管理者（PR④）を作ったら、そのホストを止めて同じプロセスで続きの起動へ進む（SEM_SETUP_DONE。続きの段階Bの判定は関与しない）。
if (firstSetup is not null && !await FirstSetupHost.RunStartupAsync(args, firstSetup, () => firstSetup.PlanBeforeMigrationAsync(), p => RuntimeBuildInfo.Current.Payload(p), Console.Error)) return;
// サービス全体の復旧の予約があれば、migrationの判定より前に適用する（docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）。予約は読んだ時点で消費し、失敗・期限切れ・改ざんは適用せず通常起動へ進む。
if (product is not null && backup is not null && OperatingSystem.IsLinux()) {
    try { await RestoreStartup.ApplyAsync(product, backup, Console.Error); } catch (Exception) { Console.Error.WriteLine("SEM_RESTORE_FAILED stage=startup"); }
    // 元へ戻せなかった復元の印がある間は、DBに触れず起動しない（運用者が復旧前の退避から戻すと外れる）。
    if (RestoreStartup.Blocked(backup)) { Console.Error.WriteLine("SEM_RESTORE_BLOCKED reason=rollback-incomplete"); Environment.ExitCode = 1; return; }
}
// migrationの起動統合（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 5.1③）。明示の実認証モードだけ。demoでは何もしない。
// 未適用なし＝そのまま通常起動。台帳で未適用分が全て auto＝メンテナンスホスト（503）で自動適用し、成功したら同じプロセスで通常起動へ進む。
// 保留・失敗・migrationの拒否＝メンテナンスホストのまま生存（プロセスを落とさない）。配置の誤り・稼働中は従来どおり SEM_PRODUCT_STARTUP_REJECTED。
if (product is not null && !await MaintenanceHost.RunStartupAsync(args, new MigrationStartup(product, backup), p => RuntimeBuildInfo.Current.Payload(p), Console.Error, maintenanceCode: !setupWebDisabled)) return;
// 段階B：DBがあり migration が最新（または適用済み）で、管理者がいない（待機中の再開待ちを含む）配置だけ。初期化済みなら決して立てない。
if (firstSetup is not null && !await FirstSetupHost.RunStartupAsync(args, firstSetup, () => firstSetup.PlanAfterMigrationAsync(), p => RuntimeBuildInfo.Current.Payload(p), Console.Error)) return;
try {
    storage = product is null ? null : await ProductStorage.OpenAsync(product);
} catch (Exception) {
    Console.Error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return;
}
using var storageLifetime = storage;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false); // 応答の Server: Kestrel を出さない（実装名を知らせない）
if (product is not null) {
    // 配置URL・DB／鍵パス・Cookieを起動ログや例外へ出さない。
    builder.Logging.ClearProviders();
    builder.Services.AddDbContext<ApplicationDbContext>((sp, o) => {
        o.UseSqlite(ProductStorage.ConnectionString(product.Database));
        if (sp.GetService<ServiceSettingsChangeInterceptor>() is { } settingsBackup) o.AddInterceptors(settingsBackup); // サービス設定の書込みを見て、自動バックアップの合図にする（保存先が設定されているときだけ）
    });
    builder.Services.AddSemNativeAuthentication(product.Authentication);
    builder.Services.AddSemMail(); // 送信はDBの有効設定だけ（環境変数 SEM_MAIL_* は読まない）
    builder.Services.AddSemAuthMailTemplates(); // 認証まわりの通知メールの文面（T30 ⑤）
    builder.Services.AddSemEventReads();
    builder.Services.AddSemProfileEdit();
    builder.Services.AddSemBackup(product, backup); // 保存先が明示されたときだけ、自動実行と手動の実行部を登録
}
var app = builder.Build();
// 送信はDBの有効設定だけ。環境変数 SEM_MAIL_* が残っていても起動は続け、値は読まず、運用者向けの固定語を1行だけ出す（Q45=A）。
if (product?.MailEnvironmentPresent == true) Console.Error.WriteLine(ConfiguredEmailSender.EnvironmentRetiredNotice);
if (product is not null) {
    app.UseSemNativeAuthentication();
    app.MapSemNativeAuthentication();
    app.MapSemEventList();
    app.MapSemEventDetail();
    app.MapSemProfiles();
    app.MapSemAccount();
    app.MapSemEventOverview();
    app.MapSemAppearance();
    app.MapSemMessages();
    app.MapSemInvitations();
    app.MapSemInvitationAdministration();
    app.MapSemAdminUsers();
    app.MapSemNotifications();
    app.MapGet("/assets/admin-users-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "admin-users-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/invitation-administration-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "invitation-administration-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/notification-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "notification-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/invitation-help.ja.json", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "invitation-help.ja.json"), "application/json; charset=utf-8"));
    app.MapGet("/assets/invitation-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "invitation-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/message-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "message-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/appearance-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "appearance-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/account-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "account-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/profile-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "profile-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/event-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "event-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/registration-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "registration-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/recovery-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "recovery-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/setup-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "setup-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/mail-settings-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "mail-settings-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/event-preset-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "event-preset-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/checkin-item-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "checkin-item-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/camera-scan.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "camera-scan.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/jsqr.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "vendor", "jsQR.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/datetime-picker.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "datetime-picker.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/mail-template-view.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "mail-template-view.js"), "text/javascript; charset=utf-8"));
    app.MapGet("/assets/authentication.js", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "ProductUI", "authentication.js"), "text/javascript; charset=utf-8"));
    app.Use(async (c, next) => {
        c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        // 実認証モードでは別HTMLやdemo scriptを開いて模擬成功する迂回入口を出さない。
        var p = c.Request.Path.Value ?? "";
        if ((p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && p != "/index.html") ||
            (p.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && p != "/assets/authentication.js" && p != "/assets/event-view.js" && p != "/assets/profile-view.js" && p != "/assets/account-view.js" && p != "/assets/appearance-view.js" && p != "/assets/message-view.js" && p != "/assets/invitation-view.js" && p != "/assets/notification-view.js" && p != "/assets/admin-users-view.js" && p != "/assets/invitation-administration-view.js" && p != "/assets/registration-view.js" && p != "/assets/recovery-view.js" && p != "/assets/setup-view.js" && p != "/assets/mail-settings-view.js" && p != "/assets/mail-template-view.js" && p != "/assets/datetime-picker.js" && p != "/assets/event-preset-view.js" && p != "/assets/checkin-item-view.js" && p != "/assets/camera-scan.js" && p != "/assets/jsqr.js")) { c.Response.StatusCode = 404; return; }
        await next();
    });
}
var root = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
var manifest = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(app.Environment.ContentRootPath,"mock-manifest.json")))!;
bool ready = manifest.Count > 0 && manifest.All(e => {
    var path = Path.Combine(root,e.Key);
    return File.Exists(path) && Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) == e.Value;
});
if (product is not null && new[]{"admin-users-view.js","invitation-administration-view.js","authentication.js","event-view.js","profile-view.js","account-view.js","appearance-view.js","message-view.js","invitation-view.js","invitation-help.ja.json","notification-view.js","registration-view.js","recovery-view.js","setup-view.js","mail-settings-view.js","mail-template-view.js","datetime-picker.js","event-preset-view.js","checkin-item-view.js","camera-scan.js","vendor/jsQR.js"}.Any(f=>!File.Exists(Path.Combine(app.Environment.ContentRootPath,"ProductUI",f)))) ready = false;
var info = RuntimeBuildInfo.Current;
app.Use(async (context,next) => {
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.Pragma = "no-cache";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    await next();
});
bool Probe(HttpContext c, out string? probe) {
    probe=null;
    if(c.Request.Query.Keys.Any(k=>k!="probe")) return false;
    if(!c.Request.Query.TryGetValue("probe",out var values)) return true;
    if(values.Count!=1 || values[0] is not string value || !Regex.IsMatch(value,"\\A[0-9a-f]{32}\\z")) return false;
    probe=value;return true;
}
app.MapGet("/api/version",(HttpContext c)=>Probe(c,out var p)?Results.Json(info.Payload(p)):Results.BadRequest());
app.MapGet("/health/live",()=>Results.Json(new {status="live"}));
app.MapGet("/health/ready",(HttpContext c)=>!Probe(c,out var p)?Results.BadRequest():ready?Results.Json(new {status="mock-ui-ready",probe=p}):Results.StatusCode(503));
string Footer() => "<footer class=\"sem-runtime-footer\" style=\"text-align:center;padding:24px;overflow-wrap:anywhere\"><a href=\"/about\">SEM 稼働版："+WebUtility.HtmlEncode(info.Display)+"</a></footer>";
// サービス名（実認証モード）：ログイン前の画面でも出す公開の値。決めていなければ null＝固定mockの既定のまま。
async Task<string?> SiteName(HttpContext c) => product is null ? null : await ServiceName.TryFindAsync(c.RequestServices.GetRequiredService<ApplicationDbContext>(), c.RequestAborted);
string Index(string? name) {
    var html = File.ReadAllText(Path.Combine(root, "index.html"));
    if (product is not null) {
        html = Regex.Replace(html, "<script\\b[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        html = Regex.Replace(html, "<div class=\"demo-bar\">.*?</div>", "", RegexOptions.Singleline);
        html = html.Replace("</body>", "<script src=\"/assets/admin-users-view.js\"></script><script src=\"/assets/datetime-picker.js\"></script><script src=\"/assets/event-preset-view.js\"></script><script src=\"/assets/checkin-item-view.js\"></script><script src=\"/assets/invitation-administration-view.js\"></script><script src=\"/assets/notification-view.js\"></script><script src=\"/assets/invitation-view.js\"></script><script src=\"/assets/message-view.js\"></script><script src=\"/assets/appearance-view.js\"></script><script src=\"/assets/account-view.js\"></script><script src=\"/assets/profile-view.js\"></script><script src=\"/assets/event-view.js\"></script><script src=\"/assets/registration-view.js\"></script><script src=\"/assets/recovery-view.js\"></script><script src=\"/assets/setup-view.js\"></script><script src=\"/assets/mail-settings-view.js\"></script><script src=\"/assets/mail-template-view.js\"></script><script src=\"/assets/authentication.js\"></script></body>");
        html = ServiceName.Brand(html, name);
    }
    return html.Replace("</body>", Footer() + "</body>");
}
app.MapGet("/",async (HttpContext c)=> !ready?Results.StatusCode(503):Results.Content(Index(await SiteName(c)),"text/html; charset=utf-8"));
app.MapGet("/index.html",async (HttpContext c)=> !ready?Results.StatusCode(503):Results.Content(Index(await SiteName(c)),"text/html; charset=utf-8"));
app.MapGet("/about",()=>Results.Content(("""
<!doctype html><html lang="ja"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>このアプリについて — SEM</title>
<style>body{font:16px/1.7 system-ui,sans-serif;margin:0;background:#f4f7f3;color:#193a34}main{max-width:48rem;margin:2rem auto;padding:1rem}section{padding:1.25rem;background:#fff;border:1px solid #cad9d2;border-radius:12px}h1{font-size:1.8rem}h2{font-size:1.3rem}a{color:#176859}dd{margin:0 0 1rem;overflow-wrap:anywhere}dt{font-weight:bold}@media(prefers-color-scheme:dark){body{background:#13221e;color:#e4ede8}section{background:#20322a}a{color:#a3d8c9}}</style></head><body><main><h1>このアプリについて</h1><section><h2>応答しているアプリの稼働版</h2>
<p>このページを表示したアプリ自身のビルド情報です。「最新版」や全機能の動作確認済みを意味しません。</p>
<p><strong>現在は採用モックを移行したUIデモ版です。</strong>認証・登録・保存・QR・通知等は模擬動作です。実データの閲覧・保存や実通知は行いません。デモに個人情報や秘密情報を入力しないでください。</p><dl><dt>コミット</dt><dd>
""" + (info.Published ? "<a href=\""+info.SourceUrl+"\">"+info.Commit+"</a>" : "開発版（識別情報なし）") + "</dd><dt>ビルドID</dt><dd>"+WebUtility.HtmlEncode(info.BuildId??"未設定")+"</dd></dl><p>同じコミットでもビルドIDが異なれば別のビルドです。これはビルドの識別情報であり、デプロイ完了日時ではありません。</p><p>準備状態はモック資産の整合性を確認したものです。DB・認証・全業務機能の準備完了を意味しません。</p><p><a href=\"/api/version\">自動照合用のバージョン情報（JSON）</a></p><p><a href=\"/\">トップページへ戻る</a></p></section></main></body></html>").Replace("<strong>現在は採用モックを移行したUIデモ版です。</strong>認証・登録・保存・QR・通知等は模擬動作です。実データの閲覧・保存や実通知は行いません。デモに個人情報や秘密情報を入力しないでください。", product is null ? "<strong>現在は採用モックを移行したUIデモ版です。</strong>認証・登録・保存・QR・通知等は模擬動作です。実データの閲覧・保存や実通知は行いません。デモに個人情報や秘密情報を入力しないでください。" : "<strong>実認証モードで動作している版です。</strong>パスキーログイン・イベントの閲覧と編集・参加登録・受付・当日進行・通知などを、保存データへ接続して動作させます。画面ごとの接続状況はこのページでは保証せず、未接続の操作は無効と明示されます。メール送信・Push配信は設定がある配置だけで動作し、実メールの到達・実機の通知・全機能の利用可能・人の受入完了を意味しません。"), "text/html; charset=utf-8"));
// 固定mockの設計メモ（wwwroot の *.md）は利用者へ配らない。ファイルは残し、配信だけ止める（静的ファイルより前に404）。
app.Use(async (context, next) =>
{
    if (context.Request.Path.HasValue && context.Request.Path.Value!.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
    await next();
});
app.UseStaticFiles();
app.Run();
