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
 var protection=Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(Path.GetTempPath(),"sem-account-deletion-keys-"+Guid.NewGuid().ToString("N"))));
 AccountDeletionService Service(ISemEmailSender? m)=>new(db,clock,m,protection);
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
     ("AccountRecoveryRequests", "UserId"), ("AccountRecoveryRequests", "DeletedUserId"), ("AccountRecoveryRequests", "DecidedBy"),
     ("NoticeQuestionSets", "OwnerId"),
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
 Check(sender.Sent.Count==1&&sender.Sent[0].Recipient=="target@example.invalid"&&sender.Sent[0].Subject=="SEM アカウント削除の申請を受け付けました"&&!sender.Sent[0].TextBody.Contains("使わなくなった")&&!sender.Sent[0].TextBody.Contains("SEM-")&&!sender.Sent[0].TextBody.Contains("http"),"申請の受付を本人へメールで知らせる（理由・キー・URLは載せない。QNT22）");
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
 var stash=await db.AccountDeletionMails.AsNoTracking().SingleAsync();
 Check(stash.RequestId==id&&stash.Status=="Pending"&&stash.Expires-stash.Due==7*24*3600&&!stash.ProtectedPayload.Contains("target@example.invalid")&&!stash.ProtectedPayload.Contains("削除する人")&&!stash.ProtectedPayload.Contains(keyText),"承認で完了メールの宛先・表示名を暗号化して一時保存する（平文・キーを含まない）");
 Check(AccountDeletionMailer.Open(protection,stash.ProtectedPayload) is {To:"target@example.invalid",Name:"削除する人"},"保存した宛先は復号できる");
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
 Check(await svc.DecideAsync(S("admin2"),id2,false,default,"手続きの確認が取れないため")==AccountDeletionStatus.Ok,"却下できる");
 Check(await db.ApprovalRecords.AnyAsync(r=>r.RequestId==id2&&r.Result=="Rejected"&&r.DecisionReason=="手続きの確認が取れないため"&&r.ApplicantReason=="別の理由です"),"却下の理由と申請理由を承認履歴へ残す");
 Check(await db.Users.AnyAsync(x=>x.Id=="other"&&x.Enabled&&x.Email!=null)&&!await db.DeletedAccounts.AnyAsync(d=>d.UserId=="other"),"却下ではアカウントを消さない");
 Check(await db.Messages.AnyAsync(m=>m.UserId=="other"&&m.Title.Contains("承認されませんでした")),"却下は本人の受信箱へ通知");
 Check(await db.AccountDeletionRequests.AnyAsync(r=>r.Id==id2&&r.Status=="Rejected"&&r.Reason==""),"却下後は理由を消去");
 Check(sender.Sent.Count==2&&sender.Sent.Count(m=>m.Subject.Contains("復旧キー"))==1&&sender.Sent.Count(m=>m.Subject.Contains("申請を受け付けました"))==1,"却下では結果のメールを送らない（承認の復旧キーと、申請の受付だけ）");
 // ======== アカウント復旧（履歴の引き継ぎ） ========
 var rec=new AccountRecoveryService(db,clock);
 var staysKept=new[]{"PasskeyRecoveryOperations.UserId","PasskeyRecoveryOperations.AdminId","PasskeyRecoveryAdminChallenges.AdminId","PasskeyRecoveryAudits.AdminId","PasskeyRecoveryAudits.TargetUserId",
  "BackupSchedules.UpdatedBy","MailSettingsRevisions.CreatedBy","MailSettingsRevisions.VerifiedBy","MailSettingsState.ChangedBy","MailTemplates.UpdatedBy","MailTemplateSettings.UpdatedBy",
  "AccountDeletionRequests.UserId","AccountDeletionRequests.DecidedBy","DeletedAccounts.UserId","DeletedAccounts.RecoveredToUserId",
  "AccountRecoveryRequests.UserId","AccountRecoveryRequests.DeletedUserId","AccountRecoveryRequests.DecidedBy"};
 var keptKeys=kept.Select(x=>x.Table+"."+x.Column).ToHashSet();
 var reassigned=AccountRecoveryService.Reassigned.Select(x=>x.Table+"."+x.Column).ToHashSet();
 Check(reassigned.IsSubsetOf(keptKeys),"付け替える列はすべて「残す列」の一覧にある");
 Check(keptKeys.Except(reassigned).All(staysKept.Contains)&&staysKept.All(keptKeys.Contains),"残す列は、付け替える列か、付け替えない列（管理・復旧・認証の操作記録）のどちらか");
 Check(fks.Contains("AccountRecoveryRequests.UserId")&&fks.Contains("AccountRecoveryRequests.DeletedUserId")&&fks.Contains("AccountRecoveryRequests.DecidedBy"),"復旧申請のFK列が存在する");
 void Joined(string uid,long at)=>db.Audits.Add(new Audit{Id="join-"+uid,ActorId=uid,Action="JoinCompleted",EntityId="invitation:x",At=at});
 var day=86400L;
 Make("new1","新しい人");Make("late","遅い人");Make("part","参加済み");Make("nojoin","登録記録なし");Make("new3","新3");
 Joined("new1",now-day);Joined("late",now-8*day);Joined("part",now-day);Joined("new3",now-day);
 db.EventParticipantStates.Add(new EventParticipantState{EventId="e1",UserId="part"});
 await db.SaveChangesAsync();
 Check((await rec.GetStateAsync(S("new1"),default)).Value is{State:"none",CanRequest:true,Deadline:not null},"登録から1週間以内・参加登録前は申請できる（期限つき）");
 Check((await rec.GetStateAsync(S("late"),default)).Value is{CanRequest:false,Blocked:not null},"登録から1週間を過ぎると申請できない");
 Check((await rec.GetStateAsync(S("part"),default)).Value is{CanRequest:false,Blocked:not null},"参加登録があると申請できない");
 Check((await rec.GetStateAsync(S("nojoin"),default)).Value is{CanRequest:false,Blocked:not null},"登録の完了を確認できないと申請できない");
 Check((await rec.GetStateAsync(S("target"),default)).Status==AccountDeletionStatus.Unauthorized,"削除済みのアカウントは復旧を申請できない");
 Check((await rec.RequestAsync(S("late"),keyText,"説明です",default)).Status==AccountDeletionStatus.Forbidden&&(await rec.RequestAsync(S("part"),keyText,"説明です",default)).Status==AccountDeletionStatus.Forbidden&&(await rec.RequestAsync(S("nojoin"),keyText,"説明です",default)).Status==AccountDeletionStatus.Forbidden,"条件を満たさないアカウントの申請は拒否");
 Check((await rec.RequestAsync(S("new1"),"ふぞろい","説明です",default)).Status==AccountDeletionStatus.Invalid,"キーの形式が違うと拒否");
 Check((await rec.RequestAsync(S("new1"),keyText,"短",default)).Status==AccountDeletionStatus.Invalid,"説明が短いと拒否");
 Check((await rec.RequestAsync(S("new1"),AccountDeletionService.NewKey(),"説明です",default)).Status==AccountDeletionStatus.NotFound,"存在しないキーは見つからない");
 var rr=await rec.RequestAsync(S("new1"),keyText.ToLowerInvariant().Replace("-"," "),"前のアカウントを削除したが、履歴を戻したい",default);
 Check(rr.Status==AccountDeletionStatus.Ok&&rr.Value!.State=="pending","キーの大文字小文字・区切りを問わず申請できる");
 Check((await rec.RequestAsync(S("new1"),keyText,"もう一度",default)).Status==AccountDeletionStatus.Conflict,"確認待ちは1件まで");
 Check((await rec.RequestAsync(S("new3"),keyText,"説明です",default)).Status==AccountDeletionStatus.NotFound,"同じキーで確認待ちがある間は他の申請を受けない（キーの存在を教えない）");
 Check(await db.Audits.AnyAsync(a=>a.Action==AccountRecoveryService.RequestedAction&&a.ActorId=="new1")&&!(await db.Audits.Select(a=>a.Detail).ToListAsync()).Any(d=>d is not null&&(d.Contains("履歴を戻したい")||d.Contains(keyText))),"申請は監査に残り、説明・キーは書かない");
 Check(await db.Messages.CountAsync(m=>m.Title.Contains("アカウント復旧の申請"))==3,"全体管理者へ通知");
 Check((await rec.ListAsync(S("other"),default)).Status==AccountDeletionStatus.Forbidden,"一般利用者は一覧を読めない");
 var rl=await rec.ListAsync(S("admin"),default);
 Check(rl.Value!.Length==1&&rl.Value[0].DisplayName=="新しい人"&&rl.Value[0].DeletedDisplayName=="削除する人"&&rl.Value[0].Explanation.Contains("履歴を戻したい")&&rl.Value[0].Eligible,"管理者は説明・新旧の表示名・条件の状態を読める");
 var rid=rl.Value[0].Id;
 Check(await rec.DecideAsync(S("other"),rid,true,default)==AccountDeletionStatus.Forbidden,"一般利用者は判断できない");
 Check(await rec.DecideAsync(S("admin"),"missing",true,default)==AccountDeletionStatus.NotFound,"存在しない申請は404相当");
 // 承認前の再確認：承認前に参加登録が増えたら承認できず、何も動かない
 db.EventParticipantStates.Add(new EventParticipantState{EventId="e1",UserId="new1"});await db.SaveChangesAsync();
 Check(await rec.DecideAsync(S("admin"),rid,true,default)==AccountDeletionStatus.Conflict,"承認時にも参加登録の有無を再確認する");
 Check(await db.AccountRecoveryRequests.AnyAsync(r=>r.Id==rid&&r.Status=="Pending")&&await db.EventParticipantStates.AnyAsync(p=>p.UserId=="target"),"承認できなかったときは何も動かない");
 db.EventParticipantStates.RemoveRange(db.EventParticipantStates.Where(p=>p.UserId=="new1"));await db.SaveChangesAsync();
 Check(await rec.CancelAsync(S("new1"),default)==AccountDeletionStatus.Ok&&await db.AccountRecoveryRequests.AnyAsync(r=>r.Id==rid&&r.Status=="Cancelled"&&r.Explanation==""),"本人が取り消せる（説明を消去）");
 Check(await rec.CancelAsync(S("new1"),default)==AccountDeletionStatus.NotFound,"確認待ちがなければ取り消せない");
 // 却下
 var rr2=await rec.RequestAsync(S("new1"),keyText,"もう一度申請します",default);
 var rid2=(await rec.ListAsync(S("admin"),default)).Value![0].Id;
 Check(await rec.DecideAsync(S("admin"),rid2,false,default)==AccountDeletionStatus.Ok&&await db.EventParticipantStates.AnyAsync(p=>p.UserId=="target")&&!await db.DeletedAccounts.AnyAsync(d=>d.RecoveredAt!=null),"却下では履歴を動かさない");
 Check(await db.Messages.AnyAsync(m=>m.UserId=="new1"&&m.Title.Contains("復旧の申請は承認されませんでした")),"却下は本人へ通知");
 // 承認
 db.EventSpectators.Add(new EventSpectator{EventId="e1",UserId="target",RegisteredBy="target"});
 await db.SaveChangesAsync();
 var rr3=await rec.RequestAsync(S("new1"),keyText,"三度目の申請です",default);
 var rid3=(await rec.ListAsync(S("admin"),default)).Value![0].Id;
 var auditBefore=await db.Audits.CountAsync(a=>a.ActorId=="target");
 Check(await rec.DecideAsync(S("admin"),rid3,true,default)==AccountDeletionStatus.Ok,"承認できる");
 Check(!await db.EventParticipantStates.AnyAsync(p=>p.UserId=="target")&&await db.EventParticipantStates.AnyAsync(p=>p.UserId=="new1"&&p.EventId=="e1")&&await db.EventSpectators.AnyAsync(p=>p.UserId=="new1"&&p.RegisteredBy=="new1"),"履歴を新しいアカウントへ付け替える");
 var rd=await db.DeletedAccounts.AsNoTracking().SingleAsync(d=>d.UserId=="target");
 Check(rd.RecoveredAt!=null&&rd.RecoveredToUserId=="new1","復旧の時刻と先を記録");
 var tomb=await db.Users.AsNoTracking().SingleAsync(x=>x.Id=="target");
 Check(tomb.Email==null&&!tomb.Enabled&&tomb.UserName=="deleted:target"&&await db.UserProfiles.CountAsync(p=>p.UserId=="new1")==0,"削除済みの行は残り、メール・プロフィールなどは戻さない");
 Check(await db.Audits.CountAsync(a=>a.ActorId=="target")==auditBefore&&await db.Audits.AnyAsync(a=>a.Action==AccountRecoveryService.ApprovedAction&&a.ActorId=="admin"&&a.EntityId=="new1"),"監査の記録は書き換えず、承認は監査に残る");
 Check(await db.AccountRecoveryRequests.AnyAsync(r=>r.Id==rid3&&r.Status=="Approved"&&r.Explanation==""&&r.DecidedBy=="admin")&&await db.Messages.AnyAsync(m=>m.UserId=="new1"&&m.Title.Contains("復旧が承認されました")),"承認済みで説明を消去し、本人へ通知");
 Check((await rec.GetStateAsync(S("new1"),default)).Value is{CanRequest:false},"参加登録の履歴を引き継いだ後は新たに申請できない");
 Check((await rec.RequestAsync(S("new3"),keyText,"説明です",default)).Status==AccountDeletionStatus.NotFound,"復旧済みのキーは使えない");
 Check(await rec.DecideAsync(S("admin"),rid3,true,default)==AccountDeletionStatus.NotFound,"判断済みの申請は再判断できない");
 Check(await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_foreign_key_check").SingleAsync()==0,"（復旧）外部キーに問題なし");
 // ======== 未開催イベントの参加登録があるときの削除不可（開催日の24時＝日本時間の翌日0時を過ぎるまで） ========
 SessionEvent Ev(string id,string date)=>new(){Id=id,Title="イベント"+id,Location="合成",ScheduledDate=date,Description="x",AnnouncementMessage="x",ManualPhaseOverride=true,PhaseKind="Hidden",Phases=[new(){Id=id+"-ph",EventId=id,Kind="Hidden",Name="非公開",MaxPicks=0,IsActive=true}],Admins=[]};
 db.SessionEvents.AddRange(Ev("e-today","2030-01-01T05:00:00+09:00"),Ev("e-past","2029-12-31T10:00:00+09:00"),Ev("e-next","2030-02-01T13:00:00+09:00"));
 foreach(var ev in new[]{"e-today","e-past","e-next"}){db.Songs.Add(new Song{Id="s-"+ev,EventId=ev,Title="曲"});db.EventPartDefinitions.Add(new EventPartDefinition{Id="d-"+ev,EventId=ev,Name="Gt",NormalizedName="GT"});db.SongParts.Add(new SongPart{Id="p-"+ev,EventId=ev,SongId="s-"+ev,PartDefinitionId="d-"+ev});}
 foreach(var n in new[]{"v1","v2","v3","v4"})Make(n,"利用者"+n);
 await db.SaveChangesAsync();
 async Task Part(string ev,string uid){await db.SongParts.Where(x=>x.Id=="p-"+ev).ExecuteUpdateAsync(u=>u.SetProperty(x=>x.AssignedUserId,uid).SetProperty(x=>x.PhaseId,ev+"-ph"));}
 // v1：開催日が今日（開始済みでも24時前）の演奏枠 → 申請できない
 await Part("e-today","v1");
 var st1=await svc.GetStateAsync(S("v1"),default);
 Check(st1.Value is{CanRequest:false,Blocked:not null}&&st1.Value.Blocked!.Contains("イベントe-today")&&st1.Value.Blocked.Contains("キャンセル"),"開催日の24時前の演奏登録があると状態で申請不可（イベント名と、先にキャンセルする案内つき）");
 var rq1=await svc.RequestAsync(S("v1"),"削除したい",default);
 Check(rq1.Status==AccountDeletionStatus.HasUpcoming&&!await db.AccountDeletionRequests.AnyAsync(r=>r.UserId=="v1"),"申請も拒否され、何も作られない");
 await db.SongParts.Where(x=>x.Id=="p-e-today").ExecuteUpdateAsync(u=>u.SetProperty(x=>x.AssignedUserId,(string?)null).SetProperty(x=>x.PhaseId,(string?)null));
 Check((await svc.GetStateAsync(S("v1"),default)).Value is{CanRequest:true},"キャンセルすれば申請できる");
 // v2：開催済み（前日の24時を過ぎた）の演奏だけ → 申請できる
 await Part("e-past","v2");
 Check((await svc.GetStateAsync(S("v2"),default)).Value is{CanRequest:true}&&(await svc.RequestAsync(S("v2"),"削除したい",default)).Status==AccountDeletionStatus.Ok,"開催済みの演奏登録は妨げにならない");
 // v3：観覧だけ（未開催＋開催済み）→ 申請できる。承認すると未開催の観覧だけ消える
 db.EventSpectators.AddRange(new EventSpectator{EventId="e-next",UserId="v3",RegisteredAt="x",RegisteredBy="v3"},new EventSpectator{EventId="e-past",UserId="v3",RegisteredAt="x",RegisteredBy="v3"});await db.SaveChangesAsync();
 Check((await svc.RequestAsync(S("v3"),"削除したい",default)).Status==AccountDeletionStatus.Ok,"観覧だけの登録は妨げにならない");
 // キャンセル待ち：e-next は上限1で、v3が観覧中。w1・w2が待っている（w2は自分も削除申請しない）。v6はe-pastで待っているだけ
 Make("w1","待ちw1");Make("w2","待ちw2");Make("v6","利用者v6");
 await db.SessionEvents.Where(x=>x.Id=="e-next").ExecuteUpdateAsync(u=>u.SetProperty(x=>x.Capacity,(int?)1).SetProperty(x=>x.WaitlistEnabled,true));
 db.EventSpectatorWaits.AddRange(new EventSpectatorWait{EventId="e-next",UserId="w1",Sequence=1,RegisteredAt="x",RegisteredBy="w1"},new EventSpectatorWait{EventId="e-next",UserId="w2",Sequence=2,RegisteredAt="x",RegisteredBy="w2"},new EventSpectatorWait{EventId="e-past",UserId="v6",Sequence=3,RegisteredAt="x",RegisteredBy="v6"});
 await db.SaveChangesAsync();
 sender.Sent.Clear();
 var v3id=(await svc.ListAsync(S("admin"),default)).Value!.Single(x=>x.UserId=="v3").Id;
 Check(await svc.DecideAsync(S("admin"),v3id,true,default)==AccountDeletionStatus.Ok,"観覧だけなら承認できる");
 Check(await db.EventSpectators.AnyAsync(x=>x.EventId=="e-next"&&x.UserId=="w1")&&!await db.EventSpectators.AnyAsync(x=>x.EventId=="e-next"&&x.UserId=="w2")&&!await db.EventSpectatorWaits.AnyAsync(x=>x.UserId=="w1")&&await db.EventSpectatorWaits.AnyAsync(x=>x.UserId=="w2"),"観覧の取り消しで空いた枠へ、先着のキャンセル待ち（w1）だけが繰り上がる");
 Check(!await db.EventSpectators.AnyAsync(x=>x.UserId=="v3"&&x.EventId=="e-next")&&await db.EventSpectators.AnyAsync(x=>x.UserId=="v3"&&x.EventId=="e-past"),"未開催の観覧はキャンセルとして消え、開催済みの観覧は履歴として残る");
 // v4：申請後に演奏登録が増えた → 承認できず、メールも送らず、何も消さない
 Check((await svc.RequestAsync(S("v4"),"削除したい",default)).Status==AccountDeletionStatus.Ok,"v4の申請");
 Check((await svc.RequestAsync(S("v6"),"削除したい",default)).Status==AccountDeletionStatus.Ok,"v6（キャンセル待ちだけ）の申請");
 var v6id=(await svc.ListAsync(S("admin"),default)).Value!.Single(x=>x.UserId=="v6").Id;
 Check(await svc.DecideAsync(S("admin"),v6id,true,default)==AccountDeletionStatus.Ok&&!await db.EventSpectatorWaits.AnyAsync(x=>x.UserId=="v6")&&!await db.EventSpectators.AnyAsync(x=>x.UserId=="v6"),"キャンセル待ちだけの本人は承認でき、待ちの行は消え、観覧へ繰り上がらない");
 await Part("e-next","v4");sender.Sent.Clear();
 var v4id=(await svc.ListAsync(S("admin"),default)).Value!.Single(x=>x.UserId=="v4").Id;
 Check(await svc.DecideAsync(S("admin"),v4id,true,default)==AccountDeletionStatus.HasUpcoming,"申請後に増えた未開催の演奏登録は承認時に止める");
 Check(sender.Sent.Count==0&&await db.AccountDeletionRequests.AnyAsync(r=>r.Id==v4id&&r.Status=="Pending")&&await db.Users.AnyAsync(x=>x.Id=="v4"&&x.Enabled&&x.Email!=null)&&!await db.DeletedAccounts.AnyAsync(d=>d.UserId=="v4"),"メールを送らず、申請は確認待ちのまま、アカウントは消えない");
 Console.WriteLine("account deletion checks: "+checks);
}finally{foreach(var f in new[]{file,file+"-wal",file+"-shm"})if(File.Exists(f))File.Delete(f);}
sealed class FixedClock(DateTimeOffset now):TimeProvider{public override DateTimeOffset GetUtcNow()=>now;}
sealed class FakeMail:ISemEmailSender{
 public EmailSendOutcome Outcome=EmailSendOutcome.Accepted;public List<OutgoingEmail> Sent=[];
 public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail,CancellationToken ct){if(Outcome==EmailSendOutcome.Accepted)Sent.Add(mail);return Task.FromResult(Outcome);}
}
