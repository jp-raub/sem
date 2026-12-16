using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Core;
int checks=0;
void Check(bool value,string name){if(!value)throw new Exception(name);checks++;}
var dir=Path.Combine(Path.GetTempPath(),"sem-auth-checks-"+Guid.NewGuid().ToString("N"));
var settings=new AuthenticationSettings("https://auth.example.invalid:8443/",dir);
Check(settings.PublicOrigin=="https://auth.example.invalid:8443","Origin正規化");
Check(settings.RelyingPartyId=="auth.example.invalid","RPにportを含めない");
foreach(var origin in new[]{"", "http://auth.example.invalid", "https://user:secret@auth.example.invalid", "https://auth.example.invalid/path", "https://auth.example.invalid?", "https://auth.example.invalid#", "https://auth.example.invalid\n", "https://auth.example.invalid:99999", "https://auth.example.invalid\\evil"}){
 bool rejected=false;try{new AuthenticationSettings(origin,dir);}catch(ArgumentException e){rejected=e.Message=="SEM_AUTH_INVALID_ORIGIN";}
 Check(rejected,"不正Origin拒否・値を含まない診断");
}
bool relativeRejected=false;try{new AuthenticationSettings(settings.PublicOrigin,"relative");}catch(ArgumentException){relativeRejected=true;}Check(relativeRejected,"相対鍵領域拒否");
using var connection=new SqliteConnection("Data Source=:memory:");await connection.OpenAsync();
var services=new ServiceCollection();services.AddLogging(o=>o.SetMinimumLevel(LogLevel.None));
services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite(connection));
services.AddSemNativeAuthentication(settings);
await using var provider=services.BuildServiceProvider();
var forwarding=provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
Check(forwarding.ForwardedHeaders==ForwardedHeaders.None,"指定なしはプロキシを一切信頼しない");
var proxies=new ServiceCollection();proxies.AddLogging();proxies.AddSemNativeAuthentication(new AuthenticationSettings(settings.PublicOrigin,dir,[IPAddress.Loopback]));
using(var proxyProvider=proxies.BuildServiceProvider()){
 var p=proxyProvider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
 Check(p.KnownProxies.SequenceEqual(new[]{IPAddress.Loopback}) && p.KnownIPNetworks.Count==0 && p.ForwardLimit==1,"信頼プロキシ限定・一段");
}
// 信頼プロキシのCIDR（TrustedProxyList）。単体IPはKnownProxies、CIDRはKnownIPNetworksへ。診断は固定語だけ。
{
 var (single,singleNets)=TrustedProxyList.Parse("192.0.2.10");
 Check(single.SequenceEqual(new[]{IPAddress.Parse("192.0.2.10")}) && singleNets.Count==0,"信頼プロキシ：単体IP");
 var (cidrIps,cidrNets)=TrustedProxyList.Parse("172.18.0.0/16");
 Check(cidrIps.Count==0 && cidrNets.SequenceEqual(new[]{System.Net.IPNetwork.Parse("172.18.0.0/16")}),"信頼プロキシ：CIDR");
 var (mixIps,mixNets)=TrustedProxyList.Parse(" 192.0.2.10 , 10.0.0.0/8,fd00::/8, 2001:db8::1 ,2001:db8:1::/48");
 Check(mixIps.SequenceEqual(new[]{IPAddress.Parse("192.0.2.10"),IPAddress.Parse("2001:db8::1")}) &&
  mixNets.SequenceEqual(new[]{System.Net.IPNetwork.Parse("10.0.0.0/8"),System.Net.IPNetwork.Parse("fd00::/8"),System.Net.IPNetwork.Parse("2001:db8:1::/48")}),"信頼プロキシ：混在・IPv6");
 Check(TrustedProxyList.Parse("192.0.2.10/32").Networks.Single().PrefixLength==32 && TrustedProxyList.Parse("2001:db8::1/128").Networks.Single().PrefixLength==128,"信頼プロキシ：最長プレフィックス");
 foreach(var bad in new[]{"0.0.0.0/0","2.0.0.0/7","::/0","fc00::/7","2000::/3","10.0.0.1/8","172.18.0.1/16","fd00::1/8","10.0.0.0/33","2001:db8::/129","10.0.0.0/","10.0.0.0/-1","10.0.0.0/+8","10.0.0.0/ 8","10.0.0.0/8/8","10.0.0.0/abc","10.0.0.0/0008","/8","fe80::%1/64","","192.0.2.10,","192.0.2.10,,10.0.0.0/8"," , ","192.0.2.10,192.0.2.10","10.0.0.0/8,10.0.0.0/8","fd00::/8,FD00::/8","not-ip","not-ip/8"}){
  var rejectedProxy=false;
  try{TrustedProxyList.Parse(bad);}catch(ArgumentException e){rejectedProxy=e.Message==TrustedProxyList.InvalidDiagnostic;}
  Check(rejectedProxy,"信頼プロキシ拒否・固定語 ["+bad+"]");
 }
 var ctorRejected=0;
 foreach(var (ips,nets) in new (IPAddress[],System.Net.IPNetwork[])[]{([], [new System.Net.IPNetwork(IPAddress.Any,0)]),([], [new System.Net.IPNetwork(IPAddress.IPv6Any,7)]),([IPAddress.Loopback,IPAddress.Loopback],[]),([], [System.Net.IPNetwork.Parse("10.0.0.0/8"),System.Net.IPNetwork.Parse("10.0.0.0/8")])})
  try{new AuthenticationSettings(settings.PublicOrigin,dir,ips,nets);}catch(ArgumentException e) when (e.Message==TrustedProxyList.InvalidDiagnostic){ctorRejected++;}
 Check(ctorRejected==4,"AuthenticationSettings も過大範囲・重複を拒否");
 var cidrServices=new ServiceCollection();cidrServices.AddLogging();
 cidrServices.AddSemNativeAuthentication(new AuthenticationSettings(settings.PublicOrigin,dir,mixIps,mixNets));
 using(var cidrProvider=cidrServices.BuildServiceProvider()){
  var c=cidrProvider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
  Check(c.KnownProxies.SequenceEqual(mixIps) && c.KnownIPNetworks.SequenceEqual(mixNets) && c.ForwardLimit==1 &&
   c.ForwardedHeaders==(ForwardedHeaders.XForwardedFor|ForwardedHeaders.XForwardedProto),"信頼プロキシ適用：KnownProxies／KnownIPNetworks・一段");
 }
 var netOnly=new ServiceCollection();netOnly.AddLogging();
 netOnly.AddSemNativeAuthentication(new AuthenticationSettings(settings.PublicOrigin,dir,null,cidrNets));
 using(var netProvider=netOnly.BuildServiceProvider()){
  var n=netProvider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
  Check(n.KnownProxies.Count==0 && n.KnownIPNetworks.SequenceEqual(cidrNets) && n.ForwardLimit==1 && n.ForwardedHeaders!=ForwardedHeaders.None,"CIDRだけでも転送を信頼（既定のloopbackは残さない）");
 }
 var direct=new ForwardedHeadersOptions();TrustedProxyList.Apply(direct,new AuthenticationSettings(settings.PublicOrigin,dir));
 Check(direct.ForwardedHeaders==ForwardedHeaders.None && direct.KnownProxies.Count==0 && direct.KnownIPNetworks.Count==0 && direct.ForwardLimit==1,"未指定は既定のloopbackも含め一切信頼しない");
}
var cookie=provider.GetRequiredService<IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
Check(cookie.Cookie.Name=="__Host-SEM-Auth" && cookie.Cookie.HttpOnly && cookie.Cookie.SecurePolicy==Microsoft.AspNetCore.Http.CookieSecurePolicy.Always && cookie.Cookie.Path=="/","旧Cookie名・安全属性互換");
Check(provider.GetRequiredService<IOptions<Microsoft.AspNetCore.DataProtection.DataProtectionOptions>>().Value.ApplicationDiscriminator=="SEM.ExternalTest","旧Data Protection用途分離名互換");
var identity=provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
Check(identity.Stores.SchemaVersion==IdentitySchemaVersions.Version3,"Identity schema3互換");
Check(provider.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value.UserVerificationRequirement=="required","ユーザー検証必須");
Check(provider.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value.ResidentKeyRequirement=="required","discoverable鍵必須（設定値）");
await using(var rkScope=provider.CreateAsyncScope()){
 await rkScope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
 var rkHttp=new DefaultHttpContext{RequestServices=rkScope.ServiceProvider};
 rkScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext=rkHttp;
 // 招待登録・パスキー追加・復旧・特権初期設定はすべてこの実装（IPasskeyEnrollment）経由で登録optionsを作る。
 var rkEnrollment=rkScope.ServiceProvider.GetRequiredService<IPasskeyEnrollment>();
 var rkJson=await rkEnrollment.CreateOptionsAsync(new PasskeyUserEntity{Id="rk-user",Name="rk@example.invalid",DisplayName="rk"});
 using var rkDoc=System.Text.Json.JsonDocument.Parse(rkJson);var rkSel=rkDoc.RootElement.GetProperty("authenticatorSelection");
 Check(rkSel.GetProperty("residentKey").GetString()=="required" && rkSel.GetProperty("requireResidentKey").GetBoolean() && rkSel.GetProperty("userVerification").GetString()=="required","登録optionsはresidentKey=required・requireResidentKey=true・UV必須");
}
Check(AuthenticationSession.Hash("abc")=="BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD","旧大文字ハッシュ互換");
Check(AuthenticationSession.NewSession().Length==64 && AuthenticationSession.NewSession()!=AuthenticationSession.NewSession(),"ランダムなセッション");
ClaimsPrincipal Principal(string id="actor", string stamp="stamp",string? session="session"){
 var claims=new List<Claim>{new(identity.ClaimsIdentity.UserIdClaimType,id),new(identity.ClaimsIdentity.SecurityStampClaimType,stamp)};
 if(session is not null)claims.Add(new(AuthenticationSession.SessionClaim,session));
 return new(new ClaimsIdentity(claims,"synthetic"));
}
var original=Principal();var refresh=Principal(session:null);
AuthenticationSession.PreserveBinding(original,refresh,identity);Check(AuthenticationSession.SingleClaim(refresh,AuthenticationSession.SessionClaim)=="session","stamp更新後も一意session保持");
foreach(var next in new[]{Principal(id:"other",session:null),Principal(stamp:"changed",session:null),new ClaimsPrincipal(new ClaimsIdentity())}){
 AuthenticationSession.PreserveBinding(original,next,identity);Check(!next.HasClaim(c=>c.Type==AuthenticationSession.SessionClaim),"別ID・stamp・未認証へ転用しない");
}
var duplicated=Principal();((ClaimsIdentity)duplicated.Identity!).AddClaim(new(AuthenticationSession.SessionClaim,"other"));
refresh=Principal(session:null);AuthenticationSession.PreserveBinding(duplicated,refresh,identity);Check(!refresh.HasClaim(c=>c.Type==AuthenticationSession.SessionClaim),"重複sessionを継承しない");
await using var scope=provider.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
await SqliteStorageInitializer.InitializeAsync(db);
var user=new ApplicationUser{Id="actor",UserName="synthetic@example.invalid",Email="synthetic@example.invalid",Enabled=true,EmailConfirmed=true,SecurityStamp="stamp",DisplayName="合成人物"};db.Users.Add(user);await db.SaveChangesAsync();
Check(await AuthenticationSession.ValidAsync(db,original,identity),"現在の有効セッション");
foreach(var principal in new[]{Principal(id:"missing"),Principal(stamp:"old"),Principal(session:null),duplicated,new ClaimsPrincipal(new ClaimsIdentity())}) Check(!await AuthenticationSession.ValidAsync(db,principal,identity),"無効なbinding拒否");
user.Enabled=false;await db.SaveChangesAsync();Check(!await AuthenticationSession.ValidAsync(db,original,identity),"無効化直後拒否");
user.Enabled=true;user.EmailConfirmed=false;await db.SaveChangesAsync();Check(!await AuthenticationSession.ValidAsync(db,original,identity),"メール未確認拒否");
user.EmailConfirmed=true;await db.SaveChangesAsync();
db.RevokedAuthSessions.Add(new RevokedAuthSession{TokenHash=AuthenticationSession.Hash("session"),UserId="actor",RevokedAt="2026-01-01T00:00:00Z"});await db.SaveChangesAsync();
Check(!await AuthenticationSession.ValidAsync(db,original,identity),"失効テーブルの旧形式hashで即時拒否");
Check(await AuthenticationSession.ValidAsync(db,Principal(session:"another"),identity),"他sessionは巻き添えにしない");
var clock=new TestClock();var attempts=new LoginAttemptStore(clock);
var attempt=attempts.Issue("challenge")!;
Check(attempts.Consume(attempt,"challenge"),"一回限りのchallenge消費");
Check(!attempts.Consume(attempt,"challenge"),"同じCookieと署名の再送拒否");
attempt=attempts.Issue("original")!;Check(!attempts.Consume(attempt,"different"),"別challengeへの転用拒否");
Check(!attempts.Consume(attempt,"original"),"失敗した試行も再使用不可");
attempt=attempts.Issue("expired")!;clock.Now+=LoginAttemptStore.Lifetime;
Check(!attempts.Consume(attempt,"expired"),"期限ちょうどで拒否");
attempt=attempts.Issue("parallel")!;
var consumed=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>attempts.Consume(attempt,"parallel"))));
Check(consumed.Count(x=>x)==1,"8並行要求で消費1件だけ");
Check(Enumerable.Range(0,4096).All(_=>attempts.Issue("capacity") is not null),"有界store投入");
Check(attempts.Issue("overflow") is null,"上限時は拒否・無制限メモリ増加なし");
clock.Now+=LoginAttemptStore.Lifetime;Check(attempts.Issue("after-expiration") is not null,"期限切れ回収");
// 平文HTTPの稼働確認（sem-cd）：/health/live・/health/ready のGET／HEADだけHTTPS・Host検査を免除し、他は従来どおり400。
{
 var hdir=Path.Combine(dir,"health");Directory.CreateDirectory(hdir);
 var port=((IPEndPoint)new Func<IPEndPoint>(()=>{var l=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);l.Start();var e=(IPEndPoint)l.LocalEndpoint;l.Stop();return e;})()).Port;
 var wb=WebApplication.CreateBuilder(new WebApplicationOptions{ContentRootPath=hdir});
 wb.Logging.ClearProviders();
 wb.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,port));
 wb.Services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite("Data Source="+Path.Combine(hdir,"health.db")));
 wb.Services.AddSemNativeAuthentication(new AuthenticationSettings(settings.PublicOrigin,Path.Combine(hdir,"keys"),[IPAddress.Loopback]));
 var wa=wb.Build();
 wa.UseSemNativeAuthentication();
 wa.MapSemNativeAuthentication();
 // 製品Program.csと同じ形（ready準備前は503）。ルーティングは大文字小文字を区別しないため、免除側の厳密比較を検査する。
 wa.MapGet("/health/live",()=>Results.Json(new{status="live"}));
 wa.MapGet("/health/ready",(HttpContext c)=>c.Request.Query.Count>0?Results.BadRequest():Results.StatusCode(503));
 wa.MapGet("/api/version",()=>Results.Json(new{version="synthetic"}));
 wa.MapGet("/",()=>Results.Text("ui"));
 await wa.StartAsync();
 try{
  using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){BaseAddress=new Uri("http://127.0.0.1:"+port)};
  async Task<HttpResponseMessage> Send(string method,string path,bool proxied=false,string host="mismatch.example.invalid"){
   using var r=new HttpRequestMessage(new HttpMethod(method),new Uri("http://127.0.0.1:"+port+path));
   r.Headers.Host=proxied?"auth.example.invalid:8443":host;
   if(proxied)r.Headers.Add("X-Forwarded-Proto","https");
   if(method=="POST")r.Content=new StringContent("");
   var res=await http.SendAsync(r,HttpCompletionOption.ResponseHeadersRead);return res;
  }
  void NoStore(HttpResponseMessage r,string name){Check(r.Headers.CacheControl?.NoStore==true && r.Headers.Pragma.ToString()=="no-cache" && r.Headers.GetValues("X-Content-Type-Options").Single()=="nosniff" && r.Headers.GetValues("Referrer-Policy").Single()=="no-referrer",name+"：既存ヘッダー付与");}
  var live=await Send("GET","/health/live");Check(live.StatusCode==HttpStatusCode.OK && await live.Content.ReadAsStringAsync()=="{\"status\":\"live\"}","平文HTTP・Host不一致の/health/liveは200・固定JSON");NoStore(live,"live");
  var head=await Send("HEAD","/health/live");Check(head.StatusCode==HttpStatusCode.MethodNotAllowed,"HEADの/health/liveは検査を通る（MapGetはGETのみのためルーティングの405・400ではない）");NoStore(head,"live HEAD");
  var ready=await Send("GET","/health/ready");Check(ready.StatusCode==HttpStatusCode.ServiceUnavailable,"平文HTTPの/health/readyは検査を通り準備前503（400ではない）");NoStore(ready,"ready");
  Check((await Send("HEAD","/health/ready")).StatusCode==HttpStatusCode.MethodNotAllowed,"HEADの/health/readyも検査を通る（ルーティングの405）");
  Check((await Send("GET","/health/ready?x=1")).StatusCode==HttpStatusCode.BadRequest,"/health/ready?x=1は既存仕様の400");
  foreach(var path in new[]{"/api/version","/api/auth/session","/api/auth/csrf","/","/about","/health/live/","/health/liveX","/health/Live","/HEALTH/LIVE","/health/ready/","/health","/health/live/x","//health/live","/health/live%2F"}){
   var r=await Send("GET",path);Check(r.StatusCode==HttpStatusCode.BadRequest,"平文HTTPの"+path+"は従来どおり400");NoStore(r,path);
  }
  foreach(var method in new[]{"POST","PUT","DELETE","OPTIONS"})foreach(var path in new[]{"/health/live","/health/ready"})Check((await Send(method,path)).StatusCode==HttpStatusCode.BadRequest,method+" "+path+"は従来どおり400");
  // Hostが公開Originと一致していても、転送HTTPSでなければ（平文）従来どおり400。
  Check((await Send("GET","/api/version",host:"auth.example.invalid:8443")).StatusCode==HttpStatusCode.BadRequest,"Host一致でも平文の/api/versionは400");
  // 信頼プロキシ経由HTTPS＋Host一致は従来どおり通る（API・UI・ヘルス）。
  Check((await Send("GET","/api/version",proxied:true)).StatusCode==HttpStatusCode.OK,"プロキシ経由HTTPSの/api/versionは200");
  Check((await Send("GET","/",proxied:true)).StatusCode==HttpStatusCode.OK,"プロキシ経由HTTPSのUIは200");
  Check((await Send("GET","/health/live",proxied:true)).StatusCode==HttpStatusCode.OK,"プロキシ経由HTTPSの/health/liveは200");
  var proxiedReady=await Send("GET","/health/ready",proxied:true);Check(proxiedReady.StatusCode==HttpStatusCode.ServiceUnavailable,"プロキシ経由HTTPSの/health/readyは従来どおり");NoStore(proxiedReady,"proxied ready");
  // プロキシ経由でもHost不一致なら従来どおり400。
  using(var bad=new HttpRequestMessage(HttpMethod.Get,"/api/version")){bad.Headers.Host="mismatch.example.invalid";bad.Headers.Add("X-Forwarded-Proto","https");Check((await http.SendAsync(bad)).StatusCode==HttpStatusCode.BadRequest,"プロキシ経由でもHost不一致の/api/versionは400");}
 } finally { await wa.StopAsync(); await wa.DisposeAsync(); }
}
try{Directory.Delete(dir,true);}catch(IOException){}
checks+=await EmaillessLoginChecks.RunAsync();
checks+=await LoginOptionsNoEnumerationChecks.RunAsync();
checks+=await BoundActionReauthChecks.RunAsync(); // 対象に束縛するパスキー再認証（T57 PR③a）
Console.WriteLine($"認証基盤: {checks}検査成功。合成メモリDBのみ・実配置の有効化を示す検査ではありません。");
sealed class TestClock : TimeProvider {
 public DateTimeOffset Now {get;set;}=DateTimeOffset.Parse("2026-01-01T00:00:00Z");
 public override DateTimeOffset GetUtcNow()=>Now;
}
