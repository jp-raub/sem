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
var joinMail=new JoinMailRecorder();
var builder=WebApplication.CreateBuilder(args);
if(join){
 if(Environment.GetEnvironmentVariable("SEM_JOIN_FIXTURE_MAIL")=="disabled")builder.Services.AddSingleton<ISemEmailSender,DisabledEmailSender>();
 else builder.Services.AddSingleton<ISemEmailSender>(joinMail);
}
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k=>{k.Listen(IPAddress.Loopback,port,l=>l.UseHttps(certificate));k.Listen(IPAddress.Loopback,port+1);});
builder.Services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite("Data Source="+Path.Combine(directory,"synthetic.db")));
builder.Services.AddSemNativeAuthentication(new AuthenticationSettings($"https://localhost:{port}",Path.Combine(directory,"keys"),Environment.GetEnvironmentVariable("SEM_AUTH_FIXTURE_TRUST_LOOPBACK")=="1"?[IPAddress.Loopback]:[]));
// stamp再生成を毎要求で発生させ、session claimの継承を回帰する。
builder.Services.Configure<SecurityStampValidatorOptions>(o=>o.ValidationInterval=TimeSpan.Zero);
var app=builder.Build();
using(var scope=app.Services.CreateScope()){
 var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();await SqliteStorageInitializer.InitializeAsync(db);
 var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
 if(!resume){
 var created=await users.CreateAsync(new ApplicationUser{Id="synthetic-user",UserName="synthetic@example.invalid",Email="synthetic@example.invalid",EmailConfirmed=true,Enabled=true,IsAdmin=true,DisplayName="合成管理者"});
 if(!created.Succeeded)throw new InvalidOperationException("合成ユーザー作成失敗");
 if(join)await JoinFixture.Seed(db);
 if(Environment.GetEnvironmentVariable("SEM_EVENT_LIST_FIXTURE")=="1"){var user=(await users.FindByIdAsync("synthetic-user"))!;user.IsAdmin=false;await users.UpdateAsync(user);await EventListFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_EVENT_DETAIL_FIXTURE")=="1")await EventDetailFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_PROFILE_FIXTURE")=="1")await ProfileFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_MESSAGE_FIXTURE")=="1")await MessageFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_INVITATION_FIXTURE")=="1")await InvitationFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_NOTIFICATION_FIXTURE")=="1")await NotificationFixture.Seed(db);if(Environment.GetEnvironmentVariable("SEM_PUBLIC_ANSWER_FIXTURE")=="1")await PublicAnswerFixture.Seed(db);}
 }else if((await users.FindByIdAsync("synthetic-user"))?.Email!="synthetic@example.invalid")throw new InvalidOperationException("合成人物が一致しません");
}
app.UseSemNativeAuthentication();
app.MapSemNativeAuthentication();
if(!join)app.MapGet("/",()=>Results.Content("<!doctype html><html lang=ja><title>隔離認証検証</title><body>合成認証器の検証専用ホスト</body></html>","text/html"));
else{
 var ui=Environment.GetEnvironmentVariable("SEM_JOIN_FIXTURE_UI")??throw new InvalidOperationException("製品UIの配布物を指定してください");
 var wwwroot=Path.Combine(ui,"wwwroot");var productUi=Path.Combine(ui,"ProductUI");
 if(!File.Exists(Path.Combine(wwwroot,"index.html"))||!Directory.Exists(productUi))throw new InvalidOperationException("製品UIの配布物が見つかりません");
 // 製品Program.csのIndex()と同じ変換（demo scriptとdemo-barを除き、ProductUIのscriptを足す）。同一性はブラウザー検査が製品ホストの出力と比べる。
 string[] scripts=["invitation-administration-view","notification-view","invitation-view","message-view","appearance-view","account-view","profile-view","event-view","registration-view","authentication"];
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
 app.MapGet("/fixture/join-mail",()=>{var m=joinMail.Last();return Results.Json(new{count=m.Count,link=m.Link,to=m.To});});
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
