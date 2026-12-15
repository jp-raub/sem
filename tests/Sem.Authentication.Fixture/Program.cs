using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Sem.Authentication.Mail;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
// この実行projectだけに合成登録・変更用APIを置く。製品ホストは参照しない。
var directory=Environment.GetEnvironmentVariable("SEM_AUTH_FIXTURE_DIRECTORY") ?? throw new InvalidOperationException("合成領域を指定してください");
var resume=Environment.GetEnvironmentVariable("SEM_AUTH_FIXTURE_RESUME")=="1";
var marker=Path.Combine(directory,"synthetic-fixture.marker");
if(!Path.IsPathFullyQualified(directory) || (!resume && Directory.Exists(directory)) ||
    (resume && (!File.Exists(marker) || File.ReadAllText(marker)!="sem-auth-synthetic-v1")))
    throw new InvalidOperationException("新規または明示作成済みの合成領域だけを指定してください");
Directory.CreateDirectory(directory);
if(!resume)File.WriteAllText(marker,"sem-auth-synthetic-v1");
var port=int.Parse(Environment.GetEnvironmentVariable("SEM_AUTH_FIXTURE_PORT") ?? "18766");
if(port<1024||port>65534)throw new InvalidOperationException("隔離portを指定してください");
using var rsa=RSA.Create(2048);
var request=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());
using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(2));
// 招待登録の検査モード。合成招待・記録用送信器・製品UI配布物の静的配信だけを足す（実SMTP・実メールには接続しない）。
var join=Environment.GetEnvironmentVariable("SEM_JOIN_FIXTURE")=="1";
var joinMail=new MailRecorder();
// アカウントのパスキー追加・削除の検査モード。招待登録と同じ配布物・記録用送信器を使い、合成利用者と検査用の操作を足す。
var accountPasskey=Environment.GetEnvironmentVariable("SEM_ACCOUNT_PASSKEY_FIXTURE")=="1";
// メール送信設定の管理画面（#/admin/mail。MAIL-SETTINGS-WEB-DESIGN 10章④）の検査モード。合成利用者（全体管理者2人・一般1人）・loopbackの偽SMTP 3台・合成の名前解決表・テスト送信の差し込み口を足す（実SMTP・実メール・実DNSには接続しない）。鍵の作成は上のパスキー追加の検査用の操作を使う。
var mailSettings=Environment.GetEnvironmentVariable("SEM_MAIL_SETTINGS_FIXTURE")=="1";
accountPasskey|=mailSettings;
var mailFx=mailSettings?new MailSettingsFixture():null;
// アカウントのメールアドレス変更の検査モード。同じ配布物・記録用送信器を使い、合成利用者と検査用の操作を足す。
var accountEmail=Environment.GetEnvironmentVariable("SEM_ACCOUNT_EMAIL_FIXTURE")=="1";
// 本人側の復旧（WP05 PR④a）の検査モード。同じ配布物・記録用送信器を使い、合成利用者（管理者・対象・特権アカウント）と検査用の操作を足す。
var recovery=Environment.GetEnvironmentVariable("SEM_RECOVERY_FIXTURE")=="1";
// サービス管理のアカウント表（WP05 PR④b）の検査モード。復旧の検査モード（記録用メール送信器・検査専用の操作）を含み、合成利用者と製品の読み取り投影（Runtime/AdminUsersReader.cs。同じソースをコンパイルして使う）を足す。
var adminUsers=Environment.GetEnvironmentVariable("SEM_ADMIN_USERS_FIXTURE")=="1";
recovery|=adminUsers;
// 特権初期設定の確認リンクを開く画面（WP05 PR④c）の検査モード。まだ初期設定されていない環境（利用者0人・SiteStatesの行なし）から始め、記録用送信器・復旧と同じ配布物・検査専用の操作（運用者の発行はPrivilegedSetupOperatorを直接呼ぶ）を足す。
var setup=Environment.GetEnvironmentVariable("SEM_SETUP_FIXTURE")=="1";
recovery|=setup;
// 初期設定の中のメール送信設定（10章⑤）：SEM_SETUP_FIXTURE と SEM_MAIL_SETTINGS_FIXTURE を両方指定すると、利用者0人・メール未設定から、端末表示のリンク（運用者コマンドの --link-to-terminal の模擬）で始める。
var setupMail=setup&&mailSettings;
var builder=WebApplication.CreateBuilder(args);
if(join||accountPasskey||accountEmail||recovery){
 if(Environment.GetEnvironmentVariable("SEM_JOIN_FIXTURE_MAIL")=="disabled")builder.Services.AddSingleton<ISemEmailSender,DisabledEmailSender>();
 else builder.Services.AddSingleton<ISemEmailSender>(joinMail);
}
builder.Logging.ClearProviders();
if(mailFx is not null){
 builder.Services.AddSingleton(mailFx.Probe);
 builder.Services.AddTransient(typeof(MailSettings),_=>mailFx.EnvironmentSettings()!); // 環境変数の設定の有無（10章⑥）。検査から /fixture/mail-settings/environment で切り替える
 // Push推奨の案内（画面の読込ごとに状態確認を1回読む）で集中操作の検査が読取制限へ当たらないよう、検査用ホストだけ読取の上限を緩める（2026-12-16 利用者判断：検査側を引き上げ、実機で確かめる）。製品の既定値は変えない。
 builder.Services.Configure<Sem.Web.Runtime.EventAdminOptions>(o=>{o.IpPermitLimit=100000;o.PushStatusUserPermitLimit=100000;});
 // 検査用に回数の上限だけを緩める（暫定値そのものの検査は tests/Sem.MailSettings.Checks）。期限は暫定値のまま。
 builder.Services.Configure<MailSettingsOptions>(o=>{o.IpPermitLimit=100000;o.UserPermitLimit=100000;o.TestSendUserLimit=100000;o.TestSendIpLimit=100000;o.VerifyUserLimit=100000;o.TestSendTimeout=TimeSpan.FromSeconds(5);});
}
builder.WebHost.ConfigureKestrel(k=>{k.Listen(IPAddress.Loopback,port,l=>l.UseHttps(certificate));k.Listen(IPAddress.Loopback,port+1);});
builder.Services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite("Data Source="+Path.Combine(directory,"synthetic.db")));
builder.Services.AddSemNativeAuthentication(new AuthenticationSettings($"https://localhost:{port}",Path.Combine(directory,"keys"),Environment.GetEnvironmentVariable("SEM_AUTH_FIXTURE_TRUST_LOOPBACK")=="1"?[IPAddress.Loopback]:[]));
// 検査用に再送の最短間隔とユーザー別上限だけを緩める（暫定値そのものの検査は tests/Sem.AccountPasskey.Checks）。
if(accountPasskey)builder.Services.Configure<PasskeyAdditionOptions>(o=>{o.ResendInterval=TimeSpan.FromSeconds(1);o.UserPermitLimit=500;o.IpPermitLimit=1000;});
// メール変更も、検査用に送信の最短間隔・上限とユーザー別・IP別上限だけを緩める（暫定値そのものの検査は tests/Sem.EmailChange.Checks）。
if(accountEmail)builder.Services.Configure<EmailChangeOptions>(o=>{o.SendInterval=TimeSpan.FromSeconds(1);o.MaxSends=20;o.UserPermitLimit=500;o.IpPermitLimit=1000;});
// 復旧も、検査用に送信の最短間隔・上限と操作回数の上限だけを緩める（暫定値そのものの検査は tests/Sem.PasskeyRecovery.Checks・Complete.Checks）。リンク・グラントの期限、本人側の失敗上限は暫定値のまま。
if(recovery)builder.Services.Configure<PasskeyRecoveryOptions>(o=>{o.SendInterval=TimeSpan.FromSeconds(1);o.MaxSends=50;o.UserPermitLimit=500;o.IpPermitLimit=1000;o.SelfUserPermitLimit=500;o.SelfIpPermitLimit=1000;});
// 特権初期設定は、検査用に操作回数の上限だけを緩める（リンク・グラントの期限は暫定値のまま）。
if(setup)builder.Services.Configure<PrivilegedSetupOptions>(o=>{o.UserPermitLimit=500;o.IpPermitLimit=1000;});
// stamp再生成を毎要求で発生させ、session claimの継承を回帰する。
builder.Services.Configure<SecurityStampValidatorOptions>(o=>o.ValidationInterval=TimeSpan.Zero);
var app=builder.Build();
using(var scope=app.Services.CreateScope()){
 var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();await SqliteStorageInitializer.InitializeAsync(db);
 var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
  if(!resume){
 if(!setup){
 var created=await users.CreateAsync(new ApplicationUser{Id="synthetic-user",UserName="synthetic@example.invalid",Email="synthetic@example.invalid",EmailConfirmed=true,Enabled=true,IsAdmin=true,DisplayName="合成管理者"});
 if(!created.Succeeded)throw new InvalidOperationException("合成ユーザー作成失敗");
 }
 if(join)await JoinFixture.Seed(db);
 if(accountPasskey&&!setupMail)await AccountPasskeyFixture.Seed(users);
 if(mailSettings&&!setupMail)await MailSettingsFixture.Seed(users);
 if(accountEmail)await AccountEmailFixture.Seed(users);
 if(recovery&&!adminUsers&&!setup)await RecoveryFixture.Seed(users,db);
 if(adminUsers)await AdminUsersFixture.Seed(users,db);
 if(Environment.GetEnvironmentVariable("SEM_EVENT_LIST_FIXTURE")=="1"){var user=(await users.FindByIdAsync("synthetic-user"))!;user.IsAdmin=false;await users.UpdateAsync(user);await EventListFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_EVENT_DETAIL_FIXTURE")=="1")await EventDetailFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_PROFILE_FIXTURE")=="1")await ProfileFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_MESSAGE_FIXTURE")=="1")await MessageFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_INVITATION_FIXTURE")=="1")await InvitationFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_NOTIFICATION_FIXTURE")=="1")await NotificationFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_PUBLIC_ANSWER_FIXTURE")=="1")await PublicAnswerFixture.Seed(db);}
 }else if(!setup&&(await users.FindByIdAsync("synthetic-user"))?.Email!="synthetic@example.invalid")throw new InvalidOperationException("合成人物が一致しません");
}
app.UseSemNativeAuthentication();
app.MapSemNativeAuthentication();
if(!join&&!accountPasskey&&!accountEmail&&!recovery)app.MapGet("/",()=>Results.Content("<!doctype html><html lang=ja><title>隔離認証検証</title><body>合成認証器の検証専用ホスト</body></html>","text/html"));
else{
 var ui=Environment.GetEnvironmentVariable("SEM_JOIN_FIXTURE_UI")??throw new InvalidOperationException("製品UIの配布物を指定してください");
 var wwwroot=Path.Combine(ui,"wwwroot");var productUi=Path.Combine(ui,"ProductUI");
 if(!File.Exists(Path.Combine(wwwroot,"index.html"))||!Directory.Exists(productUi))throw new InvalidOperationException("製品UIの配布物が見つかりません");
 // 製品Program.csのIndex()と同じ変換（demo scriptとdemo-barを除き、ProductUIのscriptを足す）。同一性はブラウザー検査が製品ホストの出力と比べる。
 string[] scripts=["admin-users-view","invitation-administration-view","notification-view","invitation-view","message-view","appearance-view","account-view","profile-view","event-view","registration-view","recovery-view","setup-view","mail-settings-view","authentication"];
 string Index(){
  var html=System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(wwwroot,"index.html")),"<script\\b[^>]*>.*?</script>","",System.Text.RegularExpressions.RegexOptions.Singleline|System.Text.RegularExpressions.RegexOptions.IgnoreCase);
  html=System.Text.RegularExpressions.Regex.Replace(html,"<div class=\"demo-bar\">.*?</div>","",System.Text.RegularExpressions.RegexOptions.Singleline);
  return html.Replace("</body>",string.Concat(scripts.Select(n=>$"<script src=\"/assets/{n}.js\"></script>"))+"</body>").Replace("Session Room — UI Mock","Session Room");
 }
 app.Use(async(c,next)=>{c.Response.Headers["Content-Security-Policy"]="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";c.Response.Headers.CacheControl="no-store";await next();});
 app.MapGet("/",()=>Results.Content(Index(),"text/html; charset=utf-8"));
 app.MapGet("/index.html",()=>Results.Content(Index(),"text/html; charset=utf-8"));
 foreach(var n in scripts)app.MapGet($"/assets/{n}.js",()=>Results.File(Path.Combine(productUi,n+".js"),"text/javascript; charset=utf-8"));
 // ログイン後の最小の画面だけを成立させる合成の一覧。通常セッション（既定スキーム）でだけ200、登録用Cookieでは401。
 app.MapGet("/api/ui/events",(HttpContext c)=>c.User.Identity?.IsAuthenticated==true?Results.Json(new{siteName="合成の検査ホスト",events=Array.Empty<object>()}):Results.Unauthorized());
 app.MapGet("/api/ui/appearance",(HttpContext c)=>c.User.Identity?.IsAuthenticated==true?Results.Json(new{actorId=c.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value,colors=(object?)null,eventId=(string?)null,mode="system",palette="green"}):Results.Unauthorized());
 app.MapGet("/api/ui/messages/unread",(HttpContext c)=>c.User.Identity?.IsAuthenticated==true?Results.Json(new{actorId=c.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value,count=0}):Results.Unauthorized());
 app.UseStaticFiles(new StaticFileOptions{FileProvider=new PhysicalFileProvider(wwwroot)});
 app.MapGet("/fixture/join-mail",()=>{var m=joinMail.Last(MailRecorder.Enrollment);return Results.Json(new{count=m.Count,link=m.Link,to=m.To});});
 if(accountPasskey||accountEmail||recovery){
  // 本人アカウントの参照（製品のAccountReaderの代わりの合成スタブ）。画面の鍵一覧は /api/account/passkeys/state から描く。
  app.MapGet("/api/ui/account",async(HttpContext c,UserManager<ApplicationUser> users)=>{
   if(c.User.Identity?.IsAuthenticated!=true)return Results.Unauthorized();
   var user=await users.FindByIdAsync(c.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
   if(user is null)return Results.Unauthorized();
   return Results.Json(new{actorId=user.Id,email=user.Email,siteName="合成の検査ホスト",passkeys=(await users.GetPasskeysAsync(user)).OrderBy(k=>k.CreatedAt).Select(k=>new{name=k.Name??"",createdAt=(DateTimeOffset?)k.CreatedAt})});
  });
  // 検査用の最初の鍵。標準Identityの作成options／attestation検証で、仮想認証器の鍵を合成利用者へ保存する（名前は固定の合成名）。
  static bool KnownUser(string user)=>AccountPasskeyFixture.Known(user)||AccountEmailFixture.Known(user)||RecoveryFixture.Known(user)||AdminUsersFixture.Known(user)||MailSettingsFixture.Known(user);
  app.MapPost("/fixture/account-passkey/create-options",async(string user,HttpContext c,IAntiforgery csrf,SignInManager<ApplicationUser> signin,UserManager<ApplicationUser> users)=>{
   await csrf.ValidateRequestAsync(c);
   if(!KnownUser(user))return Results.NotFound();
   return Results.Text(await signin.MakePasskeyCreationOptionsAsync(new(){Id=user,Name=user+"@example.invalid",DisplayName="合成 追加者"}),"application/json");
  });
  app.MapPost("/fixture/account-passkey/create",async(string user,HttpContext c,IAntiforgery csrf,SignInManager<ApplicationUser> signin,UserManager<ApplicationUser> users)=>{
   await csrf.ValidateRequestAsync(c);
   if(!KnownUser(user))return Results.NotFound();
   using var reader=new StreamReader(c.Request.Body);var json=await reader.ReadToEndAsync();
   var result=await signin.PerformPasskeyAttestationAsync(json);
   if(!result.Succeeded)return Results.BadRequest();
   result.Passkey.Name="最初の鍵";
   var added=await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(user))!,result.Passkey);
   return added.Succeeded?Results.Ok():Results.BadRequest();
  });
 }
 if(adminUsers||setup){
  // 製品の読み取り投影（全体管理者だけ。毎回DBで現在権限を確認）。製品の Runtime/AdminUsersReader.cs と同じソースで、検査用の差し替えはしない。
  app.MapGet("/api/ui/admin/users",(HttpContext c,ApplicationDbContext db,Microsoft.Extensions.Options.IOptions<IdentityOptions> i)=>Sem.Web.Runtime.AdminUsersReader.Respond(c,db,i,0));
  app.MapGet("/api/ui/admin/users/page/{page:int}",(HttpContext c,ApplicationDbContext db,Microsoft.Extensions.Options.IOptions<IdentityOptions> i,int page)=>Sem.Web.Runtime.AdminUsersReader.Respond(c,db,i,page));
  // 招待台帳の合成スタブ（製品の招待管理者の読み取りは Sem.InvitationAdministration.Checks と実製品ホストの検査で別に確認する。ここでは台帳が同じ画面に並ぶことだけを成立させる）。
  app.MapGet("/api/ui/administration/invitations",async(HttpContext c,UserManager<ApplicationUser> users)=>{
   if(c.User.Identity?.IsAuthenticated!=true)return Results.Unauthorized();
   var user=await users.FindByIdAsync(c.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
   if(user is null)return Results.Unauthorized();
   return user.IsAdmin?Results.Json(new{actorId=user.Id,siteName="合成の検査ホスト",page=0,moreRequests=false,moreLinks=false,requests=Array.Empty<object>(),links=Array.Empty<object>()}):Results.StatusCode(403);
  });
 }
 if(accountEmail){
  // 最後の確認リンク（?change=）と、宛先ごとの全件名（通知メールの記録）。to＝宛先アドレス、contains＝本文に含まれる文字列の送信数を数える。
  app.MapGet("/fixture/email-change-mail",(string to,string? contains)=>{
   var m=joinMail.Last(MailRecorder.Change,to);var all=joinMail.For(to);
   return Results.Json(new{count=all.Subjects.Length,link=m.Link,subjects=all.Subjects,containing=contains is null?(int?)null:joinMail.CountContaining(to,contains)});
  });
  app.MapPost("/fixture/email-change-expire",async(string user,string what,ApplicationDbContext db)=>{
   if(!AccountEmailFixture.Known(user)||what is not("link" or "challenge"))return Results.NotFound();
   await AccountEmailFixture.Expire(db,user,what);return Results.Ok();
  });
  app.MapGet("/fixture/email-change-state",async(string user,ApplicationDbContext db,UserManager<ApplicationUser> users)=>{
   var state=AccountEmailFixture.Known(user)||user==AccountEmailFixture.HolderId?await AccountEmailFixture.State(db,users,user):null;
   return state is null?Results.NotFound():Results.Json(state);
  });
  // 利用者IDからメールを引く代わりに、アドレスから内部ユーザーIDを返す（変更後にIDが不変なことの検査用）。
  app.MapGet("/fixture/email-change-find",async(string email,UserManager<ApplicationUser> users)=>{
   var user=await users.FindByEmailAsync(email);return Results.Json(new{id=user?.Id});
  });
 }
 if(recovery){
  // 最後の復旧リンク（#/account/recovery?token=）と、宛先ごとの全件名。to＝宛先アドレス。
  app.MapGet("/fixture/recovery-mail",(string to)=>{
   var m=joinMail.Last(MailRecorder.Recovery,to);var all=joinMail.For(to);
   return Results.Json(new{count=all.Subjects.Length,link=m.Link,subjects=all.Subjects});
  });
  app.MapPost("/fixture/recovery-expire",async(string user,string what,ApplicationDbContext db)=>{
   if(!RecoveryFixture.Known(user)&&!AdminUsersFixture.Known(user)||what is not("link" or "grant"))return Results.NotFound();
   await RecoveryFixture.Expire(db,user,what);return Results.Ok();
  });
  app.MapPost("/fixture/recovery-tamper",async(string user,string what,ApplicationDbContext db)=>{
   if(!RecoveryFixture.Known(user)&&!AdminUsersFixture.Known(user)||what is not("email" or "stamp"))return Results.NotFound();
   await RecoveryFixture.Tamper(db,user,what);return Results.Ok();
  });
  // ホスト緊急復旧の準備。運用者コマンドが内部で呼ぶ HostEmergencyOperator.IssueAsync を直接呼ぶ（コマンド本体はブラウザー検査から呼べないため）。
  app.MapPost("/fixture/recovery-host-prepare",async(string user,bool? reissue,HttpContext c,ApplicationDbContext db,ISemEmailSender mail)=>
   RecoveryFixture.Known(user)&&user!=RecoveryFixture.AdminId?Results.Json(await RecoveryFixture.Prepare(db,mail,$"https://localhost:{port}",user,reissue==true,c.RequestAborted)):Results.NotFound());
  app.MapGet("/fixture/recovery-state",async(string user,ApplicationDbContext db,UserManager<ApplicationUser> users)=>
   RecoveryFixture.Known(user)||AdminUsersFixture.Known(user)?Results.Json(await RecoveryFixture.State(db,users,user)):Results.NotFound());
 }
 if(setup){
  // 運用者の発行は、運用者コマンドが内部で呼ぶ PrivilegedSetupOperator.IssueAsync を直接呼ぶ（コマンド本体はブラウザー検査から呼べないため）。公開APIにはこの経路が無い。
  app.MapPost("/fixture/setup-issue",async(string email,string? name,bool? reissue,HttpContext c,ApplicationDbContext db,ISemEmailSender mail)=>
   Results.Json(await SetupFixture.Issue(db,mail,$"https://localhost:{port}",email,name??"合成 特権管理者",reissue==true,c.RequestAborted)));
  // 端末表示の模擬（--link-to-terminal）。メールは送らず、運用者の端末に出るはずのリンクを返す（検査専用。製品の公開APIにこの経路は無い）。
  if(setupMail)app.MapPost("/fixture/setup-issue-terminal",async(string email,string? name,bool? reissue,HttpContext c,ApplicationDbContext db)=>
   Results.Json(await SetupFixture.IssueTerminal(db,$"https://localhost:{port}",email,name??"合成 特権管理者",reissue==true,c.RequestAborted)));
  app.MapGet("/fixture/setup-mail",(string to)=>{
   var m=joinMail.Last(MailRecorder.Setup,to);var all=joinMail.For(to);
   return Results.Json(new{count=all.Subjects.Length,link=m.Link});
  });
  app.MapPost("/fixture/setup-expire",async(ApplicationDbContext db)=>{await SetupFixture.Expire(db);return Results.Ok();});
  app.MapPost("/fixture/setup-foreign-token",async(string purpose,ApplicationDbContext db)=>{
   var raw=await SetupFixture.ForeignToken(db,purpose);return raw is null?Results.NotFound():Results.Json(new{token=raw});
  });
  app.MapPost("/fixture/setup-seed-user",async(string key,UserManager<ApplicationUser> users)=>{await SetupFixture.SeedUser(users,key);return Results.Ok();});
  app.MapGet("/fixture/setup-state",async(ApplicationDbContext db,UserManager<ApplicationUser> users)=>Results.Json(await SetupFixture.State(db,users)));
 }
 if(accountPasskey){
  // 最後の確認リンク（Last）と、宛先ごとの全件名（通知メールの記録）。
  app.MapGet("/fixture/account-passkey-mail",(string user)=>{
   if(!AccountPasskeyFixture.Known(user))return Results.NotFound();
   var m=joinMail.Last(MailRecorder.Addition,AccountPasskeyFixture.EmailOfId(user));var all=joinMail.For(AccountPasskeyFixture.EmailOfId(user));
   return Results.Json(new{count=all.Subjects.Length,link=m.Link,to=m.To,subjects=all.Subjects});
  });
  app.MapPost("/fixture/account-passkey-expire",async(string user,string what,ApplicationDbContext db)=>{
   if(!AccountPasskeyFixture.Known(user)||what is not("link" or "registration"))return Results.NotFound();
   await AccountPasskeyFixture.Expire(db,user,what);return Results.Ok();
  });
  app.MapGet("/fixture/account-passkey-state",async(string user,ApplicationDbContext db,UserManager<ApplicationUser> users)=>
   AccountPasskeyFixture.Known(user)?Results.Json(await AccountPasskeyFixture.State(db,users,user)):Results.NotFound());
 }
 if(mailFx is not null){
  // 偽SMTP（a／b／c）が最後に受け取ったメールの件数・宛先・検証リンク。停止（b）は巻き戻し演習の「切替先を止める」用。
  app.MapGet("/fixture/mail-settings/last",(string server)=>mailFx.Server(server) is {} s?Results.Json(MailSettingsFixture.Last(s)):Results.NotFound());
  app.MapPost("/fixture/mail-settings/environment",(bool on)=>{mailFx.EnvironmentConfigured=on;return Results.Ok();});
  app.MapPost("/fixture/mail-settings/stop",async(string server)=>{if(mailFx.Server(server) is not {} s)return Results.NotFound();await s.DisposeAsync();return Results.Ok();});
  // 偽SMTPが認証で受け取った値と期待値の一致（値そのものは返さない）。
  app.MapGet("/fixture/mail-settings/auth",(string server,string expectUser,string expectPassword)=>mailFx.Server(server) is {} s?Results.Json(new{userMatches=s.AuthUser==expectUser,passwordMatches=s.AuthPassword==expectPassword,connections=s.Connections}):Results.NotFound());
 }
 app.MapPost("/fixture/join-expire",async(string email,ApplicationDbContext db)=>{await JoinFixture.ExpireTickets(db,email);return Results.Ok();});
 app.MapGet("/fixture/join-state",async(string email,string? invite,ApplicationDbContext db,UserManager<ApplicationUser> users)=>{
  var user=await users.FindByEmailAsync(email);
  var uses=invite is null?(int?)null:(await db.Invitations.AsNoTracking().SingleAsync(i=>i.Id=="fixture-"+invite)).Uses;
  return Results.Json(new{exists=user is not null,enabled=user?.Enabled,emailConfirmed=user?.EmailConfirmed,passkeys=user is null?0:(await users.GetPasskeysAsync(user)).Count,inviteUses=uses});
 });
}
app.MapPost("/fixture/create-options",async(HttpContext c,IAntiforgery csrf,UserManager<ApplicationUser> users,SignInManager<ApplicationUser> signin)=>{
 await csrf.ValidateRequestAsync(c);
 return Results.Text(await signin.MakePasskeyCreationOptionsAsync(new(){Id="synthetic-user",Name="synthetic@example.invalid",DisplayName="合成管理者"}),"application/json");
});
app.MapPost("/fixture/create",async(HttpContext c,IAntiforgery csrf,UserManager<ApplicationUser> users,SignInManager<ApplicationUser> signin)=>{
 await csrf.ValidateRequestAsync(c);
 using var reader=new StreamReader(c.Request.Body);var json=await reader.ReadToEndAsync();
 var result=await signin.PerformPasskeyAttestationAsync(json);
 if(!result.Succeeded)return Results.BadRequest();
 var added=await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync("synthetic-user"))!,result.Passkey);
 return added.Succeeded?Results.Ok():Results.BadRequest();
});
app.MapPost("/fixture/change/{action}",async(string action,HttpContext c,IAntiforgery csrf,ApplicationDbContext db,UserManager<ApplicationUser> users)=>{
 await csrf.ValidateRequestAsync(c);var user=(await users.FindByIdAsync("synthetic-user"))!;
 if(action=="disable")user.Enabled=false;
 else if(action=="enable")user.Enabled=true;
 else if(action=="unconfirm")user.EmailConfirmed=false;
 else if(action=="confirm")user.EmailConfirmed=true;
 else if(action=="stamp")await users.UpdateSecurityStampAsync(user);
 else if(action=="revoke"){
  var session=AuthenticationSession.SingleClaim(c.User,AuthenticationSession.SessionClaim);
  if(session is null)return Results.Unauthorized();
  db.RevokedAuthSessions.Add(new RevokedAuthSession{TokenHash=AuthenticationSession.Hash(session),UserId=user.Id,RevokedAt=DateTimeOffset.UtcNow.ToString("O")});
 }else return Results.BadRequest();
 await db.SaveChangesAsync();return Results.Ok();
});
await app.RunAsync();
