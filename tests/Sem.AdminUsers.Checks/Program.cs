using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
int checks=0;void Check(bool ok,string label){if(!ok)throw new Exception(label);checks++;}
// サービス管理のアカウント表（WP05 PR④b）の読み取り投影。合成データのメモリ外一時SQLiteだけを使い、実DB・鍵・volumeには触れない。
var file=Path.Combine(Path.GetTempPath(),"sem-admin-users-"+Guid.NewGuid().ToString("N")+".db");
try{
 var services=new ServiceCollection();services.AddLogging();services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite("Data Source="+file));services.AddIdentityCore<ApplicationUser>(o=>o.Stores.SchemaVersion=IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();await using var provider=services.BuildServiceProvider();await using var scope=provider.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();await SqliteStorageInitializer.InitializeAsync(db);
 var identity=new IdentityOptions();
 ClaimsPrincipal Who(string id,string stamp="stamp",bool duplicate=false,string? session="session",bool role=true)=>new(new ClaimsIdentity(new[]{new Claim(identity.ClaimsIdentity.UserIdClaimType,id),new Claim(identity.ClaimsIdentity.SecurityStampClaimType,stamp)}.Concat(role?[new Claim(ClaimTypes.Role,"ServiceAdmin")]:[]).Concat(session==null?[]:[new Claim(AuthenticationSession.SessionClaim,session)]).Concat(duplicate?[new Claim(identity.ClaimsIdentity.UserIdClaimType,id)]:[]),"synthetic"));
 ApplicationUser Make(string id,string name,bool admin=false,bool bootstrap=false,bool enabled=true,bool confirmed=true){var u=new ApplicationUser{Id=id,UserName=id+"@example.invalid",NormalizedUserName=(id+"@example.invalid").ToUpperInvariant(),Email="PRIVATE_EMAIL_"+id+"@example.invalid",NormalizedEmail=("PRIVATE_EMAIL_"+id+"@example.invalid").ToUpperInvariant(),EmailConfirmed=confirmed,Enabled=enabled,IsAdmin=admin,Bootstrap=bootstrap,DisplayName=name,SecurityStamp="stamp",PasswordHash="PRIVATE_PASSWORD_HASH",ConcurrencyStamp="PRIVATE_CONCURRENCY"};db.Users.Add(u);return u;}
 var actor=Make("actor","<b>合成管理者</b>",admin:true);Make("plain","一般");var eventAdmin=Make("eventadmin","イベント管理者");Make("peer","全体管理者B",admin:true);Make("priv","特権",admin:true,bootstrap:true);Make("disabled","停止中",enabled:false);Make("unconfirmed","未確認",confirmed:false);
 var tail=new[]{"pending","expired","cancelled","emailconfirmed","host","completed","hostcancelled"};foreach(var k in tail)Make("t-"+k,"対象 "+k,enabled:k is "completed");
 var evt=new SessionEvent{Id="e1",Title="合成の管理イベント",Location="合成",ScheduledDate="2030-01-01T13:00:00+09:00",Description="x",AnnouncementMessage="x",ManualPhaseOverride=true,PhaseKind="Hidden",Phases=[],Admins=[new(){EventId="e1",UserId="eventadmin"}]};db.SessionEvents.Add(evt);
 await db.SaveChangesAsync();Check((await users.AddOrUpdatePasskeyAsync(actor,new([1],[11,22],DateTimeOffset.UtcNow,777,["internal"],true,true,true,[44],[55]))).Succeeded,"合成パスキー");
 var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var hash=new string('a',64);
 PasskeyRecoveryOperation Op(string user,string status,string mode="Administrator",long expires=0,bool disabledForRecovery=true)=>new(){Id="op-"+user,UserId=user,RecoveryMode=mode,ActorType=mode=="Administrator"?"Administrator":"HostOperator",ActorId=mode=="Administrator"?"actor":"host",AdminId=mode=="Administrator"?"actor":null,BackupId=mode=="Administrator"?null:hash,Reason="PRIVATE_REASON_SENTINEL",Status=status,EmailHash=hash,SecurityStamp="PRIVATE_OP_STAMP",TokenHash=hash,CreatedAt=now-60,ExpiresAt=expires==0?now+900:expires,DisabledForRecovery=disabledForRecovery,EmailVerifiedAt=status=="EmailConfirmed"?now-30:null};
 db.PasskeyRecoveryOperations.AddRange(Op("t-pending","Pending"),Op("t-expired","Pending",expires:now-10),Op("t-cancelled","Cancelled"),Op("t-emailconfirmed","EmailConfirmed"),Op("t-host","HostPrepared","HostEmergency"),Op("t-completed","Completed",disabledForRecovery:false),Op("t-hostcancelled","Cancelled","HostEmergency"));await db.SaveChangesAsync();
 Task<AdminUsersResult> Read(int page=0,ClaimsPrincipal? who=null)=>AdminUsersReader.ReadAsync(db,who??Who("actor"),identity,page);
 // ---- 認可：全体管理者以外・認証されない呼び出しは何も得られない ----
 actor.IsAdmin=false;await db.SaveChangesAsync();Check((await Read()).State=="forbidden","ServiceAdmin claimでも現DB非管理者は拒否");actor.IsAdmin=true;await db.SaveChangesAsync();
 Check((await Read(who:Who("plain"))).State=="forbidden","一般利用者は拒否");Check((await Read(who:Who("eventadmin"))).State=="forbidden","イベント管理者（全体管理者でない）は拒否");
 Check((await Read(who:new(new ClaimsIdentity()))).State=="unauthorized","匿名拒否");Check((await Read(who:Who("actor","old"))).State=="unauthorized","古いstamp拒否");Check((await Read(who:Who("actor",duplicate:true))).State=="unauthorized","多重claim拒否");
 Check((await Read(who:Who("actor",session:null))).State=="unauthorized","sessionなし（登録用・復旧用などの限定Cookie）は拒否");Check((await Read(who:Who("actor",session:null,role:false))).State=="unauthorized","役割も無い限定principalは拒否");
 // ---- 読取：DB・WAL・追跡変更なし、最小項目、秘匿 ----
 var before=File.ReadAllBytes(file);var wal=File.Exists(file+"-wal")?File.ReadAllBytes(file+"-wal"):[];var result=await Read();var v=result.View!;
 Check(result.State=="ok"&&v.ActorId=="actor"&&v.Page==0&&!v.More&&v.Users.Length==db.Users.Count(),"現DB全体管理者は全利用者を読める");
 var json=JsonSerializer.Serialize(v,JsonSerializerOptions.Web);
 foreach(var secret in new[]{"PRIVATE_EMAIL","PRIVATE_PASSWORD_HASH","PRIVATE_CONCURRENCY","PRIVATE_REASON_SENTINEL","PRIVATE_OP_STAMP","@example.invalid","SecurityStamp","PasswordHash","TokenHash","EmailHash","credentialId","publicKey"})Check(!json.Contains(secret,StringComparison.OrdinalIgnoreCase),"秘密値・メールなし "+secret);
 var names=JsonDocument.Parse(json).RootElement.GetProperty("users")[0].EnumerateObject().Select(p=>p.Name).Order().ToArray();
 Check(string.Join(",",names)=="canRecover,displayName,emailConfirmed,enabled,eventAdmin,id,isAdmin,lastLoginAt,privileged,recovery,registeredAt,self","項目は最小（メール・stamp・鍵・トークンを含まない）");
 Check(before.SequenceEqual(File.ReadAllBytes(file))&&wal.SequenceEqual(File.Exists(file+"-wal")?File.ReadAllBytes(file+"-wal"):[])&&!db.ChangeTracker.HasChanges(),"参照でDB・WAL・監査変更なし");
 AdminUserRow Row(string id)=>v.Users.Single(u=>u.Id==id);
 Check(v.Users.All(u=>u.LastLoginAt==null),"最終ログインの記録（UserLastLogins）が無い人は「不明」（null）。作成日時などで推測しない");
 db.UserLastLogins.Add(new UserLastLogin{UserId="peer",LastLoginAt=1_800_000_000});await db.SaveChangesAsync();
 var recorded=(await Read()).View!;
 Check(recorded.Users.Single(u=>u.Id=="peer").LastLoginAt==DateTimeOffset.FromUnixTimeSeconds(1_800_000_000).ToString("O")&&recorded.Users.Where(u=>u.Id!="peer").All(u=>u.LastLoginAt==null),"記録のある人だけ最終ログインを返し、他の人は「不明」のまま");
 db.UserLastLogins.RemoveRange(db.UserLastLogins);await db.SaveChangesAsync();
 Check(v.Users.All(u=>u.RegisteredAt==null),"登録完了の監査が無い人は登録日時「不明」（null）。作成日時などで推測しない");
 db.Audits.AddRange(new Audit{ActorId="plain",Action="JoinCompleted",EntityId="invitation:x",At=1_700_000_500},new Audit{ActorId="plain",Action=JoinService.CompletedAction,EntityId="invitation:y",At=1_700_000_900},new Audit{ActorId="priv",Action="PrivilegedSetupCompleted",EntityId="setup:privileged",At=1_700_000_100},new Audit{ActorId="peer",Action="OtherAction",EntityId="z",At=1_700_000_200});await db.SaveChangesAsync();
 var reg=(await Read()).View!;string R(string i)=>reg.Users.Single(u=>u.Id==i).RegisteredAt!;
 Check(R("plain")==DateTimeOffset.FromUnixTimeSeconds(1_700_000_500).ToString("O")&&R("priv")==DateTimeOffset.FromUnixTimeSeconds(1_700_000_100).ToString("O")&&reg.Users.Single(u=>u.Id=="peer").RegisteredAt==null,"登録日時は登録完了の監査のうち最も古い時刻。無関係な監査では補わない");
 db.Audits.RemoveRange(db.Audits);await db.SaveChangesAsync();
 Check(Row("actor").DisplayName=="<b>合成管理者</b>","表示名はそのまま（HTMLは画面側で文字として表示）");
 Check(Row("actor").Self&&!Row("actor").CanRecover&&Row("actor").IsAdmin,"自分自身は復旧の対象にできない");
 Check(Row("priv").Privileged&&Row("priv").IsAdmin&&!Row("priv").CanRecover,"特権アカウントは復旧の対象にできない（運用者の手順）");
 Check(Row("peer").IsAdmin&&!Row("peer").Privileged&&Row("peer").CanRecover,"全体管理者（特権でない）は対象にできる");
 Check(Row("eventadmin").EventAdmin&&!Row("eventadmin").IsAdmin&&Row("eventadmin").CanRecover&&!Row("plain").EventAdmin,"イベント管理者の種別だけを返す（イベント名・件数は返さない）");
 Check(Row("plain").Enabled&&Row("plain").EmailConfirmed&&Row("plain").CanRecover&&Row("plain").Recovery==null,"有効・メール確認済みの一般利用者は対象にできる");
 Check(!Row("disabled").Enabled&&!Row("disabled").CanRecover&&Row("disabled").Recovery==null,"別の理由で停止した利用者は対象にできない（復旧の行が無い）");
 Check(!Row("unconfirmed").EmailConfirmed&&!Row("unconfirmed").CanRecover,"メール未確認は対象にできない（メールは返さず真偽だけ）");
 Check(Row("t-pending").Recovery is{Status:"Pending",Mode:"Administrator"}&&!Row("t-pending").CanRecover&&Row("t-pending").Recovery!.OperationId=="op-t-pending","進行中（期限内のPending）は対象にできず、状態と操作Idを返す");
 Check(Row("t-expired").Recovery?.Status=="Expired"&&Row("t-expired").CanRecover,"期限切れのPendingはExpiredと表示し、再開始できる");
 Check(Row("t-cancelled").Recovery?.Status=="Cancelled"&&Row("t-cancelled").CanRecover&&!Row("t-cancelled").Enabled,"取消後は停止のまま再開始できる");
 Check(Row("t-emailconfirmed").Recovery is{Status:"EmailConfirmed",EmailConfirmed:true}&&!Row("t-emailconfirmed").CanRecover,"本人がメール確認済みの復旧は進行中");
 Check(Row("t-host").Recovery is{Status:"HostPrepared",Mode:"HostEmergency"}&&!Row("t-host").CanRecover,"運用者が準備した復旧は進行中で、この画面から開始できない");
 Check(Row("t-hostcancelled").Recovery?.Mode=="HostEmergency"&&!Row("t-hostcancelled").CanRecover,"運用者起点で終わって停止した利用者は再開始の対象でない");
 Check(Row("t-completed").Recovery==null&&Row("t-completed").Enabled&&Row("t-completed").CanRecover,"完了した復旧は表示せず、有効な利用者として対象にできる");
 // ---- 件数上限・ページング（100件）。並びは表示名→ID ----
 for(int n=0;n<110;n++)Make($"bulk-{n:000}",$"一括 {n:000}");await db.SaveChangesAsync();
 var first=(await Read()).View!;var second=(await Read(1)).View!;
 Check(first.Users.Length==100&&first.More&&first.Page==0,"最初のページは100件で続きあり");
 Check(second.Page==1&&second.Users.Length==db.Users.Count()-100&&!second.More,"次のページは残りだけで続きなし");
 Check(first.Users.Select(u=>u.Id).Intersect(second.Users.Select(u=>u.Id)).Count()==0,"ページに重複がない");
 Check(first.Users.Select(u=>u.DisplayName).SequenceEqual(first.Users.Select(u=>u.DisplayName).OrderBy(x=>x,StringComparer.Ordinal)),"表示名順（決定的）");
 Check((await Read(2)).View!.Users.Length==0,"範囲外のページは空");Check((await Read(-1)).State=="invalid-request"&&(await Read(int.MaxValue)).State=="invalid-request","不正ページ拒否");
 // ---- 現在権限の即時反映 ----
 actor.IsAdmin=false;await db.SaveChangesAsync();Check((await Read()).State=="forbidden","現在権限の剥奪を即反映");actor.IsAdmin=true;actor.Enabled=false;await db.SaveChangesAsync();Check((await Read()).State=="unauthorized","無効本人拒否");
 actor.Enabled=true;actor.EmailConfirmed=false;await db.SaveChangesAsync();Check((await Read()).State=="unauthorized","メール未確認の呼び出し者を拒否");actor.EmailConfirmed=true;await db.SaveChangesAsync();
 db.RevokedAuthSessions.Add(new(){UserId=actor.Id,TokenHash=AuthenticationSession.Hash("session"),RevokedAt=DateTimeOffset.UtcNow.ToString("O")});await db.SaveChangesAsync();Check((await Read()).State=="unauthorized","失効sessionで一覧なし");
 Console.WriteLine($"サービス管理アカウント表の現在権限・最小投影・不変 {checks}検査: 成功（合成DBのみ）");
}finally{Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();foreach(var p in new[]{file,file+"-wal",file+"-shm"})File.Delete(p);}
