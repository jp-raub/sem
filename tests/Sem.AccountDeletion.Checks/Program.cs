using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
int checks=0;void Check(bool ok,string label){if(!ok)throw new Exception(label);checks++;}
// アカウント削除（申請→全体管理者の承認→個人情報の消去）の検査。合成データのメモリ外一時SQLiteだけを使い、実DB・鍵・volumeには触れない。
var file=Path.Combine(Path.GetTempPath(),"sem-account-deletion-"+Guid.NewGuid().ToString("N")+".db");
try{
 var services=new ServiceCollection();services.AddLogging();services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite("Data Source="+file));services.AddIdentityCore<ApplicationUser>(o=>o.Stores.SchemaVersion=IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
 await using var provider=services.BuildServiceProvider();await using var scope=provider.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();await SqliteStorageInitializer.InitializeAsync(db);
 var clock=new FixedClock(DateTimeOffset.Parse("2030-01-01T00:00:00Z"));
 var sender=new FakeMail();
 AccountDeletionService Service(ISemEmailSender? m)=>new(db,clock,m);
 ApplicationUser Make(string id,string name,bool admin=false,bool bootstrap=false,bool enabled=true){var u=new ApplicationUser{Id=id,UserName=id+"@example.invalid",NormalizedUserName=(id+"@example.invalid").ToUpperInvariant(),Email=id+"@example.invalid",NormalizedEmail=(id+"@example.invalid").ToUpperInvariant(),EmailConfirmed=true,Enabled=enabled,IsAdmin=admin,Bootstrap=bootstrap,DisplayName=name,SecurityStamp="stamp-"+id,PasswordHash="PRIVATE_HASH",ConcurrencyStamp="c"};db.Users.Add(u);return u;}
 var admin=Make("admin","管理者",admin:true);Make("admin2","管理者2",admin:true);Make("priv","特権",admin:true,bootstrap:true);var target=Make("target","削除する人");Make("other","別の人");Make("third","三人目");
 db.SessionEvents.Add(new SessionEvent{Id="e1",Title="合成イベント",Location="合成",ScheduledDate="2030-01-01T13:00:00+09:00",Description="x",AnnouncementMessage="x",ManualPhaseOverride=true,PhaseKind="Hidden",Phases=[],Admins=[new(){EventId="e1",UserId="target"}]});
 await db.SaveChangesAsync();
 Check((await users.AddOrUpdatePasskeyAsync(target,new([1],[11,22],DateTimeOffset.UtcNow,777,["internal"],true,true,true,[44],[55]))).Succeeded,"合成パスキー");
 AccountPasskeySession S(string id)=>new(id,"session-"+id,"stamp-"+id);
 var now=clock.GetUtcNow().ToUnixTimeSeconds();
 // 削除する人の個人情報（消える）と履歴（残る）。
 db.UserProfiles.Add(new UserProfile{UserId="target",Reading="PRIVATE_READING",CallName="PRIVATE_CALL"});
 db.UserNotificationPreferences.Add(new UserNotificationPreference{UserId="target",Version=1,ChangedAt=now});
 db.UserLastLogins.Add(new UserLastLogin{UserId="target",LastLoginAt=now-100});
 db.Messages.Add(new Sem.Web.Runtime.Message{Id="m-target",UserId="target",Title="t",Body="b",Created=now});
 db.EventParticipantStates.Add(new EventParticipantState{EventId="e1",UserId="target"});
 db.EventComments.Add(new EventComment{Id="c1",EventId="e1",UserId="target",Body="PRIVATE_COMMENT",CreatedAt="2029-12-31T00:00:00Z"});
 db.PushDevices.Add(new PushDevice{UserId="target",Endpoint="https://example.invalid/push",P256dh="x",Auth="y"});
 await db.SaveChangesAsync();

 // ---- 分類：AspNetUsers を参照する全FK列が「消す」か「残す」のどちらかに入っている ----
     // 消さずに残す FK 列。履歴（誰がいつ何をしたか）の参照先として、削除済みの利用者IDのまま残す。
var kept=new (string Table,string Column)[]
 {
     ("EventParticipantStates", "UserId"), ("EventSpectators", "UserId"), ("EventSpectators", "RegisteredBy"), ("SongParts", "AssignedUserId"),
     ("EventReceptionStates", "UserId"), ("EventReceptions", "UserId"), ("EventReceptions", "ActorId"), ("EventReceptions", "CancelledBy"),
     ("EventQrReads", "UserId"), ("EventQrReads", "ActorId"), ("EventQrOperations", "ActorId"), ("ReceptionOperations", "ActorId"),
     ("CommentOperations", "ActorId"), ("RegistrationOperations", "ActorId"), ("RegistrationOperations", "SubjectId"),
     ("ProgressMarks", "ActorId"), ("ProgressOperations", "ActorId"), ("ShorteningOperations", "ActorId"),
     ("ManualNotificationOperations", "ActorId"), ("ManualNotificationRecipients", "UserId"), ("ManualNotificationPushActivationOperations", "ActorId"),
     ("EventRollbackOperations", "ActorId"), ("EventRollbackAffectedUsers", "UserId"), ("EventRollbackMails", "UserId"),
     ("EventImportOperations", "ActorId"),
     ("PasskeyRecoveryOperations", "UserId"), ("PasskeyRecoveryOperations", "AdminId"), ("PasskeyRecoveryAdminChallenges", "AdminId"),
     ("PasskeyRecoveryAudits", "AdminId"), ("PasskeyRecoveryAudits", "TargetUserId"),
     ("BackupSchedules", "UpdatedBy"), ("MailSettingsRevisions", "CreatedBy"), ("MailSettingsRevisions", "VerifiedBy"), ("MailSettingsState", "ChangedBy"),
     ("MailTemplates", "UpdatedBy"), ("MailTemplateSettings", "UpdatedBy"),
     ("AccountDeletionRequests", "UserId"), ("AccountDeletionRequests", "DecidedBy"), ("DeletedAccounts", "UserId"), ("DeletedAccounts", "RecoveredToUserId"),
 };
 var classified=AccountDeletionService.Erased.Concat(kept).Select(x=>x.Table+"."+x.Column).ToHashSet();
 var fks=new List<string>();
 await db.Database.OpenConnectionAsync();
 try{
  var tables=new List<string>();
  await using(var c=db.Database.GetDbConnection().CreateCommand()){c.CommandText="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";await using var r=await c.ExecuteReaderAsync();while(await r.ReadAsync())tables.Add(r.GetString(0));}
  foreach(var t in tables){await using var c=db.Database.GetDbConnection().CreateCommand();c.CommandText="SELECT \"from\" FROM pragma_foreign_key_list('"+t+"') WHERE \"table\"='AspNetUsers'";await using var r=await c.ExecuteReaderAsync();while(await r.ReadAsync())fks.Add(t+"."+r.GetString(0));}
 }finally{await db.Database.CloseConnectionAsync();}
 var identityTables=new[]{"AspNetUserClaims.UserId","AspNetUserLogins.UserId","AspNetUserRoles.UserId","AspNetUserTokens.UserId","AspNetUserPasskeys.UserId"}; // 消去処理で別に扱う認証の表
 var missing=fks.Where(f=>!classified.Contains(f)&&!identityTables.Contains(f)).ToArray();
 Check(missing.Length==0,"AspNetUsers を参照する全FK列を分類済み（未分類："+string.Join(",",missing)+"）");
 var noFk=new[]{"PasskeyAdditions.UserId","PushDevices.UserId","Messages.UserId","Deliveries.UserId","EmailTickets.UserId","InvitationRequests.UserId"}; // 外部キーを持たないが利用者IDを持つ表（消去の対象。表・列の実在は消去の実行で確かめる）
 var unknown=classified.Where(c=>!fks.Contains(c)&&!noFk.Contains(c)).ToArray();
 Check(unknown.Length==0,"分類にあるのに実在しないFK列がない（"+string.Join(",",unknown)+"）");

 // ---- 本人：状態・申請 ----
 var svc=Service(sender);
 Check((await svc.GetStateAsync(S("target"),default)).Value is{State:"none",CanRequest:true},"申請前は none・申請できる");
 Check((await svc.GetStateAsync(S("admin"),default)).Value is{CanRequest:false,Blocked:not null},"全体管理者は申請できない（理由つき）");
 Check((await svc.GetStateAsync(S("priv"),default)).Value is{CanRequest:false,Blocked:not null},"特権アカウントは申請できない");
 Check((await svc.GetStateAsync(new("target","session-target","old-stamp"),default)).Status==AccountDeletionStatus.Unauthorized,"古いstampは401相当");
 Check((await svc.RequestAsync(S("admin"),"理由があります",default)).Status==AccountDeletionStatus.Forbidden,"全体管理者の申請は拒否");
 Check((await svc.RequestAsync(S("target"),"短",default)).Status==AccountDeletionStatus.Invalid,"理由が短いと拒否");
 Check((await svc.RequestAsync(S("target"),new string('あ',501),default)).Status==AccountDeletionStatus.Invalid,"理由が長いと拒否");
 var req=await svc.RequestAsync(S("target"),"使わなくなったため",default);
 Check(req.Status==AccountDeletionStatus.Ok&&req.Value!.State=="pending","申請できる");
 Check((await svc.RequestAsync(S("target"),"もう一度",default)).Status==AccountDeletionStatus.Conflict,"確認待ちは1件まで");
 Check(await db.Audits.AnyAsync(a=>a.Action==AccountDeletionService.RequestedAction&&a.ActorId=="target"),"申請は監査に残る");
 Check(await db.Messages.CountAsync(m=>m.Title.Contains("アカウント削除の申請"))==3,"全体管理者3人（特権を含む）の受信箱へ通知");
 Check(!(await db.Audits.Where(a=>a.Action==AccountDeletionService.RequestedAction).Select(a=>a.Detail).ToListAsync()).Any(d=>d!.Contains("使わなくなった")),"監査へ理由を書かない");

 // ---- 取消 ----
 Check(await svc.CancelAsync(S("target"),default)==AccountDeletionStatus.Ok,"本人が取り消せる");
 Check(await db.AccountDeletionRequests.AnyAsync(r=>r.UserId=="target"&&r.Status=="Cancelled"&&r.Reason==""),"取消後は理由を消去");
 Check(await svc.CancelAsync(S("target"),default)==AccountDeletionStatus.NotFound,"確認待ちがなければ取り消せない");
 Check((await svc.RequestAsync(S("target"),"使わなくなったため",default)).Status==AccountDeletionStatus.Ok,"取消後は再申請できる");

 // ---- 管理者：一覧・権限 ----
 Check((await svc.ListAsync(S("other"),default)).Status==AccountDeletionStatus.Forbidden,"一般利用者は一覧を読めない");
 var list=await svc.ListAsync(S("admin"),default);
 Check(list.Status==AccountDeletionStatus.Ok&&list.Value!.Length==1&&list.Value[0].DisplayName=="削除する人"&&list.Value[0].Reason=="使わなくなったため","管理者は理由つきで確認待ちを読める");
 var id=list.Value![0].Id;
 Check(await svc.DecideAsync(S("other"),id,true,default)==AccountDeletionStatus.Forbidden,"一般利用者は判断できない");
 Check(await svc.DecideAsync(S("admin"),"missing",true,default)==AccountDeletionStatus.NotFound,"存在しない申請は404相当");

 // ---- 承認：メールを使えない・受理されないときは何も消さない ----
 Check(await Service(null).DecideAsync(S("admin"),id,true,default)==AccountDeletionStatus.MailUnavailable,"メールを使えないと承認できない");
 sender.Outcome=EmailSendOutcome.TransientFailure;
 Check(await svc.DecideAsync(S("admin"),id,true,default)==AccountDeletionStatus.MailUnavailable,"メールが受理されないと承認できない");
 Check(await db.AccountDeletionRequests.AnyAsync(r=>r.Id==id&&r.Status=="Pending")&&await db.UserProfiles.AnyAsync(p=>p.UserId=="target")&&!await db.DeletedAccounts.AnyAsync(),"承認できなかったときは何も消えない");

 // ---- 承認：消去 ----
 sender.Outcome=EmailSendOutcome.Accepted;sender.Sent.Clear();
 Check(await svc.DecideAsync(S("admin"),id,true,default)==AccountDeletionStatus.Ok,"承認できる");
 Check(sender.Sent.Count==1&&sender.Sent[0].Recipient=="target@example.invalid","復旧キーを本人の登録メールへ1通送る");
 var body=sender.Sent[0].TextBody;var keyText=System.Text.RegularExpressions.Regex.Match(body,@"SEM-[A-Z2-9]{5}-[A-Z2-9]{5}-[A-Z2-9]{5}-[A-Z2-9]{5}").Value;
 Check(keyText.Length==27,"メール本文に復旧キー（SEM-5字×4）");
 var stored=await db.DeletedAccounts.SingleAsync();
 Check(stored.UserId=="target"&&stored.RecoveryKeyHash==AccountDeletionService.KeyHash(AccountDeletionService.NormalizeKey(keyText)!)&&!stored.RecoveryKeyHash.Contains(keyText),"キー本体は保存せずハッシュだけ");
 Check(AccountDeletionService.NormalizeKey(keyText.ToLowerInvariant().Replace("-"," "))==AccountDeletionService.NormalizeKey(keyText)&&AccountDeletionService.NormalizeKey("SEM-xx")==null,"キーは大文字小文字・区切りを問わず照合でき、形式違いは拒否");
 var u=await db.Users.AsNoTracking().SingleAsync(x=>x.Id=="target");
 Check(u.DisplayName=="削除する人"&&u.Email==null&&u.NormalizedEmail==null&&u.PasswordHash==null&&!u.Enabled&&!u.IsAdmin&&!u.EmailConfirmed&&u.UserName=="deleted:target"&&u.SecurityStamp!="stamp-target","表示名だけ残し、メール・ログイン名・認証・有効を消去");
 Check(!await db.UserProfiles.AnyAsync(p=>p.UserId=="target")&&!await db.UserNotificationPreferences.AnyAsync(p=>p.UserId=="target")&&!await db.UserLastLogins.AnyAsync(p=>p.UserId=="target")&&!await db.PushDevices.AnyAsync(p=>p.UserId=="target")&&!await db.Messages.AnyAsync(m=>m.UserId=="target")&&!await db.EventComments.AnyAsync(c=>c.UserId=="target")&&!await db.EventAdmins.AnyAsync(a=>a.UserId=="target"),"プロフィール・設定・端末・受信箱・コメント・イベント管理者の権限を消去");
 Check(await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM AspNetUserPasskeys WHERE UserId='target'").SingleAsync()==0,"パスキーを消去");
 Check(await db.EventParticipantStates.AnyAsync(p=>p.UserId=="target"&&p.EventId=="e1"),"参加登録の履歴は残る");
 Check(await db.AccountDeletionRequests.AnyAsync(r=>r.Id==id&&r.Status=="Approved"&&r.Reason==""&&r.DecidedBy=="admin"),"申請は承認済みで、理由を消去");
 Check(await db.Audits.AnyAsync(a=>a.Action==AccountDeletionService.ApprovedAction&&a.ActorId=="admin"&&a.EntityId=="target"),"承認は監査に残る");
 Check(!(await db.Audits.Select(a=>a.Detail).ToListAsync()).Any(d=>d is not null&&(d.Contains(keyText)||d.Contains("example.invalid"))),"監査へキー・メールを書かない");
 Check((await svc.GetStateAsync(S("target"),default)).Status==AccountDeletionStatus.Unauthorized,"削除済みのアカウントでは操作できない");
 Check(await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_foreign_key_check").SingleAsync()==0,"外部キーに問題なし");
 Check(await svc.DecideAsync(S("admin"),id,true,default)==AccountDeletionStatus.NotFound,"判断済みの申請は再判断できない");

 // ---- 却下 ----
 Check((await svc.RequestAsync(S("other"),"別の理由です",default)).Status==AccountDeletionStatus.Ok,"別の利用者も申請できる");
 var id2=(await svc.ListAsync(S("admin2"),default)).Value![0].Id;
 Check(await svc.DecideAsync(S("other"),id2,false,default)==AccountDeletionStatus.Forbidden,"本人は自分の申請を判断できない（一般利用者）");
 Check(await svc.DecideAsync(S("admin2"),id2,false,default)==AccountDeletionStatus.Ok,"却下できる");
 Check(await db.Users.AnyAsync(x=>x.Id=="other"&&x.Enabled&&x.Email!=null)&&!await db.DeletedAccounts.AnyAsync(d=>d.UserId=="other"),"却下ではアカウントを消さない");
 Check(await db.Messages.AnyAsync(m=>m.UserId=="other"&&m.Title.Contains("承認されませんでした")),"却下は本人の受信箱へ通知");
 Check(await db.AccountDeletionRequests.AnyAsync(r=>r.Id==id2&&r.Status=="Rejected"&&r.Reason==""),"却下後は理由を消去");
 Check(sender.Sent.Count==1,"却下ではメールを送らない");
 Console.WriteLine("account deletion checks: "+checks);
}finally{foreach(var f in new[]{file,file+"-wal",file+"-shm"})if(File.Exists(f))File.Delete(f);}
sealed class FixedClock(DateTimeOffset now):TimeProvider{public override DateTimeOffset GetUtcNow()=>now;}
sealed class FakeMail:ISemEmailSender{
 public EmailSendOutcome Outcome=EmailSendOutcome.Accepted;public List<OutgoingEmail> Sent=[];
 public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail,CancellationToken ct){if(Outcome==EmailSendOutcome.Accepted)Sent.Add(mail);return Task.FromResult(Outcome);}
}
