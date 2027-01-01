using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Data;

// 全DBは合成データのメモリ内SQLite。実volume・鍵・メール・ネットワークは使用しない。
int checks=0;
void Check(bool value,string name){if(!value)throw new Exception(name);checks++;}
async Task Execute(ApplicationDbContext db,string sql){using var command=db.Database.GetDbConnection().CreateCommand();command.CommandText=sql;await command.ExecuteNonQueryAsync();}
async Task<string> Fingerprint(ApplicationDbContext db){
 var c=db.Database.GetDbConnection();var rows=new List<string>();
 using(var command=c.CreateCommand()){
  command.CommandText="SELECT type,name,tbl_name,sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsLock' ORDER BY type,name";
  using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync())rows.Add(JsonSerializer.Serialize(Enumerable.Range(0,reader.FieldCount).Select(i=>reader.IsDBNull(i)?null:reader.GetValue(i)).ToArray()));
 }
 var tables=new List<string>();using(var command=c.CreateCommand()){command.CommandText="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsLock' ORDER BY name";using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync())tables.Add(reader.GetString(0));}
 foreach(var table in tables){using var command=c.CreateCommand();command.CommandText="SELECT * FROM \""+table.Replace("\"","\"\"")+"\"";using var reader=await command.ExecuteReaderAsync();var data=new List<string>();while(await reader.ReadAsync())data.Add(JsonSerializer.Serialize(Enumerable.Range(0,reader.FieldCount).Select(i=>reader.IsDBNull(i)?null:reader.GetValue(i)).ToArray()));rows.Add(table+":"+string.Join("\n",data.Order(StringComparer.Ordinal)));}
 return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",rows))));
}
async Task Run(Func<ApplicationDbContext,Task> action,string connectionString="Data Source=:memory:"){
 using var connection=new SqliteConnection(connectionString);await connection.OpenAsync();
 var services=new ServiceCollection();services.AddLogging();
 services.AddDbContext<ApplicationDbContext>(o=>o.UseSqlite(connection));
 services.AddIdentityCore<ApplicationUser>(o=>{o.Stores.SchemaVersion=IdentitySchemaVersions.Version3;o.User.RequireUniqueEmail=true;o.SignIn.RequireConfirmedAccount=true;}).AddEntityFrameworkStores<ApplicationDbContext>();
 await using var provider=services.BuildServiceProvider();await using var scope=provider.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();await action(db);
}
async Task SeedIdentity(ApplicationDbContext db){
 await Execute(db,"""
 INSERT INTO AspNetUsers (Id,UserName,NormalizedUserName,Email,NormalizedEmail,EmailConfirmed,SecurityStamp,ConcurrencyStamp,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount,DisplayName,Enabled,IsAdmin,Bootstrap)
 VALUES ('synthetic-user','synthetic@example.invalid','SYNTHETIC@EXAMPLE.INVALID','synthetic@example.invalid','SYNTHETIC@EXAMPLE.INVALID',1,'synthetic-security-stamp','synthetic-concurrency',0,0,0,0,'合成ユーザー',1,1,0);
 """);
 // WebAuthnとして有効な秘密や資格情報を作らず、ストアの保持だけを検査する。
 await Execute(db,"INSERT INTO AspNetUserPasskeys (UserId,CredentialId,Data) VALUES ('synthetic-user',X'010203','{\"synthetic\":true}')");
}
await Run(async db=>{
 Check(!db.Database.HasPendingModelChanges(),"snapshotと現行モデルの一致");
 await SqliteStorageInitializer.InitializeAsync(db);
 var known=db.Database.GetMigrations().ToArray();
 Check(known.First()==SqliteStorageInitializer.BaselineId,"既知baseline先頭");
 Check(known.Length==87,"旧43 migration＋通知設定拡張・監査詳細・バックアップ時刻設定・代理の回答更新の通知種別・本人取消の許可設定・メール設定・メール文面テンプレート・任意通知のメール送付・曲の開始通知の範囲の追加と撤去の53件と最終ログインの1件を全保持");
 Check((await db.Database.GetAppliedMigrationsAsync()).SequenceEqual(known),"全migration適用");
 await SeedIdentity(db);
 db.RevokedAuthSessions.Add(new Sem.Web.Core.RevokedAuthSession { TokenHash=new string('a',64),UserId="synthetic-user",RevokedAt="2026-01-01T00:00:00Z" });
 await db.SaveChangesAsync();
 var before=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==before,"再起動時に全schema・全行・passkey・stampを保持");
 Check((await db.Users.SingleAsync()).Id=="synthetic-user","ユーザーID保持");
 Check((await db.Users.SingleAsync()).IsAdmin,"管理者ロール保持");
 Check((await db.RevokedAuthSessions.SingleAsync()).TokenHash==new string('a',64),"セッション失効情報を保持");
});
await Run(async db=>{
 var script=db.GetService<IMigrator>().GenerateScript(Migration.InitialDatabase,SqliteStorageInitializer.BaselineId,MigrationsSqlGenerationOptions.NoTransactions);
 await Execute(db,script);await SeedIdentity(db);
 await Execute(db,"DROP TABLE __EFMigrationsHistory");
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Users.SingleAsync()).SecurityStamp=="synthetic-security-stamp","履歴なし既知baselineからstamp保持");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"既知baseline採用後の全migration");
 using var cmd=db.Database.GetDbConnection().CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM AspNetUserPasskeys WHERE UserId='synthetic-user' AND CredentialId=X'010203' AND Data='{\"synthetic\":true}'";
 Check(Convert.ToInt64(await cmd.ExecuteScalarAsync())==1,"baseline更新でpasskeyストア保持");
});
async Task RejectedUnchanged(ApplicationDbContext db,string name){
 var before=await Fingerprint(db);bool rejected=false;
 try{await SqliteStorageInitializer.InitializeAsync(db);}catch(InvalidOperationException){rejected=true;}
 Check(rejected,name+"の拒否");Check(await Fingerprint(db)==before,name+"でschema・行を変更しない");
}
await Run(async db=>{await Execute(db,"CREATE TABLE PrivateData (Id TEXT PRIMARY KEY, Value TEXT); INSERT INTO PrivateData VALUES ('synthetic','keep')");await RejectedUnchanged(db,"未知のDB");});
await Run(async db=>{await SqliteStorageInitializer.InitializeAsync(db);await Execute(db,"INSERT INTO __EFMigrationsHistory VALUES ('20990101000000_Unknown','10.0.12')");await RejectedUnchanged(db,"未知migration");});
await Run(async db=>{await SqliteStorageInitializer.InitializeAsync(db);await Execute(db,"ALTER TABLE AspNetUsers ADD COLUMN Unsupported TEXT");await RejectedUnchanged(db,"既知履歴・不一致schema");});
await Run(async db=>{await SqliteStorageInitializer.InitializeAsync(db);await Execute(db,"DELETE FROM __EFMigrationsHistory WHERE MigrationId=(SELECT min(MigrationId) FROM __EFMigrationsHistory)");await RejectedUnchanged(db,"途中欠落の履歴");});
var folder=Path.Combine(Path.GetTempPath(),"sem-storage-synthetic-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
try{
 var original=Path.Combine(folder,"original.db");var copy=Path.Combine(folder,"isolated-copy.db");
 await Run(async db=>{
  var script=db.GetService<IMigrator>().GenerateScript(Migration.InitialDatabase,SqliteStorageInitializer.BaselineId,MigrationsSqlGenerationOptions.NoTransactions);
  await Execute(db,script);await SeedIdentity(db);
 },"Data Source="+original+";Pooling=False");
 var before=SHA256.HashData(await File.ReadAllBytesAsync(original));File.Copy(original,copy);
 await Run(async db=>{
  await SqliteStorageInitializer.InitializeAsync(db);
  Check((await db.Users.SingleAsync()).Email=="synthetic@example.invalid","隔離コピー更新でメール保持");
  Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"隔離コピーを最新へ更新");
 },"Data Source="+copy+";Pooling=False");
 var after=SHA256.HashData(await File.ReadAllBytesAsync(original));
 Check(before.SequenceEqual(after),"コピー更新が元DBを変更しない");
}finally{Directory.Delete(folder,true);}

// 通知設定拡張：直前migrationの合成DBを更新し、追加分以外のschema・行・索引・FKが一致すること。比較は行IDの順序に依存しない。
async Task<long> Scalar(ApplicationDbContext db,string sql){using var c=db.Database.GetDbConnection().CreateCommand();c.CommandText=sql;return Convert.ToInt64(await c.ExecuteScalarAsync());}
async Task<List<string[]>> Rows(ApplicationDbContext db,string sql){var list=new List<string[]>();using var c=db.Database.GetDbConnection().CreateCommand();c.CommandText=sql;using var r=await c.ExecuteReaderAsync();while(await r.ReadAsync())list.Add(Enumerable.Range(0,r.FieldCount).Select(i=>r.IsDBNull(i)?"<null>":Convert.ToString(r.GetValue(i),System.Globalization.CultureInfo.InvariantCulture)!).ToArray());return list;}
async Task<bool> Rejects(ApplicationDbContext db,string sql){try{await Execute(db,sql);return false;}catch(SqliteException){return true;}}
// 指定値以外のNOT NULL列（既定値なし）には型に応じた合成値を入れる。
async Task Insert(ApplicationDbContext db,string table,Dictionary<string,string> values){
 var cols=await Rows(db,"SELECT name,type,\"notnull\",dflt_value FROM pragma_table_info('"+table+"')");
 var names=new List<string>();var vals=new List<string>();
 foreach(var c in cols){
  if(values.TryGetValue(c[0],out var v)){names.Add("\""+c[0]+"\"");vals.Add(v);}
  else if(c[2]=="1"&&c[3]=="<null>"){names.Add("\""+c[0]+"\"");vals.Add(c[1].ToUpperInvariant().Contains("INT")?"0":"''");}
 }
 await Execute(db,"INSERT INTO \""+table+"\" ("+string.Join(",",names)+") VALUES ("+string.Join(",",vals)+")");
}
// 以後のmigration（AddMailSettings）で増える表・索引。過去のmigrationの更新検査では「以後の追加」として除いて比べる。
string[] MailKeys=["index:IX_MailSettingsRevisions_CreatedBy","index:IX_MailSettingsRevisions_VerifiedBy","index:IX_MailSettingsState_ActiveRevisionId","index:IX_MailSettingsState_ChangedBy","index:IX_MailSettingsState_PreviousRevisionId","table:MailSettingsRevisions","table:MailSettingsState"];
// 以後のmigration（AddNotificationSettings）で増える表・索引。同様に除いて比べる。
// 以後のmigration（AddUserLastLogin。要件F01）で増える表とFK。
string[] LastLoginKeys=["table:PartExceptionRequests","index:IX_PartExceptionRequests_EventId_Status","index:IX_PartExceptionRequests_EventId_UserId_SlotId","index:IX_PartExceptionRequests_UserId","table:RegistrationMailItems","index:IX_RegistrationMailItems_UserId","index:IX_RegistrationMailItems_Status_Due","index:IX_RegistrationMailItems_OperationId","index:IX_RegistrationMailItems_EventId_UserId_Status","table:EventPhaseNotices","table:AccountDeletionMails","index:IX_AccountDeletionMails_Status_Due","table:NoticeDeliveries","index:IX_NoticeDeliveries_Status_Due","index:IX_NoticeDeliveries_UserId","table:EventChangeNotices","index:IX_EventSlotLocks_EventId_UserId","index:IX_EventSlotLocks_UserId","table:EventSlotLocks","index:IX_AccountDevices_UserId_Class_Browser_Os","table:AccountDevices","table:UserServiceNoticeOptOuts","table:UserNotificationKindSettings","index:IX_ApprovalRecords_ApplicantId","index:IX_ApprovalRecords_DecidedAt","index:IX_ApprovalRecords_Kind_RequestId","table:ApprovalRecords","index:IX_EventCheckinItems_EventId_SortOrder","index:IX_EventCheckinConfirmations_UserId","table:EventCheckinItems","table:CheckinItemPresets","table:EventCheckinConfirmations","index:IX_EventSpectatorWaits_EventId_Sequence","index:IX_EventSpectatorWaits_RegisteredBy","index:IX_EventSpectatorWaits_UserId","table:EventSpectatorWaits","index:IX_AdminNotificationDeliveries_Status_Due","index:IX_AdminNotificationDeliveries_UserId","table:AdminNotificationDeliveries","table:AdminNotificationPreferences","table:UserLastLogins","table:EventPresetSections","index:IX_AccountDeletionRequests_DecidedBy","index:IX_AccountDeletionRequests_Status_CreatedAt","index:IX_AccountDeletionRequests_UserId","index:IX_DeletedAccounts_RecoveredToUserId","index:IX_DeletedAccounts_RecoveryKeyHash","index:IX_DeletedAccounts_RequestId","table:AccountDeletionRequests","table:DeletedAccounts","index:IX_AccountRecoveryRequests_DecidedBy","index:IX_AccountRecoveryRequests_DeletedUserId","index:IX_AccountRecoveryRequests_Status_CreatedAt","index:IX_AccountRecoveryRequests_UserId","table:AccountRecoveryRequests","index:IX_SelfReleaseRequests_EventId_Status","index:IX_SelfReleaseRequests_EventId_UserId_Target","index:IX_SelfReleaseRequests_UserId","table:SelfReleaseRequests","index:IX_NoticeAnswers_UserId","index:IX_NoticeOperationQuestions_OperationId_SortOrder","index:IX_NoticeQuestions_SetId_SortOrder","index:IX_NoticeQuestionSets_OwnerId_DeletedAt","table:NoticeAnswers","table:NoticeOperationQuestions","table:NoticeQuestions","table:NoticeQuestionSets"]; // 以後のmigration（AddAccountDeletion、AddNoticeQuestions）の表・索引も「以後の追加」として除く
bool IsLastLoginFk(string[] row)=>row[0]=="PartExceptionRequests"||row[0]=="UserLastLogins"||row[0]=="EventSlotLocks"||row[0]=="EventChangeNotices"||row[0]=="EventPhaseNotices"||row[0]=="RegistrationMailItems"||row[0]=="NoticeDeliveries"||row[0]=="AccountDevices"||row[0]=="UserServiceNoticeOptOuts"||row[0]=="UserNotificationKindSettings"||row[0]=="AccountDeletionRequests"||row[0]=="DeletedAccounts"||row[0]=="AccountRecoveryRequests"||row[0]=="AdminNotificationPreferences"||row[0]=="AdminNotificationDeliveries"||row[0]=="SelfReleaseRequests"||row[0]=="EventSpectatorWaits"||row[0]=="EventCheckinItems"||row[0]=="EventCheckinConfirmations"||row[0]=="NoticeQuestionSets"||row[0]=="NoticeQuestions"||row[0]=="NoticeOperationQuestions"||row[0]=="NoticeAnswers";
string[] NotifKeys=["index:IX_EventNotificationSettings_UserId","table:EventNotificationSettings","table:UserEventNotificationDefaults"];
// 以後のmigration（AddNotificationMailDelivery。T64-2）で増える表・索引。同様に除いて比べる。
string[] MailDeliveryKeys=["index:IX_EventMailDeliveries_EventId_EntryId_UserId","index:IX_EventMailDeliveries_Status_Due","index:IX_EventMailDeliveries_UserId","table:EventMailDeliveries"];
// 以後のmigration（AddEventRollbackOperations。T57 PR③b）で増える表・索引。同様に除いて比べる。
string[] RollbackMailKeys=["index:IX_EventRollbackMails_EventId","index:IX_EventRollbackMails_OperationId_UserId","index:IX_EventRollbackMails_Status_Due","index:IX_EventRollbackMails_UserId","table:EventRollbackMails"]; // 以後のmigration（AddEventRollbackMails。T57 PR⑤）で増える表・索引
string[] RollbackKeys=["index:IX_EventRollbackAffectedUsers_UserId","index:IX_EventRollbackOperations_ActorId","index:IX_EventRollbackOperations_EventId_AcceptedAt","table:EventRollbackAffectedUsers","table:EventRollbackOperations"];
// 以後のmigration（AddMailTemplates。T30 第3段 ③-1）で増える表・索引。同様に除いて比べる。
string[] MailTemplateKeys=["index:IX_MailTemplateSettings_UpdatedBy","index:IX_MailTemplates_UpdatedBy","table:MailTemplateSettings","table:MailTemplates"];
string[] ManualMailKeys=["index:IX_ManualNotificationMailDeliveries_Status_Due","table:ManualNotificationMailAdmissions","table:ManualNotificationMailDeliveries"];
// 以後のmigration（AddNoticeQuestions）で増える設問の4表。過去のmigrationの更新検査では「以後の追加」として除く。
bool NotNoticeTable(string t)=>t is not ("PartExceptionRequests" or "RegistrationMailItems" or "EventPhaseNotices" or "AccountDeletionMails" or "NoticeDeliveries" or "NoticeQuestionSets" or "NoticeQuestions" or "NoticeOperationQuestions" or "NoticeAnswers");
bool NotMail(string key)=>!MailTemplateKeys.Contains(key)&&!ManualMailKeys.Contains(key)&&!MailKeys.Contains(key)&&!NotifKeys.Contains(key)&&!LastLoginKeys.Contains(key)&&!MailDeliveryKeys.Contains(key)&&!RollbackKeys.Contains(key)&&!RollbackMailKeys.Contains(key);
bool IsNotifFk(string[] row)=>row[0]=="EventNotificationSettings"||row[0]=="UserEventNotificationDefaults";
bool IsMailFk(string[] row)=>row[0]=="MailSettingsRevisions"||row[0]=="MailSettingsState";
bool IsMailDeliveryFk(string[] row)=>row[0]=="EventMailDeliveries";
bool NotRollback(string key)=>!LastLoginKeys.Contains(key)&&!MailTemplateKeys.Contains(key)&&!ManualMailKeys.Contains(key)&&!RollbackKeys.Contains(key)&&!RollbackMailKeys.Contains(key);
bool IsRollbackFk(string[] row)=>row[0]=="EventRollbackOperations"||row[0]=="EventRollbackAffectedUsers";
bool IsRollbackMailFk(string[] row)=>row[0]=="EventRollbackMails";
bool IsMailTemplateFk(string[] row)=>row[0]=="MailTemplates"||row[0]=="MailTemplateSettings";
// 以後のmigration（AddDesignStyle）で UserThemePreferences・SiteThemePreferences は列とCHECKの追加で作り直されるため、SchemaMap では内容を比べない（専用の検査で確かめる）。
// 以後のmigration（AddManualNotificationMail。T58 PR-1）で増える表・索引・FK。UserNotificationPreferences は列の追加と CHECK の置き換えで作り直されるため、SchemaMap では内容を比べない（専用の検査で確かめる）。
bool IsManualMailFk(string[] row)=>row[0]=="ManualNotificationMailAdmissions"||row[0]=="ManualNotificationMailDeliveries";
bool NotMailFk(string[] row)=>!IsMailTemplateFk(row)&&!IsManualMailFk(row)&&!IsMailFk(row)&&!IsNotifFk(row)&&!IsLastLoginFk(row)&&!IsMailDeliveryFk(row)&&!IsRollbackFk(row)&&!IsRollbackMailFk(row);
// 表 EventParticipantQrs の列・索引 IX_EventParticipantQrs_EventId_ShortCodeHash は以後のmigration（AddCheckinShortCode）で加わる。過去の更新検査では比べず、専用の検査（（受付コード））で確認する。
// 表 ServiceSettings は以後のmigration（AddDailyDigestHour）で列とCHECKが加わる。過去のmigrationの更新検査では比べず、専用の検査（（日次ダイジェスト時刻））で確認する。
async Task<Dictionary<string,string>> SchemaMap(ApplicationDbContext db)=>(await Rows(db,"SELECT type||':'||name,CASE WHEN name IN ('UserNotificationPreferences','EventNotificationSettings','UserThemePreferences','SiteThemePreferences','EventParticipantQrs') THEN '-' WHEN type='table' AND name='EventPushRules' THEN replace(sql,', \"LeadMinutes\" INTEGER NULL','') WHEN type='table' AND name='ManualNotificationOperations' THEN replace(sql,', \"ConfirmMode\" TEXT NOT NULL DEFAULT ''None''','') WHEN type='table' AND name='ManualNotificationRecipients' THEN replace(sql,', \"ConfirmedAt\" INTEGER NULL','') WHEN type='table' AND name='PasskeyDeletionProofs' THEN replace(replace(replace(sql,', \"EmailConfirmedAt\" INTEGER NULL',''),', \"EmailSentAt\" INTEGER NULL',''),', \"EmailTokenHash\" TEXT NULL','') WHEN type='table' AND name='PushDevices' THEN replace(sql,', \"AccountDeviceId\" TEXT NULL','') WHEN type='table' AND name='SessionEvents' THEN replace(replace(replace(sql,', \"WaitlistEnabled\" INTEGER NOT NULL DEFAULT 0',''),', \"WaitlistDeadline\" TEXT NULL',''),', \"ViewAfterRecruitment\" INTEGER NOT NULL DEFAULT 0','') ELSE sql END FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','ServiceSettings','IX_EventParticipantQrs_EventId_ShortCodeHash')")).ToDictionary(r=>r[0],r=>r[1]);
string[] NewColumns=["PushMode","ForceReason","DeliveryRetentionDays","Detail","SelfReleaseAllowed","DailyDigestHourJst","DailyDigestMinuteJst","PartStartScope","PartStartScopeArmedAt","PartStartScopeArmedProgressVersion","WaitlistEnabled","WaitlistDeadline","BeforeState","AfterState","AccountDeviceId","TableDensity","LeadMinutes","ConfirmMode","ConfirmedAt","EmailTokenHash","EmailSentAt","EmailConfirmedAt","ViewAfterRecruitment"];
// 追加列を除いた全列の行を、列名・行文字列の順序に依存せず比較用に直す。
async Task<Dictionary<string,string>> TableData(ApplicationDbContext db,IEnumerable<string> tables){
 var map=new Dictionary<string,string>();
 foreach(var t in tables){
  var cols=(await Rows(db,"SELECT name FROM pragma_table_info('"+t+"') ORDER BY name")).Select(r=>r[0]).Where(n=>!NewColumns.Contains(n)).Select(n=>"\""+n+"\"").ToArray();
  var rows=(await Rows(db,"SELECT "+string.Join(",",cols)+" FROM \""+t+"\"")).Select(r=>string.Join("\u001f",r)).Order(StringComparer.Ordinal);
  map[t]=string.Join("\n",rows);
 }
 return map;
}
string FkList(IEnumerable<string[]> rows)=>string.Join("|",rows.Select(r=>string.Join(",",r)));
await Run(async db=>{
 const string previous="20261018124439_AddEventIcon";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==43,"更新前は直前migrationまで");
 await SeedIdentity(db);
 if(await Scalar(db,"SELECT COUNT(*) FROM ServiceSettings")==0)await Insert(db,"ServiceSettings",new(){["Id"]="1",["Name"]="'合成サイト'",["Description"]="'合成説明'",["RowVersion"]="3"});
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 await Insert(db,"ManualNotificationOperations",new(){["Id"]="'mno:synthetic'",["EventId"]="'synthetic-event'",["ActorId"]="'synthetic-user'",["RequestHash"]="'"+new string('a',64)+"'",["PreviewFingerprint"]="'"+new string('b',64)+"'",["Subject"]="'件名'",["Body"]="'本文'",["RecipientCount"]="1",["AcceptedAt"]="1800000000"});
 await Insert(db,"Messages",new(){["Id"]="'"+new string('e',64)+"'",["UserId"]="'synthetic-user'",["Title"]="'件名'",["Body"]="'本文'"});
 await Insert(db,"ManualNotificationRecipients",new(){["Id"]="'"+new string('e',64)+"'",["PushState"]="'Pending'",["OperationId"]="'mno:synthetic'",["EventId"]="'synthetic-event'",["UserId"]="'synthetic-user'"});
 await Insert(db,"Audits",new(){["Id"]="'audit-synthetic'",["ActorId"]="'synthetic-user'",["Action"]="'EventCreated'",["EntityId"]="'synthetic-event'",["At"]="1800000000"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 var changed=new HashSet<string>{"table:EventQuestions","table:ManualNotificationOperations","table:ServiceSettings","table:Audits","table:BusinessNotifications","table:SessionEvents","table:UserThemePreferences","table:SiteThemePreferences","table:EventPushRules"}; // EventPushRules は以後の AddEventNotificationLeadMinutes（NULL可の列の追加だけ）。 // UserThemePreferences・SiteThemePreferences は以後の AddDesignStyle（列とCHECKの追加だけ）、BusinessNotifications は以後の AddProxyAnswersNotificationKind（Kind のCHECKだけ）、SessionEvents は以後の AddEventSelfReleaseSetting（列の追加だけ）
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(NotMail).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(new[]{"index:IX_BackupSchedules_UpdatedBy","table:BackupSchedules","table:UserNotificationPreferences"})&&MailKeys.All(schemaAfter.ContainsKey),"追加は新表だけ（通知設定表と、以後に追加したバックアップ時刻設定表・メール設定表とその索引）");
 Check(!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"既存の表・索引を失わない");
 Check(schemaBefore.Keys.Where(k=>!changed.Contains(k)).All(k=>schemaBefore[k]==schemaAfter[k]),"追加分以外のschema（索引・CHECK・FK含む）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"全表の既存列の行が一致（追加列を除く）");
 Check(dataBefore["ManualNotificationOperations"].Length>0&&dataBefore["ServiceSettings"].Length>0&&dataBefore["ManualNotificationRecipients"].Length>0,"比較対象の合成行が存在");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationOperations WHERE Id='mno:synthetic' AND PushMode='On' AND ForceReason IS NULL")==1,"既存の任意通知操作行はOn・理由NULL");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ServiceSettings WHERE Id=1 AND DeliveryRetentionDays=90")==1,"既存のサイト設定は保持日数90");
 Check(await Scalar(db,"SELECT COUNT(*) FROM Audits WHERE Id='audit-synthetic' AND Detail IS NULL")==1,"既存の監査行はDetailがNULL");
 foreach(var t in new[]{"ManualNotificationOperations","ServiceSettings","Audits"}){
  var oldIndexes=schemaBefore.Keys.Count(k=>k.StartsWith("index:")&&(schemaBefore[k]??"").Contains("\""+t+"\""));
  var newIndexes=schemaAfter.Keys.Count(k=>k.StartsWith("index:")&&(schemaAfter[k]??"").Contains("\""+t+"\""));
  Check(oldIndexes==newIndexes,t+"の索引数を保持");
 }
 Check(FkList((await Rows(db,fkSql)).Where(r=>r[0]!="UserNotificationPreferences"&&r[0]!="BackupSchedules"&&NotMailFk(r)))==fkBefore,"既存FK（Restrict含む）が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0,"外部キー違反なし");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_list('UserNotificationPreferences') WHERE \"table\"='AspNetUsers' AND \"from\"='UserId' AND on_delete='RESTRICT'")==1,"通知設定表→ユーザーはRestrict");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserNotificationPreferences")==0,"行なし＝受信（既存利用者に行を作らない）");
 var op=new Dictionary<string,string>{["EventId"]="'synthetic-event'",["ActorId"]="'synthetic-user'",["RequestHash"]="'"+new string('a',64)+"'",["PreviewFingerprint"]="'"+new string('b',64)+"'",["Subject"]="'件名'",["Body"]="'本文'",["RecipientCount"]="1",["AcceptedAt"]="1800000001"};
 Dictionary<string,string> With(string id,string? mode,string? reason){var d=new Dictionary<string,string>(op){["Id"]="'"+id+"'"};if(mode!=null)d["PushMode"]=mode;if(reason!=null)d["ForceReason"]=reason;return d;}
 async Task<bool> RejectsOp(Dictionary<string,string> d)=>await Rejects(db,"INSERT INTO ManualNotificationOperations ("+string.Join(",",d.Keys)+") VALUES ("+string.Join(",",d.Values)+")");
 await Insert(db,"ManualNotificationOperations",With("o-default",null,null));
 Check(await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationOperations WHERE Id='o-default' AND PushMode='On' AND ForceReason IS NULL")==1,"PushMode既定On・理由NULL");
 await Insert(db,"ManualNotificationOperations",With("o-off","'Off'",null));
 await Insert(db,"ManualNotificationOperations",With("o-forced","'Forced'","'訓練のため全員へ送る'"));
 await Insert(db,"ManualNotificationOperations",With("o-forced200","'Forced'","'"+new string('あ',200)+"'"));
 Check(await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationOperations WHERE PushMode IN ('Off','Forced')")==3,"Off・Forced（理由あり・200字）を許可");
 Check(await RejectsOp(With("o-bad1","'Always'",null)),"PushModeの不正値を拒否");
 Check(await RejectsOp(With("o-bad2","'Forced'",null)),"Forced＋理由なしを拒否");
 Check(await RejectsOp(With("o-bad3","'Forced'","'   '")),"Forced＋空白だけの理由を拒否");
 Check(await RejectsOp(With("o-bad4","'Forced'","'"+new string('あ',201)+"'")),"Forced＋201字の理由を拒否");
 Check(await RejectsOp(With("o-bad5","'On'","'理由'")),"On＋理由ありを拒否");
 Check(await RejectsOp(With("o-bad6","'Off'","''")),"Off＋空文字の理由を拒否");
 foreach(var bad in new[]{"-2","-100"})Check(await Rejects(db,"UPDATE ServiceSettings SET DeliveryRetentionDays="+bad),"保持日数"+bad+"を拒否");
 foreach(var ok in new[]{"-1","0","90","2000000000"}){await Execute(db,"UPDATE ServiceSettings SET DeliveryRetentionDays="+ok);Check(await Scalar(db,"SELECT DeliveryRetentionDays FROM ServiceSettings")==long.Parse(ok),"保持日数"+ok+"を許可");}
 await Execute(db,"UPDATE ServiceSettings SET DeliveryRetentionDays=90");
 const string pref="INSERT INTO UserNotificationPreferences (UserId,ManualPushOptedOut,DailyDigestOptedOut,Version,ChangedAt) VALUES ";
 Check(await Rejects(db,pref+"('synthetic-user',0,0,0,1)"),"通知設定Version0を拒否");
 Check(await Rejects(db,pref+"('synthetic-user',2,0,1,1)"),"通知設定の真偽値2を拒否");
 Check(await Rejects(db,pref+"('synthetic-user',0,2,1,1)"),"日次ダイジェストの真偽値2を拒否");
 Check(await Rejects(db,pref+"('no-such-user',0,0,1,1)"),"存在しない利用者への通知設定を拒否");
 await Execute(db,pref+"('synthetic-user',1,0,1,1800000002)");
 Check(await Rejects(db,pref+"('synthetic-user',0,0,1,1)"),"利用者ごとに1行（主キー）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"通知設定を持つ利用者の削除はRestrict");
 // 既存サービスと同じ形（PushModeを指定しない）のEF経由INSERTで既定Onになる。
 db.Set<Sem.Web.Core.ManualNotificationOperation>().Add(new Sem.Web.Core.ManualNotificationOperation{Id="o-ef",EventId="synthetic-event",ActorId="synthetic-user",RequestHash=new string('c',64),PreviewFingerprint=new string('d',64),Subject="EF",Body="本文",RecipientCount=1,AcceptedAt=1800000003});
 await db.SaveChangesAsync();
 Check(await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationOperations WHERE Id='o-ef' AND PushMode='On' AND ForceReason IS NULL")==1,"EF経由の既存形INSERTはOn・理由NULL");
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"更新後の再初期化で全schema・全行が不変");
});
// 監査の変更内容列（N04の第1段階）：直前migration（AddNotificationPreferences）の隔離合成DBを更新し、列追加以外が変わらないことを確認する。
await Run(async db=>{
 const string previous="20261206073847_AddNotificationPreferences";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==44,"（監査）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"Audits",new(){["Id"]="'audit-old'",["ActorId"]="'synthetic-user'",["Action"]="'EventCreated'",["EntityId"]="'synthetic-event'",["At"]="1800000000"});
 await Insert(db,"Audits",new(){["Id"]="'audit-old2'",["ActorId"]="'synthetic-user'",["Action"]="'EventOverviewSaved'",["EntityId"]="'synthetic-event'",["At"]="1800000001"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（監査）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(NotMail).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(new[]{"index:IX_BackupSchedules_UpdatedBy","table:BackupSchedules"})&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（監査）増えたのは以後に追加したバックアップ時刻設定表・メール設定表とその索引だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits"&&k!="table:BusinessNotifications"&&k!="table:SessionEvents").All(k=>schemaBefore[k]==schemaAfter[k]),"（監査）Audits以外のschemaが一致（BusinessNotifications・SessionEvents は以後の通知種別・本人取消の許可設定の追加で別に検査）");
 Check(schemaBefore["table:Audits"]!=schemaAfter["table:Audits"]&&schemaAfter["table:Audits"].Contains("\"Detail\" TEXT")&&schemaAfter["table:Audits"].Contains("CK_Audit_Detail"),"（監査）Auditsの変更は Detail列とCHECKだけ");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["Audits"].Length>0,"（監査）全表の既存列の行が一致（既存の監査行を含む）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM Audits WHERE Detail IS NULL")==2&&await Scalar(db,"SELECT COUNT(*) FROM Audits")==2,"（監査）既存行はDetailがNULL");
 Check(FkList((await Rows(db,fkSql)).Where(r=>r[0]!="BackupSchedules"&&NotMailFk(r)))==fkBefore,"（監査）FKが一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0,"（監査）外部キー違反なし");
 Check((await Rows(db,"SELECT type FROM pragma_table_info('Audits') WHERE name='Detail' AND \"notnull\"=0")).Count()==1,"（監査）Detailはnullable TEXT");
 const string ins="INSERT INTO Audits (Id,ActorId,Action,EntityId,At,Detail) VALUES ";
 await Execute(db,ins+"('a-null','u','A','e',1,NULL)");
 await Execute(db,ins+"('a-1','u','A','e',2,'x')");
 await Execute(db,ins+"('a-1000','u','A','e',3,'"+new string('あ',1000)+"')");
 Check(await Scalar(db,"SELECT COUNT(*) FROM Audits WHERE Id IN ('a-null','a-1','a-1000')")==3,"（監査）NULL・1字・1000字を許可");
 Check(await Rejects(db,ins+"('a-empty','u','A','e',4,'')"),"（監査）空文字のDetailを拒否");
 Check(await Rejects(db,ins+"('a-1001','u','A','e',5,'"+new string('あ',1001)+"')"),"（監査）1001字のDetailを拒否");
 Check(await Rejects(db,"UPDATE Audits SET Detail='' WHERE Id='a-1'"),"（監査）更新で空文字にできない");
 // 既存サービスと同じ形（Detailを指定しない）のEF経由INSERTではNULLになる。
 db.Set<Sem.Web.Runtime.Audit>().Add(new Sem.Web.Runtime.Audit{ActorId="synthetic-user",Action="EventCreated",EntityId="synthetic-event",At=1800000009});
 await db.SaveChangesAsync();
 Check(await Scalar(db,"SELECT COUNT(*) FROM Audits WHERE At=1800000009 AND Detail IS NULL")==1,"（監査）EF経由の既存形INSERTはDetailがNULL");
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"（監査）更新後の再初期化で全schema・全行が不変");
});
// バックアップ時刻設定の表（migration AddBackupSchedule）：直前migration（AddAuditDetail）の隔離合成DBを更新し、表の追加以外が変わらないことを確認する。
await Run(async db=>{
 const string previous="20261206163605_AddAuditDetail";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==45,"（バックアップ時刻）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"Audits",new(){["Id"]="'audit-old'",["ActorId"]="'synthetic-user'",["Action"]="'EventCreated'",["EntityId"]="'synthetic-event'",["At"]="1800000000"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=await Rows(db,fkSql);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（バックアップ時刻）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits"&&k!="table:BusinessNotifications"&&k!="table:SessionEvents").All(k=>schemaBefore[k]==schemaAfter[k]),"（バックアップ時刻）既存のschema（表・索引・CHECK・FK）が一致（BusinessNotifications・SessionEvents は以後の通知種別・本人取消の許可設定の追加で別に検査）");
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(NotMail).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(["index:IX_BackupSchedules_UpdatedBy","table:BackupSchedules"]),"（バックアップ時刻）増えたのは表 BackupSchedules とその索引だけ（以後のメール設定表を除く）");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["Audits"].Length>0,"（バックアップ時刻）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM BackupSchedules")==0,"（バックアップ時刻）新しい表は空（行なし＝既定値）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>r[0]!="BackupSchedules"&&NotMailFk(r)))==FkList(fkBefore),"（バックアップ時刻）既存のFKが一致");
 Check((await Rows(db,fkSql)).Where(r=>r[0]=="BackupSchedules").Select(r=>string.Join(",",r)).SequenceEqual(["BackupSchedules,AspNetUsers,UpdatedBy,Id,RESTRICT"]),"（バックアップ時刻）FKは利用者へRestrictだけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0,"（バックアップ時刻）外部キー違反なし");
 const string ins="INSERT INTO BackupSchedules (Id,TimeOfDayMinutesJst,Version,UpdatedAt,UpdatedBy) VALUES ";
 Check(await Rejects(db,ins+"(2,210,1,1,'synthetic-user')"),"（バックアップ時刻）Id=1以外の行を拒否");
 Check(await Rejects(db,ins+"(1,-1,1,1,'synthetic-user')"),"（バックアップ時刻）時刻 -1 を拒否");
 Check(await Rejects(db,ins+"(1,1440,1,1,'synthetic-user')"),"（バックアップ時刻）時刻 1440 を拒否");
 Check(await Rejects(db,ins+"(1,210,0,1,'synthetic-user')"),"（バックアップ時刻）版0を拒否");
 Check(await Rejects(db,ins+"(1,210,1,-1,'synthetic-user')"),"（バックアップ時刻）更新日時の負数を拒否");
 Check(await Rejects(db,ins+"(1,210,1,1,'no-such-user')"),"（バックアップ時刻）存在しない利用者を拒否（FK）");
 Check(await Rejects(db,ins+"(1,NULL,1,1,'synthetic-user')")&&await Rejects(db,ins+"(1,210,1,1,NULL)"),"（バックアップ時刻）NULLを拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM BackupSchedules")==0,"（バックアップ時刻）拒否した行は残らない");
 await Execute(db,ins+"(1,0,1,1,'synthetic-user')");
 await Execute(db,"UPDATE BackupSchedules SET TimeOfDayMinutesJst=1439,Version=2 WHERE Id=1");
 Check(await Scalar(db,"SELECT COUNT(*) FROM BackupSchedules WHERE TimeOfDayMinutesJst=1439")==1,"（バックアップ時刻）0〜1439を許可");
 Check(await Rejects(db,"UPDATE BackupSchedules SET TimeOfDayMinutesJst=1440 WHERE Id=1")&&await Rejects(db,"UPDATE BackupSchedules SET Version=0 WHERE Id=1"),"（バックアップ時刻）更新でも範囲外・版0を拒否");
 Check(await Rejects(db,ins+"(1,210,1,1,'synthetic-user')"),"（バックアップ時刻）行は1つだけ（主キー）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（バックアップ時刻）変更者の利用者の削除はRestrict");
 await Execute(db,"DELETE FROM BackupSchedules");
 // 既存サービスと同じ使い方（EF経由）：モデルの既定値は 03:30（210）、Id は 1。
 db.Set<Sem.Web.Core.BackupSchedule>().Add(new Sem.Web.Core.BackupSchedule{Version=1,UpdatedAt=1800000009,UpdatedBy="synthetic-user"});
 await db.SaveChangesAsync();
 Check(await Scalar(db,"SELECT COUNT(*) FROM BackupSchedules WHERE Id=1 AND TimeOfDayMinutesJst=210 AND Version=1")==1,"（バックアップ時刻）EF経由の既定は Id=1・03:30（210分）");
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"（バックアップ時刻）更新後の再初期化で全schema・全行が不変");
});
// 代理の回答更新の通知種別（migration AddProxyAnswersNotificationKind。代理登録の設計書 PR④）：直前migration（AddBackupSchedule）の隔離合成DBを更新し、
// BusinessNotifications の Kind のCHECKに Answers が加わる以外（列・既存行・索引・他のCHECK・FK）が変わらないことを確認する。SQLiteでは表の作り直しになる。
await Run(async db=>{
 const string previous="20261208033409_AddBackupSchedule";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==46,"（通知種別）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 await Insert(db,"Phases",new(){["Id"]="'synthetic-phase'",["EventId"]="'synthetic-event'",["Kind"]="'Custom'",["Name"]="'合成'",["MaxPicks"]="3",["IsActive"]="1"});
 foreach(var (id,kind) in new[]{("reg:synthetic","Register"),("rel:synthetic","Release"),("ans:synthetic","Answers"),("prg:synthetic","Register")})
  await Insert(db,"RegistrationOperations",new(){["Id"]="'"+id+"'",["EventId"]="'synthetic-event'",["ActorId"]="'synthetic-user'",["SubjectId"]="'synthetic-user'",["PhaseId"]="'synthetic-phase'",["Kind"]="'"+kind+"'",["Reason"]="''",["At"]="'2026-01-01T00:00:00Z'",["RequestHash"]="'h'",["ResultJson"]="'[]'"});
 const string bn="INSERT INTO BusinessNotifications (Id,EventId,UserId,Kind,CreatedAt,ProtectedPayload,Due,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ";
 await Execute(db,bn+"('reg:synthetic','synthetic-event','synthetic-user','Register','2026-01-01T00:00:00Z','p1',1800000000,'Pending',0,NULL,NULL,NULL,NULL)");
 await Execute(db,bn+"('rel:synthetic','synthetic-event','synthetic-user','Release','2026-01-01T00:00:01Z','p2',1800000001,'Sent',1,NULL,NULL,1800000002,NULL)");
 await Execute(db,bn+"('prg:synthetic','synthetic-event','synthetic-user','Register','2026-01-01T00:00:02Z','p3',1800000003,'Sending',2,'claim',1800000099,NULL,'Transient')");
 Check(await Rejects(db,bn+"('ans:synthetic','synthetic-event','synthetic-user','Answers','2026-01-01T00:00:03Z','p4',1800000004,'Pending',0,NULL,NULL,NULL,NULL)"),"（通知種別）更新前は Answers を拒否");
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 const string colSql="SELECT name,type,\"notnull\",dflt_value,pk FROM pragma_table_info('BusinessNotifications') ORDER BY name";
 var colsBefore=FkList(await Rows(db,colSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（通知種別）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaBefore.Keys.OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(schemaAfter.Keys.Where(NotMail).OrderBy(k=>k,StringComparer.Ordinal)),"（通知種別）表・索引の集合が不変（増減なし。以後のメール設定表を除く）");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits"&&k!="table:BusinessNotifications"&&k!="table:SessionEvents").All(k=>schemaBefore[k]==schemaAfter[k]),"（通知種別）BusinessNotifications 以外のschema（索引の定義を含む）が全て一致（SessionEvents は以後の本人取消の許可設定の列追加で別に検査）");
 foreach(var ix in new[]{"index:IX_BusinessNotifications_EventId","index:IX_BusinessNotifications_Status_Due","index:IX_BusinessNotifications_UserId"})
  Check(schemaAfter.ContainsKey(ix)&&schemaBefore[ix]==schemaAfter[ix],"（通知種別）索引 "+ix+" を同じ定義で保持");
 static string Normalize(string sql)=>System.Text.RegularExpressions.Regex.Replace(sql,"\\s+"," ");
 var tableBefore=Normalize(schemaBefore["table:BusinessNotifications"]);var tableAfter=Normalize(schemaAfter["table:BusinessNotifications"]);
 Check(tableAfter.Contains("CONSTRAINT \"CK_BusinessNotifications_Kind\" CHECK (\"Kind\" IN ('Register','Release','Answers'))")&&!tableAfter.Contains("IN ('Register','Release'))"),"（通知種別）Kind のCHECKに Answers が加わる");
 foreach(var ck in new[]{"CK_BusinessNotifications_Attempts","CK_BusinessNotifications_Claim","CK_BusinessNotifications_Sent","CK_BusinessNotifications_Status"}){
  var m1=System.Text.RegularExpressions.Regex.Match(tableBefore,"CONSTRAINT \""+ck+"\" CHECK \\((.*?)\\)(?:,| \\))");var m2=System.Text.RegularExpressions.Regex.Match(tableAfter,"CONSTRAINT \""+ck+"\" CHECK \\((.*?)\\)(?:,| \\))");
  Check(m1.Success&&m2.Success&&m1.Groups[1].Value==m2.Groups[1].Value,"（通知種別）他のCHECK "+ck+" を同じ式で保持");
 }
 Check(FkList(await Rows(db,colSql))==colsBefore,"（通知種別）列の集合（名前・型・NOT NULL・既定・主キー）が一致（SQLiteの表の作り直しで物理的な列の並びは名前順になる。読み書きは列名で行う）");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["BusinessNotifications"].Split('\n').Length==3,"（通知種別）全表の既存行が一致（既存の通知3行を含む）");
 Check(FkList((await Rows(db,fkSql)).Where(NotMailFk))==fkBefore,"（通知種別）FK（操作記録・イベント・利用者への Restrict）が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（通知種別）外部キー違反なし・整合性検査OK");
 await Execute(db,bn+"('ans:synthetic','synthetic-event','synthetic-user','Answers','2026-01-01T00:00:03Z','p4',1800000004,'Pending',0,NULL,NULL,NULL,NULL)");
 Check(await Scalar(db,"SELECT COUNT(*) FROM BusinessNotifications WHERE Id='ans:synthetic' AND Kind='Answers'")==1,"（通知種別）更新後は Answers を許可");
 Check(await Rejects(db,bn+"('spe:none','synthetic-event','synthetic-user','Spectate','x','p',1,'Pending',0,NULL,NULL,NULL,NULL)"),"（通知種別）Register／Release／Answers 以外は引き続き拒否");
 Check(await Rejects(db,"UPDATE BusinessNotifications SET Status='Sending' WHERE Id='reg:synthetic'"),"（通知種別）Claim のCHECKを保持（Sending＋claimなしを拒否）");
 Check(await Rejects(db,"UPDATE BusinessNotifications SET Attempts=6 WHERE Id='reg:synthetic'"),"（通知種別）Attempts のCHECKを保持");
 Check(await Rejects(db,bn+"('no-op','synthetic-event','synthetic-user','Answers','x','p',1,'Pending',0,NULL,NULL,NULL,NULL)"),"（通知種別）操作記録の無い通知はFKで拒否");
 Check(await Rejects(db,bn+"('ans:synthetic','synthetic-event','synthetic-user','Answers','x','p',1,'Pending',0,NULL,NULL,NULL,NULL)"),"（通知種別）主キー（操作記録と1対1）を保持");
 Check(await Rejects(db,"DELETE FROM RegistrationOperations WHERE Id='ans:synthetic'"),"（通知種別）通知を持つ操作記録の削除はRestrict");
 // 既存サービスと同じ使い方（EF経由）で Answers を保存できる。
 await Execute(db,"DELETE FROM BusinessNotifications WHERE Id='ans:synthetic'");
 db.BusinessNotifications.Add(new Sem.Web.Core.BusinessNotification{Id="ans:synthetic",EventId="synthetic-event",UserId="synthetic-user",Kind="Answers",CreatedAt="2026-01-01T00:00:04Z",ProtectedPayload="p5",Due=1800000005});
 await db.SaveChangesAsync();
 Check(await Scalar(db,"SELECT COUNT(*) FROM BusinessNotifications WHERE Id='ans:synthetic' AND Kind='Answers' AND Status='Pending'")==1,"（通知種別）EF経由で Answers を保存できる");
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"（通知種別）更新後の再初期化で全schema・全行が不変");
});
// 本人による登録の取り消しのイベントごとの許可設定（migration AddEventSelfReleaseSetting。PR #355）：直前migration（AddProxyAnswersNotificationKind）の隔離合成DBを更新し、
// SessionEvents に SelfReleaseAllowed（INTEGER NOT NULL・既定0）が加わる以外（他の列・既存行・索引・CHECK・FK・他の表）が変わらず、既存のイベントが「許可しない」になることを確認する。
await Run(async db=>{
 const string previous="20261208124027_AddProxyAnswersNotificationKind";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==47,"（本人取消の設定）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'",["RowVersion"]="7"});
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event-2'",["Title"]="'合成イベント2'",["PhaseKind"]="'View'",["ScheduledDate"]="'2026-02-01'",["CreatedAt"]="'2026-01-02T00:00:00Z'",["Capacity"]="5"});
 await Insert(db,"Phases",new(){["Id"]="'synthetic-phase'",["EventId"]="'synthetic-event'",["Kind"]="'Custom'",["Name"]="'合成'",["MaxPicks"]="3",["IsActive"]="1"});
 await Insert(db,"EventAdmins",new(){["EventId"]="'synthetic-event'",["UserId"]="'synthetic-user'",["GrantedAt"]="'2026-01-01T00:00:00Z'"});
 await Insert(db,"Audits",new(){["Id"]="'audit-old'",["ActorId"]="'synthetic-user'",["Action"]="'EventCreated'",["EntityId"]="'synthetic-event'",["At"]="1800000000"});
 Check((await Rows(db,"SELECT name FROM pragma_table_info('SessionEvents') WHERE name='SelfReleaseAllowed'")).Count==0,"（本人取消の設定）更新前は列が無い");
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 const string colSql="SELECT name,type,\"notnull\",dflt_value,pk FROM pragma_table_info('SessionEvents') WHERE name<>'SelfReleaseAllowed' AND name NOT IN ('WaitlistEnabled','WaitlistDeadline','ViewAfterRecruitment') ORDER BY name";
 var colsBefore=FkList(await Rows(db,colSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（本人取消の設定）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaBefore.Keys.OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(schemaAfter.Keys.Where(NotMail).OrderBy(k=>k,StringComparer.Ordinal)),"（本人取消の設定）表・索引の集合が不変（増減なし。以後のメール設定表を除く）");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits"&&k!="table:SessionEvents").All(k=>schemaBefore[k]==schemaAfter[k]),"（本人取消の設定）SessionEvents 以外のschema（索引・CHECK・FK）が全て一致");
 static string Normalize(string sql)=>System.Text.RegularExpressions.Regex.Replace(sql,"\\s+"," ");
 var tableBefore=Normalize(schemaBefore["table:SessionEvents"]);var tableAfter=Normalize(schemaAfter["table:SessionEvents"]);
 Check(tableAfter.Contains("\"SelfReleaseAllowed\" INTEGER NOT NULL DEFAULT 0")&&tableAfter.Replace(", \"SelfReleaseAllowed\" INTEGER NOT NULL DEFAULT 0","").Replace(",\"SelfReleaseAllowed\" INTEGER NOT NULL DEFAULT 0","").Replace(", \"WaitlistEnabled\" INTEGER NOT NULL DEFAULT 0","").Replace(", \"WaitlistDeadline\" TEXT NULL","").Replace(", \"ViewAfterRecruitment\" INTEGER NOT NULL DEFAULT 0","")==tableBefore,"（本人取消の設定）SessionEvents の変更は列 SelfReleaseAllowed（INTEGER NOT NULL DEFAULT 0）の追加だけ（CHECKを含む他の定義は同じ）");
 Check(FkList(await Rows(db,colSql))==colsBefore,"（本人取消の設定）既存の列（名前・型・NOT NULL・既定・主キー）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["SessionEvents"].Split('\n').Length==2,"（本人取消の設定）全表の既存列の行が一致（既存のイベント2行・版・担当管理者・監査を含む）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM SessionEvents WHERE SelfReleaseAllowed=0")==2&&await Scalar(db,"SELECT COUNT(*) FROM SessionEvents")==2,"（本人取消の設定）既存のイベントは全て 0（許可しない）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM SessionEvents WHERE Id='synthetic-event' AND RowVersion=7")==1,"（本人取消の設定）既存行の版（RowVersion）は変わらない");
 Check(FkList((await Rows(db,fkSql)).Where(NotMailFk))==fkBefore,"（本人取消の設定）FKが一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（本人取消の設定）外部キー違反なし・整合性検査OK");
 Check(await Rejects(db,"UPDATE SessionEvents SET SelfReleaseAllowed=NULL WHERE Id='synthetic-event'"),"（本人取消の設定）NULLを拒否（NOT NULL）");
 // 既存の生SQL形（列を指定しない挿入）と、EF経由の新規作成は既定で 0（許可しない）。
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event-3'",["Title"]="'合成イベント3'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-03-01'",["CreatedAt"]="'2026-01-03T00:00:00Z'"});
 db.SessionEvents.Add(new Sem.Web.Core.SessionEvent{Id="synthetic-event-ef",Title="EF",ScheduledDate="2026-04-01",CreatedAt="2026-01-04T00:00:00Z"});
 await db.SaveChangesAsync();db.ChangeTracker.Clear();
 Check(await Scalar(db,"SELECT COUNT(*) FROM SessionEvents WHERE Id IN ('synthetic-event-3','synthetic-event-ef') AND SelfReleaseAllowed=0")==2,"（本人取消の設定）新規イベント（列指定なし・EF経由）は 0（許可しない）");
 await Execute(db,"UPDATE SessionEvents SET SelfReleaseAllowed=1 WHERE Id='synthetic-event'");
 Check((await db.SessionEvents.AsNoTracking().SingleAsync(e=>e.Id=="synthetic-event")).SelfReleaseAllowed&&!(await db.SessionEvents.AsNoTracking().SingleAsync(e=>e.Id=="synthetic-event-2")).SelfReleaseAllowed,"（本人取消の設定）EFでイベントごとの値を読める");
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"（本人取消の設定）更新後の再初期化で全schema・全行が不変");
});
// メール設定の表（migration AddMailSettings。MAIL-SETTINGS-WEB-DESIGN 3.2・10章①）：直前migration（AddEventSelfReleaseSetting）の隔離合成DBを更新し、
// 表 MailSettingsRevisions・MailSettingsState とその索引の追加以外が変わらないこと、各CHECK・FK、秘密（SMTPパスワード）が平文で保存されない構造を確認する。
// パスワードは合成値。保護は使い捨て（メモリ内）の鍵の EphemeralDataProtectionProvider で、実鍵・/data/keys は使わない。
await Run(async db=>{
 const string previous="20261209043412_AddEventSelfReleaseSetting";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==48,"（メール設定）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 await Insert(db,"Audits",new(){["Id"]="'audit-old'",["ActorId"]="'synthetic-user'",["Action"]="'EventCreated'",["EntityId"]="'synthetic-event'",["At"]="1800000000"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（メール設定）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaAfter.ContainsKey(k)&&schemaBefore[k]==schemaAfter[k]),"（メール設定）既存のschema（表・索引・CHECK・FK）が全て一致");
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!MailTemplateKeys.Contains(k)&&!ManualMailKeys.Contains(k)&&!LastLoginKeys.Contains(k)&&!NotifKeys.Contains(k)&&!MailDeliveryKeys.Contains(k)&&!RollbackKeys.Contains(k)&&!RollbackMailKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(MailKeys),"（メール設定）増えたのは表 MailSettingsRevisions・MailSettingsState と外部キー列の索引5件だけ");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["Audits"].Length>0,"（メール設定）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM MailSettingsRevisions")==0&&await Scalar(db,"SELECT COUNT(*) FROM MailSettingsState")==0,"（メール設定）新しい表は空（行なし＝未設定。既存DBへ行を作らない）");
 Check(FkList((await Rows(db,fkSql)).Where(NotMailFk))==fkBefore,"（メール設定）既存のFKが一致");
 Check((await Rows(db,fkSql)).Where(IsMailFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "MailSettingsRevisions,AspNetUsers,CreatedBy,Id,RESTRICT","MailSettingsRevisions,AspNetUsers,VerifiedBy,Id,RESTRICT",
  "MailSettingsState,AspNetUsers,ChangedBy,Id,RESTRICT","MailSettingsState,MailSettingsRevisions,ActiveRevisionId,Id,RESTRICT","MailSettingsState,MailSettingsRevisions,PreviousRevisionId,Id,RESTRICT"]),"（メール設定）FKは利用者・改訂への Restrict だけ（Cascade・SetNull なし）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（メール設定）外部キー違反なし・整合性検査OK");
 // 秘密の列は保護済みのBLOB 1列だけで、パスワード・秘密を平文で置ける列は無い。
 var cols=await Rows(db,"SELECT name,type,\"notnull\" FROM pragma_table_info('MailSettingsRevisions') ORDER BY cid");
 Check(cols.Select(c=>c[0]+":"+c[1]+":"+c[2]).SequenceEqual(["Id:TEXT:1","Host:TEXT:1","Port:INTEGER:1","Security:INTEGER:1","Username:TEXT:0","ProtectedPassword:BLOB:0","FromAddress:TEXT:1","FromDisplayName:TEXT:1","CreatedAt:INTEGER:1","CreatedBy:TEXT:1","VerifiedAt:INTEGER:0","VerifiedBy:TEXT:0","State:TEXT:1","RowVersion:INTEGER:1"]),"（メール設定）改訂表の列と型（ProtectedPassword だけが BLOB）");
 Check(!(await Rows(db,"SELECT name FROM pragma_table_info('MailSettingsRevisions') UNION ALL SELECT name FROM pragma_table_info('MailSettingsState')")).Any(r=>(r[0].Contains("Password",StringComparison.OrdinalIgnoreCase)||r[0].Contains("Secret",StringComparison.OrdinalIgnoreCase)||r[0].Contains("Key",StringComparison.OrdinalIgnoreCase))&&r[0]!="ProtectedPassword"),"（メール設定）平文のパスワード・秘密・キーの列が無い");
 Check((await Rows(db,"SELECT name,type,\"notnull\" FROM pragma_table_info('MailSettingsState') ORDER BY cid")).Select(c=>c[0]+":"+c[1]+":"+c[2]).SequenceEqual(["Id:INTEGER:1","ActiveRevisionId:TEXT:0","PreviousRevisionId:TEXT:0","Epoch:INTEGER:1","ChangedAt:INTEGER:1","ChangedBy:TEXT:1"]),"（メール設定）状態表の列と型");
 // 合成の秘密値（実在しない）と、使い捨て鍵での保護済みペイロード。
 const string secret="synthetic-smtp-key-7f3a9c";
 var protector=new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider().CreateProtector("SEM.MailSettings.v1");
 var protectedBytes=protector.Protect(Encoding.UTF8.GetBytes(secret));
 string Hex(byte[] b)=>"X'"+Convert.ToHexString(b)+"'";
 string Rev(string id,string password="NULL",string username="NULL",string port="587",string security="0",string host="'smtp.example.invalid'",string from="'noreply@example.invalid'",string name="'合成サイト'",string state="'Draft'",string verifiedAt="NULL",string verifiedBy="NULL",string createdBy="'synthetic-user'",string rowVersion="1",string createdAt="1800000000")=>
  "INSERT INTO MailSettingsRevisions (Id,Host,Port,Security,Username,ProtectedPassword,FromAddress,FromDisplayName,CreatedAt,CreatedBy,VerifiedAt,VerifiedBy,State,RowVersion) VALUES ('"+id+"',"+host+","+port+","+security+","+username+","+password+","+from+","+name+","+createdAt+","+createdBy+","+verifiedAt+","+verifiedBy+","+state+","+rowVersion+")";
 string Id(char c)=>new string(c,8)+"-0000-4000-8000-"+new string(c,12);
 Check(await Rejects(db,Rev(Id('a'),"'"+secret+"'","'synthetic-user'")),"（メール設定）パスワードを文字列（TEXT）で置けない");
 Check(await Rejects(db,Rev(Id('a'),Hex(Encoding.UTF8.GetBytes(secret+"-padding-to-be-long-enough")),"'synthetic-user'")),"（メール設定）平文のバイト列（保護済みペイロードの先頭でない）を置けない");
 Check(await Rejects(db,Rev(Id('a'),"X'09F0C9F0'","'synthetic-user'")),"（メール設定）短すぎるバイト列を置けない");
 Check(await Rejects(db,Rev(Id('a'),Hex(protectedBytes),"NULL")),"（メール設定）ユーザー名なし・パスワードありを拒否");
 Check(await Rejects(db,Rev(Id('a'),"NULL","'synthetic-user'")),"（メール設定）ユーザー名あり・パスワードなしを拒否");
 Check(await Rejects(db,Rev(Id('a'),"NULL","''")),"（メール設定）空のユーザー名を拒否");
 foreach(var bad in new[]{"25","0","2526"})Check(await Rejects(db,Rev(Id('a'),port:bad)),"（メール設定）ポート"+bad+"を拒否");
 Check(await Rejects(db,Rev(Id('a'),security:"2"))&&await Rejects(db,Rev(Id('a'),security:"-1")),"（メール設定）接続方式 0／1 以外（平文など）を拒否");
 Check(await Rejects(db,Rev(Id('a'),host:"''"))&&await Rejects(db,Rev(Id('a'),host:"'"+new string('h',254)+"'")),"（メール設定）ホストの空・254字を拒否");
 Check(await Rejects(db,Rev(Id('a'),name:"''"))&&await Rejects(db,Rev(Id('a'),name:"'"+new string('名',65)+"'")),"（メール設定）差出人名の空・65字を拒否");
 Check(await Rejects(db,Rev(Id('a'),from:"'a@'"))&&await Rejects(db,Rev(Id('a'),from:"'"+new string('f',255)+"'")),"（メール設定）差出人アドレスの長さ外を拒否");
 Check(await Rejects(db,Rev("short")),"（メール設定）36字でないIdを拒否");
 Check(await Rejects(db,Rev(Id('a'),state:"'Active'")),"（メール設定）状態 Draft／Verified／Superseded 以外を拒否");
 Check(await Rejects(db,Rev(Id('a'),state:"'Verified'")),"（メール設定）検証日時なしの Verified を拒否");
 Check(await Rejects(db,Rev(Id('a'),verifiedAt:"1800000001",verifiedBy:"'synthetic-user'")),"（メール設定）検証日時ありの Draft を拒否");
 Check(await Rejects(db,Rev(Id('a'),state:"'Verified'",verifiedAt:"1800000001")),"（メール設定）検証者なしの検証日時を拒否");
 Check(await Rejects(db,Rev(Id('a'),state:"'Verified'",verifiedAt:"1799999999",verifiedBy:"'synthetic-user'")),"（メール設定）作成より前の検証日時を拒否");
 Check(await Rejects(db,Rev(Id('a'),rowVersion:"0"))&&await Rejects(db,Rev(Id('a'),createdAt:"-1")),"（メール設定）版0・作成日時の負数を拒否");
 Check(await Rejects(db,Rev(Id('a'),createdBy:"'no-such-user'"))&&await Rejects(db,Rev(Id('a'),state:"'Verified'",verifiedAt:"1800000001",verifiedBy:"'no-such-user'")),"（メール設定）存在しない利用者を拒否（FK）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM MailSettingsRevisions")==0,"（メール設定）拒否した行は残らない");
 await Execute(db,Rev(Id('a'),Hex(protectedBytes),"'synthetic-user'",port:"587",security:"0",state:"'Verified'",verifiedAt:"1800000001",verifiedBy:"'synthetic-user'"));
 await Execute(db,Rev(Id('b'),port:"465",security:"1"));
 await Execute(db,Rev(Id('c'),port:"2525",state:"'Superseded'",name:"'"+new string('名',64)+"'",host:"'"+new string('h',253)+"'"));
 Check(await Scalar(db,"SELECT COUNT(*) FROM MailSettingsRevisions")==3,"（メール設定）認証あり（保護済み）・認証なし・587／465／2525・境界長を許可");
 Check(await Rejects(db,Rev(Id('a'))),"（メール設定）改訂Idの重複を拒否（主キー）");
 const string st="INSERT INTO MailSettingsState (Id,ActiveRevisionId,PreviousRevisionId,Epoch,ChangedAt,ChangedBy) VALUES ";
 Check(await Rejects(db,st+"(2,'"+Id('a')+"',NULL,1,1800000002,'synthetic-user')"),"（メール設定）状態表は Id=1 だけ");
 Check(await Rejects(db,st+"(1,'"+Id('a')+"',NULL,0,1800000002,'synthetic-user')")&&await Rejects(db,st+"(1,'"+Id('a')+"',NULL,1,-1,'synthetic-user')"),"（メール設定）Epoch 0・変更日時の負数を拒否");
 Check(await Rejects(db,st+"(1,NULL,'"+Id('a')+"',1,1800000002,'synthetic-user')"),"（メール設定）有効なしの直前を拒否");
 Check(await Rejects(db,st+"(1,'"+Id('a')+"','"+Id('a')+"',1,1800000002,'synthetic-user')"),"（メール設定）有効と直前が同じ改訂を拒否");
 Check(await Rejects(db,st+"(1,'"+Id('d')+"',NULL,1,1800000002,'synthetic-user')")&&await Rejects(db,st+"(1,'"+Id('a')+"',NULL,1,1800000002,'no-such-user')"),"（メール設定）存在しない改訂・利用者を拒否（FK）");
 await Execute(db,st+"(1,'"+Id('a')+"','"+Id('b')+"',1,1800000002,'synthetic-user')");
 Check(await Rejects(db,st+"(1,'"+Id('a')+"',NULL,2,1800000003,'synthetic-user')"),"（メール設定）状態の行は1つだけ（主キー）");
 Check(await Rejects(db,"DELETE FROM MailSettingsRevisions WHERE Id='"+Id('a')+"'")&&await Rejects(db,"DELETE FROM MailSettingsRevisions WHERE Id='"+Id('b')+"'"),"（メール設定）有効・直前が指す改訂の削除はRestrict");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（メール設定）作成者・変更者の利用者の削除はRestrict");
 Check(await Rejects(db,"UPDATE MailSettingsRevisions SET ProtectedPassword='"+secret+"' WHERE Id='"+Id('a')+"'"),"（メール設定）更新でも平文のパスワードを置けない");
 await Execute(db,"DELETE FROM MailSettingsState");await Execute(db,"DELETE FROM MailSettingsRevisions");
 // 既存サービスと同じ使い方（EF経由）：保護済みのバイト列だけを保存し、同じ目的の保護器でだけ元に戻せる。
 var rev=new Sem.Web.Core.MailSettingsRevision{Host="smtp.example.invalid",Port=587,Security=0,Username="synthetic-user",ProtectedPassword=protector.Protect(Encoding.UTF8.GetBytes(secret)),FromAddress="noreply@example.invalid",FromDisplayName="合成サイト",CreatedAt=1800000010,CreatedBy="synthetic-user",RowVersion=1};
 db.MailSettingsRevisions.Add(rev);await db.SaveChangesAsync();
 db.MailSettingsStates.Add(new Sem.Web.Core.MailSettingsState{ActiveRevisionId=rev.Id,Epoch=1,ChangedAt=1800000011,ChangedBy="synthetic-user"});
 rev.State="Verified";rev.VerifiedAt=1800000011;rev.VerifiedBy="synthetic-user";rev.RowVersion=2;
 await db.SaveChangesAsync();db.ChangeTracker.Clear();
 var stored=await db.MailSettingsRevisions.AsNoTracking().SingleAsync();
 Check(stored.Id.Length==36&&stored.State=="Verified"&&await Scalar(db,"SELECT COUNT(*) FROM MailSettingsState WHERE Id=1 AND Epoch=1 AND ActiveRevisionId='"+rev.Id+"'")==1,"（メール設定）EF経由で改訂（Id はGUID）と状態を保存できる");
 Check(stored.ProtectedPassword is { } pw&&Encoding.UTF8.GetString(protector.Unprotect(pw))==secret,"（メール設定）同じ目的の保護器で元に戻せる");
 bool otherPurposeFails;try{new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider().CreateProtector("SEM.MailSettings.v1").Unprotect(stored.ProtectedPassword!);otherPurposeFails=false;}catch(System.Security.Cryptography.CryptographicException){otherPurposeFails=true;}
 Check(otherPurposeFails,"（メール設定）別の鍵では元に戻せない（DBの値だけでは復号できない）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM MailSettingsRevisions WHERE typeof(ProtectedPassword)='blob'")==1,"（メール設定）保存値はBLOB");
 // DB全体（全表・全列）と、DBファイル（ページ）のどこにも合成の秘密値が平文で出ない。
 var needle=Encoding.UTF8.GetBytes(secret);var needle16=Encoding.Unicode.GetBytes(secret);
 foreach(var t in (await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")).Select(r=>r[0])){
  using var c=db.Database.GetDbConnection().CreateCommand();c.CommandText="SELECT * FROM \""+t+"\"";using var reader=await c.ExecuteReaderAsync();
  while(await reader.ReadAsync())for(var i=0;i<reader.FieldCount;i++){if(reader.IsDBNull(i))continue;var v=reader.GetValue(i);var bytes=v is byte[] b?b:Encoding.UTF8.GetBytes(Convert.ToString(v,System.Globalization.CultureInfo.InvariantCulture)!);Check(bytes.AsSpan().IndexOf(needle)<0&&bytes.AsSpan().IndexOf(needle16)<0,"（メール設定）"+t+"の値に秘密の平文が無い");}
 }
 var dump=Path.Combine(Path.GetTempPath(),"sem-storage-mail-"+Guid.NewGuid().ToString("N")+".db");
 try{
  using(var file=new SqliteConnection("Data Source="+dump+";Pooling=False")){file.Open();((SqliteConnection)db.Database.GetDbConnection()).BackupDatabase(file);}
  var pages=await File.ReadAllBytesAsync(dump);
  Check(pages.Length>0&&pages.AsSpan().IndexOf(needle)<0&&pages.AsSpan().IndexOf(needle16)<0&&pages.AsSpan().IndexOf(Encoding.UTF8.GetBytes("smtp.example.invalid"))>=0,"（メール設定）DBファイルのバイト列に秘密の平文が無い（同じファイルにホスト名は在る＝検索は有効）");
 }finally{File.Delete(dump);}
 var fingerprint=await Fingerprint(db);await SqliteStorageInitializer.InitializeAsync(db);
 Check(await Fingerprint(db)==fingerprint,"（メール設定）更新後の再初期化で全schema・全行が不変");
});
// 日次ダイジェストの送信時刻（migration AddDailyDigestHour。T50）：直前migration（AddMailSettings）の隔離合成DBに既存の ServiceSettings 行がある状態で更新し、
// 既存行が既定の8時（JST）になること、列は INTEGER NOT NULL で CHECK（0〜23）が効くこと、他の表の行・外部キーが変わらないことを確認する。
await Run(async db=>{
 const string previous="20261209172009_AddMailSettings";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==49,"（日次ダイジェスト時刻）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"ServiceSettings",new(){["Id"]="1",["Name"]="'SEM'"});
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','ServiceSettings') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（日次ダイジェスト時刻）直前から最新へ更新");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ServiceSettings")==1&&await Scalar(db,"SELECT DailyDigestHourJst FROM ServiceSettings WHERE Id=1")==8,"（日次ダイジェスト時刻）既存の行は既定の8時になる");
 var col=(await Rows(db,"SELECT type,\"notnull\",dflt_value FROM pragma_table_info('ServiceSettings') WHERE name='DailyDigestHourJst'")).Single();
 Check(col[0]=="INTEGER"&&col[1]=="1"&&col[2]=="8","（日次ダイジェスト時刻）列は INTEGER NOT NULL 既定8");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（日次ダイジェスト時刻）ServiceSettings 以外の全表の行が一致");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)&&!IsNotifFk(r)&&!IsLastLoginFk(r)&&!IsMailDeliveryFk(r)&&!IsRollbackFk(r)&&!IsRollbackMailFk(r)))==fkBefore,"（日次ダイジェスト時刻）FKが一致（以後の通知設定表を除く）");
 Check(await Rejects(db,"UPDATE ServiceSettings SET DailyDigestHourJst=24")&&await Rejects(db,"UPDATE ServiceSettings SET DailyDigestHourJst=-1"),"（日次ダイジェスト時刻）範囲外（24・-1）を拒否");
 await Execute(db,"UPDATE ServiceSettings SET DailyDigestHourJst=0");await Execute(db,"UPDATE ServiceSettings SET DailyDigestHourJst=23");
 Check(await Scalar(db,"SELECT DailyDigestHourJst FROM ServiceSettings WHERE Id=1")==23,"（日次ダイジェスト時刻）0と23は受け付ける");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（日次ダイジェスト時刻）外部キー違反なし・整合性検査OK");
});
// 通知の既定とイベントごとの設定（migration AddNotificationSettings。T64-1）：直前migration（AddDailyDigestHour）の隔離合成DBを更新し、
// 表 UserEventNotificationDefaults・EventNotificationSettings とその索引の追加以外が変わらないこと、各CHECK・PK・FK（Restrict）、既存DBへ行を作らないことを確認する。
await Run(async db=>{
 const string previous="20261216044350_AddDailyDigestHour";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==50,"（通知設定）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（通知設定）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!MailTemplateKeys.Contains(k)&&!ManualMailKeys.Contains(k)&&!LastLoginKeys.Contains(k)&&!MailDeliveryKeys.Contains(k)&&!RollbackKeys.Contains(k)&&!RollbackMailKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(NotifKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（通知設定）増えたのは2表と外部キー列の索引1件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（通知設定）既存のschema（表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["SessionEvents"].Length>0,"（通知設定）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserEventNotificationDefaults")==0&&await Scalar(db,"SELECT COUNT(*) FROM EventNotificationSettings")==0,"（通知設定）新しい表は空（行なし＝既定値／設定なし。既存DBへ行を作らない）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)&&!IsNotifFk(r)&&!IsLastLoginFk(r)&&!IsMailDeliveryFk(r)&&!IsRollbackFk(r)&&!IsRollbackMailFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsNotifFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "EventNotificationSettings,AspNetUsers,UserId,Id,RESTRICT","EventNotificationSettings,SessionEvents,EventId,Id,RESTRICT","UserEventNotificationDefaults,AspNetUsers,UserId,Id,RESTRICT"]),"（通知設定）既存のFKが一致し、新しいFKは利用者・イベントへRestrictだけ");
 Check((await Rows(db,"SELECT name,type,\"notnull\",dflt_value FROM pragma_table_info('UserEventNotificationDefaults') WHERE name LIKE 'Push%' OR name LIKE 'Mail%'")).All(r=>r[1]=="INTEGER"&&r[2]=="1"&&r[3]=="<null>")&&
  (await Rows(db,"SELECT name,type,\"notnull\" FROM pragma_table_info('EventNotificationSettings') WHERE name='CopiedFromDefaultAt'")).Single().SequenceEqual(["CopiedFromDefaultAt","INTEGER","0"]),"（通知設定）6つのフラグは INTEGER NOT NULL（既定値は表に持たずコードの1か所）・CopiedFromDefaultAt はNULL可");
 async Task<bool> D(string set)=>await Rejects(db,"INSERT INTO UserEventNotificationDefaults (UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt) VALUES ('synthetic-user',"+set+")");
 async Task<bool> S(string set,string copied="NULL")=>await Rejects(db,"INSERT INTO EventNotificationSettings (EventId,UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt,CopiedFromDefaultAt) VALUES ('synthetic-event','synthetic-user',"+set+","+copied+")");
 Check(await D("2,1,0,0,0,0,1,1")&&await D("1,1,0,0,0,-1,1,1")&&await D("1,1,0,0,0,0,0,1")&&await D("1,1,0,0,0,0,-1,1")&&await S("1,1,0,0,0,2,1,1")&&await S("1,1,0,0,0,0,0,1")&&await S("1,1,0,0,0,0,1,1","0")&&await S("1,1,0,0,0,0,1,1","-5"),"（通知設定）フラグが0／1以外・版が0以下・コピー時刻が0以下を拒否");
 Check(!await D("1,1,0,0,0,0,1,1700000000")&&await D("1,1,0,0,0,0,1,1")&&!await S("1,1,0,0,0,0,1,1700000000","1700000000")&&await S("1,1,0,0,0,0,1,1"),"（通知設定）正しい行は入り、同じ主キーの重複は拒否（既定は利用者ごと・設定はイベント×利用者ごとに1行）");
 Check(await Rejects(db,"INSERT INTO UserEventNotificationDefaults (UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt) VALUES ('missing-user',1,1,0,0,0,0,1,1)")&&await Rejects(db,"INSERT INTO EventNotificationSettings (EventId,UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt) VALUES ('missing-event','synthetic-user',1,1,0,0,0,0,1,1)")&&await Rejects(db,"INSERT INTO EventNotificationSettings (EventId,UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt) VALUES ('synthetic-event','missing-user',1,1,0,0,0,0,1,1)"),"（通知設定）存在しない利用者・イベントへの行はFKで拒否");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'")&&await Rejects(db,"DELETE FROM SessionEvents WHERE Id='synthetic-event'"),"（通知設定）設定の行がある利用者・イベントの削除はRestrict");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（通知設定）外部キー違反なし・整合性検査OK");
});
// 開催・準備・開始のメール配信（migration AddNotificationMailDelivery。T64-2）：直前migration（AddNotificationSettings）の隔離合成DBを更新し、
// 表 EventMailDeliveries とその索引の追加以外が変わらないこと、各CHECK・PK・一意索引・FK（Restrict）、既存DBへ行を作らないことを確認する。
await Run(async db=>{
 const string previous="20261216153905_AddNotificationSettings";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==51,"（メール配信）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（メール配信）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(NotRollback).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(MailDeliveryKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（メール配信）増えたのは表 EventMailDeliveries と索引3件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（メール配信）既存のschema（表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["SessionEvents"].Length>0,"（メール配信）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventMailDeliveries")==0,"（メール配信）新しい表は空（既存DBへ行を作らない＝既存イベント・既存利用者へは送らない）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)&&!IsMailDeliveryFk(r)&&!IsRollbackFk(r)&&!IsRollbackMailFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsMailDeliveryFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "EventMailDeliveries,AspNetUsers,UserId,Id,RESTRICT","EventMailDeliveries,SessionEvents,EventId,Id,RESTRICT"]),"（メール配信）既存のFKが一致し、新しいFKは利用者・イベントへRestrictだけ");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('EventMailDeliveries') ORDER BY name")).Select(r=>r[0]).SequenceEqual(["Attempts","Claim","Due","EntryId","Error","EventId","Expires","Id","Kind","LeaseUntil","RuleVersion","SentAt","SourceFingerprint","Status","UserId"]),"（メール配信）列は配信の状態だけ（宛先メール・本文・件名を持たない）");
 async Task<bool> R(string id,string status="'Pending'",string kind="'OpeningReminder'",string version="1",string attempts="0",string claim="NULL",string lease="NULL",string sentAt="NULL",string entry="'opening'",string user="'synthetic-user'")=>await Rejects(db,"INSERT INTO EventMailDeliveries (Id,EventId,EntryId,Kind,UserId,SourceFingerprint,RuleVersion,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('"+id+"','synthetic-event',"+entry+","+kind+","+user+",'f',"+version+",1,2,"+status+","+attempts+","+claim+","+lease+","+sentAt+",NULL)");
 Check(await R("x1","'Done'")&&await R("x2",kind:"'Other'")&&await R("x3",version:"0")&&await R("x4",attempts:"6")&&await R("x5",attempts:"-1")&&await R("x6","'Sending'")&&await R("x7",claim:"'c'",lease:"9")&&await R("x8","'Sent'")&&await R("x9",sentAt:"1")&&await R("xa","'Sent'",sentAt:"1",claim:"'c'",lease:"9"),"（メール配信）状態・種別・版・試行・claim・送信時刻のCHECKが不正な組を拒否");
 Check(!await R("ok-pending")&&!await R("ok-sending","'Sending'",entry:"'prep:p'",claim:"'c'",lease:"9",attempts:"1",kind:"'SongPreparation'")&&!await R("ok-sent","'Sent'",entry:"'start:p'",sentAt:"1",attempts:"1",kind:"'PartStart'")&&!await R("ok-cancelled","'Cancelled'",entry:"'prep:q'")&&!await R("ok-failed","'Failed'",entry:"'prep:r'"),"（メール配信）正しい行は入る（Pending・Sending・Sent・Cancelled・Failed）");
 Check(await R("ok-pending")&&await R("dup-key",entry:"'opening'"),"（メール配信）同じ主キー・同じ (EventId,EntryId,UserId) の重複は拒否（同じ人・同じ通知は一度だけ）");
 Check(await R("m1",user:"'missing-user'")&&await Rejects(db,"INSERT INTO EventMailDeliveries (Id,EventId,EntryId,Kind,UserId,SourceFingerprint,RuleVersion,Due,Expires,Status,Attempts) VALUES ('m2','missing-event','opening','OpeningReminder','synthetic-user','f',1,1,2,'Pending',0)"),"（メール配信）存在しない利用者・イベントは拒否");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'")&&await Rejects(db,"DELETE FROM SessionEvents WHERE Id='synthetic-event'"),"（メール配信）配信の行がある利用者・イベントの削除はRestrict");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（メール配信）外部キー違反なし・整合性検査OK");
});
// イベント単位ロールバックの実行記録（migration AddEventRollbackOperations。T57 PR③b）：直前migration（AddNotificationMailDelivery）の隔離合成DBを更新し、
// 2表と索引3件の追加以外が変わらないこと、各CHECK・PK・FK（Restrict）・既定値、既存DBへ行を作らないことを確認する。これらの表を読み書きするコードはまだ無い（実行は③c）。
await Run(async db=>{
 const string previous="20261216170927_AddNotificationMailDelivery";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==52,"（ロールバック記録）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（ロールバック記録）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!MailTemplateKeys.Contains(k)&&!ManualMailKeys.Contains(k)&&!LastLoginKeys.Contains(k)&&!RollbackMailKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(RollbackKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（ロールバック記録）増えたのは2表と索引3件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（ロールバック記録）既存のschema（表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["SessionEvents"].Length>0,"（ロールバック記録）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventRollbackOperations")==0&&await Scalar(db,"SELECT COUNT(*) FROM EventRollbackAffectedUsers")==0,"（ロールバック記録）新しい表は空（既存DBへ行を作らない）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)&&!IsRollbackFk(r)&&!IsRollbackMailFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsRollbackFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "EventRollbackAffectedUsers,AspNetUsers,UserId,Id,RESTRICT","EventRollbackAffectedUsers,EventRollbackOperations,OperationId,Id,RESTRICT","EventRollbackOperations,AspNetUsers,ActorId,Id,RESTRICT","EventRollbackOperations,SessionEvents,EventId,Id,RESTRICT"]),"（ロールバック記録）既存のFKが一致し、新しいFKは利用者・イベント・実行記録へRestrictだけ");
 Check((await Rows(db,"SELECT name,\"notnull\",dflt_value FROM pragma_table_info('EventRollbackOperations') WHERE name='NotificationState'")).Single().SequenceEqual(["NotificationState","1","'Unconnected'"])&&(await Rows(db,"SELECT name,\"notnull\",dflt_value FROM pragma_table_info('EventRollbackAffectedUsers') WHERE name='NoticeState'")).Single().SequenceEqual(["NoticeState","1","'Pending'"]),"（ロールバック記録）NotificationState の既定は Unconnected、NoticeState の既定は Pending（どちらもNOT NULL）");
 string H(char c)=>new string(c,64);string S(char c)=>new string(c,32);
 string Id(char c)=>"erb:"+H(c);
 async Task<bool> O(string id,string? hash=null,string? snapId=null,string kind="auto",string? pre=null,string? fp=null,string reason="合成理由",string aff="0",string state="Unconnected",string res="{}",string snapAt="0",string accepted="0",string actor="synthetic-user",string ev="synthetic-event")=>await Rejects(db,"INSERT INTO EventRollbackOperations (Id,EventId,ActorId,RequestHash,SnapshotId,SnapshotKind,SnapshotAt,PreRollbackSnapshotId,PreRollbackAt,PreviewFingerprint,Reason,AffectedUsers,NotificationState,AcceptedAt,ResultJson) VALUES ('"+id+"','"+ev+"','"+actor+"','"+(hash??H('a'))+"','"+(snapId??S('b'))+"','"+kind+"',"+snapAt+",'"+(pre??S('c'))+"',0,'"+(fp??H('d'))+"','"+reason+"',"+aff+",'"+state+"',"+accepted+",'"+res+"')");
 Check(await O(Id('1')[..67])&&await O("xxx:"+H('1'))&&await O(Id('2'),hash:H('a')[..63])&&await O(Id('3'),fp:H('d')+"0")&&await O(Id('4'),snapId:S('b')[..31])&&await O(Id('5'),pre:S('c')+"0")&&await O(Id('6'),kind:"other")&&await O(Id('7'),snapAt:"-1")&&await O(Id('8'),accepted:"-1")&&await O(Id('9'),reason:"")&&await O(Id('a'),reason:new string('あ',201))&&await O(Id('b'),aff:"-1")&&await O(Id('c'),state:"Done")&&await O(Id('d'),res:"{bad")&&await O(Id('e'),res:"\""+new string('x',16384)+"\""),"（ロールバック記録）Id形式・各長さ・種別・時刻・理由・件数・通知状態・JSONのCHECKが不正な値を拒否");
 Check(!await O(Id('f'))&&!await O(Id('g'),kind:"manual",state:"Queued",reason:new string('あ',200))&&!await O(Id('h'),kind:"prerb",state:"NotRequired",aff:"3",res:"{\"a\":1}"),"（ロールバック記録）正しい行は入る（種別3つ・通知状態・理由200字）");
 Check(await O(Id('f'))&&await O(Id('i'),actor:"missing-user")&&await O(Id('j'),ev:"missing-event"),"（ロールバック記録）同じ主キー・存在しない利用者・存在しないイベントは拒否");
 async Task<bool> A(string op,string user="synthetic-user",string change="added",string status="active",string? hash=null,string notice="Pending")=>await Rejects(db,"INSERT INTO EventRollbackAffectedUsers (OperationId,UserId,Change,UserStatus,ChangeHash,NoticeState) VALUES ('"+op+"','"+user+"','"+change+"','"+status+"','"+(hash??H('e'))+"','"+notice+"')");
 Check(await A(Id('f'),change:"moved")&&await A(Id('f'),status:"missing")&&await A(Id('f'),hash:H('e')[..63])&&await A(Id('f'),notice:"Sent")&&await A(Id('z'))&&await A(Id('f'),user:"missing-user"),"（ロールバック記録）影響一覧の変更種別・利用者状態・ハッシュ長・通知状態のCHECKと、存在しない実行記録・利用者のFKが不正な値を拒否");
 Check(!await A(Id('f'))&&await A(Id('f'))&&!await A(Id('g'),change:"removed",status:"disabled",notice:"Skipped")&&!await A(Id('h'),change:"changed",notice:"Queued"),"（ロールバック記録）正しい行は入り、同じ (OperationId,UserId) の重複は拒否");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'")&&await Rejects(db,"DELETE FROM SessionEvents WHERE Id='synthetic-event'")&&await Rejects(db,"DELETE FROM EventRollbackOperations WHERE Id='"+Id('f')+"'"),"（ロールバック記録）記録のある利用者・イベント・実行記録の削除はRestrict");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（ロールバック記録）外部キー違反なし・整合性検査OK");
});
// ロールバック後の知らせのメール配信（migration AddEventRollbackMails。T57 PR⑤）：直前migration（AddEventRollbackOperations）の隔離合成DBを更新し、
// 表1つと索引4件の追加以外が変わらないこと、各CHECK・一意索引・FK（Restrict）、宛先メール・本文を列に持たないこと、既存DBへ行を作らないことを確認する。
await Run(async db=>{
 const string previous="20261216183809_AddEventRollbackOperations";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==53,"（ロールバック通知メール）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 string H(char c)=>new string(c,64);string S(char c)=>new string(c,32);
 string Op(char c)=>"erb:"+H(c);
 foreach(var c in "1234")await Execute(db,"INSERT INTO EventRollbackOperations (Id,EventId,ActorId,RequestHash,SnapshotId,SnapshotKind,SnapshotAt,PreRollbackSnapshotId,PreRollbackAt,PreviewFingerprint,Reason,AffectedUsers,NotificationState,AcceptedAt,ResultJson) VALUES ('"+Op(c)+"','synthetic-event','synthetic-user','"+H('a')+"','"+S('b')+"','auto',0,'"+S('c')+"',0,'"+H('d')+"','合成理由',1,'Unconnected',0,'{}')");
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（ロールバック通知メール）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!MailTemplateKeys.Contains(k)&&!ManualMailKeys.Contains(k)&&!LastLoginKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(RollbackMailKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（ロールバック通知メール）増えたのは表 EventRollbackMails と索引4件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（ロールバック通知メール）既存のschema（表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["EventRollbackOperations"].Length>0,"（ロールバック通知メール）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventRollbackMails")==0,"（ロールバック通知メール）新しい表は空（既存DBへ行を作らない）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)&&!IsRollbackMailFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsRollbackMailFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "EventRollbackMails,AspNetUsers,UserId,Id,RESTRICT","EventRollbackMails,EventRollbackOperations,OperationId,Id,RESTRICT","EventRollbackMails,SessionEvents,EventId,Id,RESTRICT"]),"（ロールバック通知メール）既存のFKが一致し、新しいFKは利用者・イベント・実行記録へRestrictだけ");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('EventRollbackMails') ORDER BY name")).Select(r=>r[0]).SequenceEqual(["Attempts","ChangedAt","Claim","Due","Error","EventId","Expires","Id","LeaseUntil","OperationId","SentAt","Status","UserId"]),"（ロールバック通知メール）列は配信の状態だけ（宛先メール・本文・件名・理由・操作者を持たない）");
 async Task<bool> R(string id,string op,string status="'Pending'",string attempts="0",string claim="NULL",string lease="NULL",string sentAt="NULL",string user="'synthetic-user'",string ev="'synthetic-event'",string due="1")=>await Rejects(db,"INSERT INTO EventRollbackMails (Id,OperationId,EventId,UserId,ChangedAt,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('"+id+"','"+op+"',"+ev+","+user+",0,"+due+",2,"+status+","+attempts+","+claim+","+lease+","+sentAt+",NULL)");
 Check(await R(H('1')[..63],Op('1'))&&await R(H('2')+"0",Op('1'))&&await R(H('2'),Op('1'),status:"'Done'")&&await R(H('3'),Op('1'),attempts:"6")&&await R(H('4'),Op('1'),attempts:"-1")&&await R(H('5'),Op('1'),status:"'Sending'")&&await R(H('6'),Op('1'),claim:"'c'",lease:"1")&&await R(H('7'),Op('1'),status:"'Sent'")&&await R(H('8'),Op('1'),sentAt:"1")&&await R(H('9'),Op('1'),due:"-1"),"（ロールバック通知メール）Id長・状態・試行回数・claimとleaseの整合・SentとSentAtの整合・時刻のCHECKが不正な値を拒否");
 Check(!await R(H('a'),Op('1'))&&!await R(H('b'),Op('2'),status:"'Sending'",attempts:"1",claim:"'c'",lease:"3")&&!await R(H('c'),Op('3'),status:"'Sent'",attempts:"1",sentAt:"5")&&!await R(H('d'),Op('4'),status:"'Cancelled'"),"（ロールバック通知メール）正しい行は入る（Pending・Sending・Sent・Cancelled）");
 Check(await R(H('a'),Op('2'))&&await R(H('e'),Op('1'))&&await R(H('f'),Op('2'),user:"'missing-user'")&&await R(H('f'),Op('2'),ev:"'missing-event'")&&await R(H('f'),"erb:"+H('9')),"（ロールバック通知メール）同じ主キー・同じ (OperationId,UserId) の重複・存在しない利用者・イベント・実行記録は拒否（同じ実行・同じ人へは一度だけ）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'")&&await Rejects(db,"DELETE FROM SessionEvents WHERE Id='synthetic-event'")&&await Rejects(db,"DELETE FROM EventRollbackOperations WHERE Id='"+Op('1')+"'"),"（ロールバック通知メール）配信の行がある利用者・イベント・実行記録の削除はRestrict");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（ロールバック通知メール）外部キー違反なし・整合性検査OK");
});
// メール文面テンプレートの保存表（migration AddMailTemplates。T30 第3段 ③-1）：直前migration（AddEventRollbackMails）の隔離合成DBを更新し、
// 表2つと索引2件の追加以外が変わらないこと、各CHECK・既定値・FK（Restrict）、既存DBへ行を作らないこと、「既定に戻す」＝件名・本文NULL＋版+1の表現を確認する。
await Run(async db=>{
 const string previous="20261216214051_AddEventRollbackMails";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==54,"（メール文面）更新前は直前migrationまで");
 await SeedIdentity(db);
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（メール文面）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!ManualMailKeys.Contains(k)&&!LastLoginKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(MailTemplateKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（メール文面）増えたのは表 MailTemplates・MailTemplateSettings と索引2件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（メール文面）既存のschema（表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["AspNetUsers"].Length>0,"（メール文面）既存の全表の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM MailTemplates")==0&&await Scalar(db,"SELECT COUNT(*) FROM MailTemplateSettings")==0,"（メール文面）新しい表は空（既存DBへ行を作らない。行なし＝既定文面・SEM・署名なし）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsMailTemplateFk(r)&&!IsManualMailFk(r)&&!IsLastLoginFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsMailTemplateFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "MailTemplateSettings,AspNetUsers,UpdatedBy,Id,RESTRICT","MailTemplates,AspNetUsers,UpdatedBy,Id,RESTRICT"]),"（メール文面）既存のFKが一致し、新しいFKは利用者へのRestrictだけ");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('MailTemplates') WHERE pk>0")).Select(r=>r[0]).SequenceEqual(["KindId"])&&(await Rows(db,"SELECT name FROM pragma_table_info('MailTemplateSettings') WHERE pk>0")).Select(r=>r[0]).SequenceEqual(["Id"]),"（メール文面）主キーは MailTemplates.KindId と MailTemplateSettings.Id（種類IDごとに1行・唯一の行）");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('MailTemplates') ORDER BY name")).Select(r=>r[0]).SequenceEqual(["BodyTemplate","KindId","SubjectTemplate","UpdatedAt","UpdatedBy","Version"]),"（メール文面）列は文面・版・更新だけ（履歴・宛先・展開結果の列を持たない）");
 string T(string kind,string subject="'件名'",string body="'本文'",string version="1",string at="0",string user="'synthetic-user'")=>"INSERT INTO MailTemplates (KindId,SubjectTemplate,BodyTemplate,Version,UpdatedAt,UpdatedBy) VALUES ('"+kind+"',"+subject+","+body+","+version+","+at+","+user+")";
 Check(await Rejects(db,T(""))&&await Rejects(db,T(new string('a',65)))&&await Rejects(db,T("Registration.accepted"))&&await Rejects(db,T("1abc"))&&await Rejects(db,T("a-b"))&&await Rejects(db,T("a b"))&&await Rejects(db,T("a/b"))&&await Rejects(db,T("あいう")),"（メール文面）KindIdの形式（先頭a-z・a-z0-9._のみ・1〜64字）に外れる値を拒否");
 Check(await Rejects(db,T("k.a",subject:"NULL"))&&await Rejects(db,T("k.a",body:"NULL"))&&await Rejects(db,T("k.a",subject:"''"))&&await Rejects(db,T("k.a",body:"''"))&&await Rejects(db,T("k.a",subject:"'"+new string('s',121)+"'"))&&await Rejects(db,T("k.a",body:"'"+new string('b',4001)+"'")),"（メール文面）件名と本文はNULLの対・件名1〜120字・本文1〜4000字");
 Check(await Rejects(db,T("k.a",version:"0"))&&await Rejects(db,T("k.a",version:"-1"))&&await Rejects(db,T("k.a",at:"-1"))&&await Rejects(db,T("k.a",user:"'missing-user'"))&&await Rejects(db,T("k.a",user:"NULL")),"（メール文面）Version1以上・UpdatedAt0以上・存在しない利用者を拒否");
 Check(!await Rejects(db,T("registration.accepted"))&&!await Rejects(db,T("k.a_1",subject:"'"+new string('s',120)+"'",body:"'"+new string('b',4000)+"'"))&&!await Rejects(db,T(new string('a',64),at:"1781000000")),"（メール文面）正しい行（上限ちょうどを含む）は入る");
 Check(await Rejects(db,T("registration.accepted")),"（メール文面）同じ KindId の重複は拒否（種類IDごとに1行）");
 // 既定に戻す＝行を消さず、件名・本文を NULL にして版を +1（ABA対策）。
 await Execute(db,"UPDATE MailTemplates SET SubjectTemplate=NULL,BodyTemplate=NULL,Version=Version+1,UpdatedAt=2 WHERE KindId='registration.accepted'");
 Check((await Rows(db,"SELECT SubjectTemplate IS NULL,BodyTemplate IS NULL,Version FROM MailTemplates WHERE KindId='registration.accepted'")).Select(r=>string.Join(",",r)).SequenceEqual(["1,1,2"]),"（メール文面）既定に戻す＝行を残し件名・本文をNULLにして版を+1できる");
 Check(await Rejects(db,"UPDATE MailTemplates SET SubjectTemplate='x' WHERE KindId='registration.accepted'"),"（メール文面）既定に戻した行へ件名だけを入れることは拒否");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（メール文面）文面の更新者である利用者の削除はRestrictで拒否");
 // 共通項目：既定は SEM・署名なし（行を足すとき省略した列の既定値）。
 await Execute(db,"INSERT INTO MailTemplateSettings (Id,Version,UpdatedAt,UpdatedBy) VALUES (1,1,0,'synthetic-user')");
 Check((await Rows(db,"SELECT ServiceName,Signature,Version FROM MailTemplateSettings")).Select(r=>string.Join("|",r)).SequenceEqual(["SEM||1"]),"（メール文面）共通項目の既定は サービス名 SEM・署名なし");
 string C(string id="1",string name="'SEM'",string sig="''",string version="1",string user="'synthetic-user'")=>"INSERT INTO MailTemplateSettings (Id,ServiceName,Signature,Version,UpdatedAt,UpdatedBy) VALUES ("+id+","+name+","+sig+","+version+",0,"+user+")";
 Check(await Rejects(db,C())&&await Rejects(db,C(id:"2"))&&await Rejects(db,C(id:"0"))&&await Rejects(db,"UPDATE MailTemplateSettings SET ServiceName=''")&&await Rejects(db,"UPDATE MailTemplateSettings SET ServiceName='"+new string('n',31)+"'")&&await Rejects(db,"UPDATE MailTemplateSettings SET Signature='"+new string('s',201)+"'")&&await Rejects(db,"UPDATE MailTemplateSettings SET Version=0")&&await Rejects(db,"UPDATE MailTemplateSettings SET UpdatedBy='missing-user'")&&await Rejects(db,"UPDATE MailTemplateSettings SET ServiceName=NULL")&&await Rejects(db,"UPDATE MailTemplateSettings SET Signature=NULL"),"（メール文面）共通項目は Id=1 の唯一の行・サービス名1〜30字・署名200字以内・版1以上・存在しない更新者を拒否");
 await Execute(db,"UPDATE MailTemplateSettings SET ServiceName='"+new string('n',30)+"',Signature='"+new string('s',200)+"',Version=2");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（メール文面）共通項目の更新者である利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（メール文面）外部キー違反なし・整合性検査OK");
});
// 任意通知のメール送付の保存モデル（migration AddManualNotificationMail。T58 PR-1）：直前migration（AddMailTemplates）の隔離合成DBを更新し、
// 新表2つと索引1件の追加、UserNotificationPreferences の作り直し（既存の行・値が保たれ、ManualMailOptedIn は0）、各CHECK・FK（Restrict）、既存DBへ行を作らないことを確認する。
await Run(async db=>{
 const string previous="20261217101735_AddMailTemplates";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==55,"（任意通知メール）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 string Op(string id)=>"mno:"+id;
 async Task Operation(string id)=>await Insert(db,"ManualNotificationOperations",new(){["Id"]="'"+id+"'",["EventId"]="'synthetic-event'",["ActorId"]="'synthetic-user'",["RequestHash"]="'"+new string('a',64)+"'",["PreviewFingerprint"]="'"+new string('b',64)+"'",["Subject"]="'件名'",["Body"]="'本文'",["RecipientCount"]="1",["AcceptedAt"]="1800000000"});
 string Rid(char c)=>new string(c,64);
 async Task Recipient(char c,string op){
  await Insert(db,"Messages",new(){["Id"]="'"+Rid(c)+"'",["UserId"]="'synthetic-user'",["Title"]="'件名'",["Body"]="'本文'"});
  await Insert(db,"ManualNotificationRecipients",new(){["Id"]="'"+Rid(c)+"'",["PushState"]="'Pending'",["OperationId"]="'"+op+"'",["EventId"]="'synthetic-event'",["UserId"]="'synthetic-user'"});
 }
 await Operation(Op("old"));
 await Recipient('a',Op("old"));
 await Execute(db,"INSERT INTO UserNotificationPreferences (UserId,ManualPushOptedOut,DailyDigestOptedOut,Version,ChangedAt) VALUES ('synthetic-user',1,0,3,1800000002)");
 var schemaBefore=await SchemaMap(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','UserNotificationPreferences') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 const string fkSql="SELECT m.name,f.\"table\",f.\"from\",f.\"to\",f.on_delete FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type='table' ORDER BY 1,2,3,4,5";
 var fkBefore=FkList(await Rows(db,fkSql));
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（任意通知メール）直前から最新へ更新");
 var schemaAfter=await SchemaMap(db);
 Check(schemaAfter.Keys.Except(schemaBefore.Keys).Where(k=>!LastLoginKeys.Contains(k)).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(ManualMailKeys)&&!schemaBefore.Keys.Except(schemaAfter.Keys).Any(),"（任意通知メール）増えたのは表 ManualNotificationMailAdmissions・ManualNotificationMailDeliveries と索引1件だけ");
 Check(schemaBefore.Keys.Where(k=>k!="table:EventQuestions"&&k!="table:Audits").All(k=>schemaBefore[k]==schemaAfter[k]),"（任意通知メール）既存のschema（作り直す UserNotificationPreferences を除く表・索引・CHECK・FK）が一致");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t])&&dataBefore["ManualNotificationRecipients"].Length>0,"（任意通知メール）既存の全表の行が一致（UserNotificationPreferences を除く）");
 Check((await Rows(db,"SELECT UserId,ManualPushOptedOut,DailyDigestOptedOut,Version,ChangedAt,ManualMailOptedIn FROM UserNotificationPreferences")).Select(r=>string.Join(",",r)).SequenceEqual(["synthetic-user,1,0,3,1800000002,0"]),"（任意通知メール）作り直した UserNotificationPreferences の既存の行・値が保たれ、ManualMailOptedIn は0（受け取らない）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationMailAdmissions")==0&&await Scalar(db,"SELECT COUNT(*) FROM ManualNotificationMailDeliveries")==0,"（任意通知メール）新しい表は空（既存DBへ行を作らない）");
 Check(FkList((await Rows(db,fkSql)).Where(r=>!IsManualMailFk(r)&&!IsLastLoginFk(r)))==fkBefore&&(await Rows(db,fkSql)).Where(IsManualMailFk).Select(r=>string.Join(",",r)).SequenceEqual([
  "ManualNotificationMailAdmissions,ManualNotificationOperations,OperationId,Id,RESTRICT","ManualNotificationMailDeliveries,ManualNotificationRecipients,RecipientId,Id,RESTRICT"]),"（任意通知メール）既存のFKが一致し、新しいFKは操作行・宛先行へのRestrictだけ");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('ManualNotificationMailAdmissions') ORDER BY name")).Select(r=>r[0]).SequenceEqual(["AcceptedAt","ExpiresAt","Mode","OperationId"])&&(await Rows(db,"SELECT name FROM pragma_table_info('ManualNotificationMailDeliveries') ORDER BY name")).Select(r=>r[0]).SequenceEqual(["Attempts","Claim","Due","Error","Expires","LeaseUntil","RecipientId","SentAt","Status"]),"（任意通知メール）列は受付・状態・試行だけ（宛先メール・件名・本文・理由・操作者・ペイロードの列を持たない）");
 Check((await Rows(db,"SELECT name FROM pragma_table_info('ManualNotificationMailAdmissions') WHERE pk>0")).Select(r=>r[0]).SequenceEqual(["OperationId"])&&(await Rows(db,"SELECT name FROM pragma_table_info('ManualNotificationMailDeliveries') WHERE pk>0")).Select(r=>r[0]).SequenceEqual(["RecipientId"]),"（任意通知メール）主キーは OperationId・RecipientId（操作ごと・宛先ごとに1行）");
 // 受付記録。
 await Operation(Op("n1"));await Operation(Op("n2"));await Operation("o-not-mno");
 string A(string op,string mode="'On'",string at="100",string exp="86500")=>"INSERT INTO ManualNotificationMailAdmissions (OperationId,Mode,AcceptedAt,ExpiresAt) VALUES ('"+op+"',"+mode+","+at+","+exp+")";
 Check(await Rejects(db,A("o-not-mno"))&&await Rejects(db,A(Op("n1"),mode:"'Off'"))&&await Rejects(db,A(Op("n1"),mode:"''"))&&await Rejects(db,A(Op("n1"),at:"-1"))&&await Rejects(db,A(Op("n1"),at:"100",exp:"100"))&&await Rejects(db,A(Op("n1"),at:"100",exp:"99"))&&await Rejects(db,A("mno:missing")),"（任意通知メール）受付記録：mno:以外・On／Forced以外・時刻の矛盾・存在しない操作を拒否");
 Check(!await Rejects(db,A(Op("n1")))&&!await Rejects(db,A(Op("n2"),mode:"'Forced'")),"（任意通知メール）受付記録：On・Forced（T59のために先に許可）は入る");
 Check(await Rejects(db,A(Op("n1"))),"（任意通知メール）同じ操作の受付記録の重複は拒否（操作ごとに1行）");
 Check((await Rows(db,"SELECT Mode FROM ManualNotificationMailAdmissions ORDER BY OperationId")).Select(r=>r[0]).SequenceEqual(["On","Forced"]),"（任意通知メール）受付記録のModeを保存");
 // 配信行。
 foreach(var c in "bcdefg"){await Operation(Op("r"+c));await Recipient(c,Op("r"+c));} // 宛先行は (操作, 利用者) で一意のため、宛先ごとに別の操作を使う
 string D(char c,string status="'Pending'",string attempts="0",string claim="NULL",string lease="NULL",string sent="NULL",string due="100",string exp="86500",string err="NULL",string? rid=null)=>"INSERT INTO ManualNotificationMailDeliveries (RecipientId,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('"+(rid??Rid(c))+"',"+due+","+exp+","+status+","+attempts+","+claim+","+lease+","+sent+","+err+")";
 Check(await Rejects(db,D('b',status:"'Done'"))&&await Rejects(db,D('b',status:"''"))&&await Rejects(db,D('b',attempts:"6"))&&await Rejects(db,D('b',attempts:"-1"))&&await Rejects(db,D('b',due:"-1"))&&await Rejects(db,D('b',exp:"-1")),"（任意通知メール）配信行：状態の外・試行0〜5の外・負の時刻を拒否");
 Check(await Rejects(db,D('b',status:"'Sending'"))&&await Rejects(db,D('b',status:"'Sending'",claim:"'c'"))&&await Rejects(db,D('b',status:"'Pending'",claim:"'c'",lease:"3"))&&await Rejects(db,D('b',status:"'Sent'"))&&await Rejects(db,D('b',status:"'Pending'",sent:"5")),"（任意通知メール）配信行：Claim・LeaseUntil は Sending のときだけ、SentAt は Sent のときだけ");
 Check(await Rejects(db,D('b',rid:"mno:x"))&&await Rejects(db,D('b',rid:Rid('z'))),"（任意通知メール）配信行：存在しない宛先行を拒否");
 Check(!await Rejects(db,D('b'))&&!await Rejects(db,D('c',status:"'Sending'",attempts:"1",claim:"'c'",lease:"3"))&&!await Rejects(db,D('d',status:"'Sent'",attempts:"1",sent:"5"))&&!await Rejects(db,D('e',status:"'Cancelled'",err:"'Expired'"))&&!await Rejects(db,D('f',status:"'Failed'",attempts:"5",err:"'RetryLimit'")),"（任意通知メール）配信行：正しい行（5状態）は入る");
 Check(await Rejects(db,D('b')),"（任意通知メール）同じ宛先への配信行の二重作成は拒否（RecipientIdが主キー＝重複防止）");
 Check(await Rejects(db,"DELETE FROM ManualNotificationRecipients WHERE Id='"+Rid('b')+"'")&&await Rejects(db,"DELETE FROM ManualNotificationOperations WHERE Id='"+Op("n1")+"'")&&await Rejects(db,"DELETE FROM ManualNotificationOperations WHERE Id='"+Op("n2")+"'"),"（任意通知メール）配信行・受付記録が参照する宛先行・操作行の削除はRestrictで拒否");
 // UserNotificationPreferences.ManualMailOptedIn。
 const string pref="INSERT INTO UserNotificationPreferences (UserId,ManualPushOptedOut,DailyDigestOptedOut,ManualMailOptedIn,Version,ChangedAt) VALUES ";
 Check(await Rejects(db,pref+"('synthetic-user',0,0,1,1,1)")&&await Rejects(db,"UPDATE UserNotificationPreferences SET ManualMailOptedIn=2")&&await Rejects(db,"UPDATE UserNotificationPreferences SET ManualPushOptedOut=2")&&await Rejects(db,"UPDATE UserNotificationPreferences SET DailyDigestOptedOut=2")&&await Rejects(db,"UPDATE UserNotificationPreferences SET Version=0")&&await Rejects(db,"UPDATE UserNotificationPreferences SET UserId='no-such-user'"),"（任意通知メール）通知設定：主キー重複・真偽値2・Version0・存在しない利用者を拒否（既存のCHECKも保たれる）");
 await Execute(db,"UPDATE UserNotificationPreferences SET ManualMailOptedIn=1");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserNotificationPreferences WHERE ManualMailOptedIn=1 AND ManualPushOptedOut=1")==1,"（任意通知メール）ManualMailOptedIn=1 を保存できる");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（任意通知メール）通知設定のある利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（任意通知メール）外部キー違反なし・整合性検査OK");
});
// 曲の開始通知の範囲の撤去（migration DropPartStartScope。T66）：直前migration（AddPartStartScope）の隔離合成DBに「All」の行を入れて更新し、
// 列3つとCHECKだけが消え、EventNotificationSettings の他の列・値・FK・他の表が保たれること。
await Run(async db=>{
 const string previous="20261221004104_AddPartStartScope";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==57,"（開始通知の範囲の撤去）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Insert(db,"SessionEvents",new(){["Id"]="'synthetic-event'",["Title"]="'合成イベント'",["PhaseKind"]="'Hidden'",["ScheduledDate"]="'2026-01-01'",["CreatedAt"]="'2026-01-01T00:00:00Z'"});
 await Execute(db,"INSERT INTO EventNotificationSettings (EventId,UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt,CopiedFromDefaultAt,PartStartScope,PartStartScopeArmedAt,PartStartScopeArmedProgressVersion) VALUES ('synthetic-event','synthetic-user',1,1,0,0,0,1,3,1800000002,1800000001,'All',1800000100,0)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','EventNotificationSettings') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（開始通知の範囲の撤去）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（開始通知の範囲の撤去）既存の全表の行が一致（EventNotificationSettings を除く）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventNotificationSettings') WHERE name LIKE 'PartStartScope%'")==0,"（開始通知の範囲の撤去）範囲の列3つが消える");
 Check((await Rows(db,"SELECT EventId,UserId,PushOpening,PushPreparation,PushPartStart,MailOpening,MailPreparation,MailPartStart,Version,ChangedAt,CopiedFromDefaultAt FROM EventNotificationSettings")).Select(r=>string.Join("|",r)).SequenceEqual(["synthetic-event|synthetic-user|1|1|0|0|0|1|3|1800000002|1800000001"]),"（開始通知の範囲の撤去）設定の行と値は保たれる");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE name='CK_EventNotificationSetting_PartStartScope' OR sql LIKE '%CK_EventNotificationSetting_PartStartScope%'")==0,"（開始通知の範囲の撤去）範囲のCHECKが消える");
 Check(await Rejects(db,"DELETE FROM SessionEvents WHERE Id='synthetic-event'")&&await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（開始通知の範囲の撤去）設定のあるイベント・利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（開始通知の範囲の撤去）FK・整合性に問題なし");
});
// 最終ログイン（migration AddUserLastLogin。要件F01）：直前migration（DropPartStartScope）の隔離合成DBを更新し、
// 新しい表だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない（行なし＝不明）。主キー・CHECK・FK（Restrict）。
await Run(async db=>{
 const string previous="20261221060133_DropPartStartScope";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==58,"（最終ログイン）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（最終ログイン）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（最終ログイン）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "AccountDevices" or "UserServiceNoticeOptOuts" or "UserNotificationKindSettings" or "AccountDeletionRequests" or "DeletedAccounts" or "EventPresetSections" or "AccountRecoveryRequests" or "AdminNotificationPreferences" or "AdminNotificationDeliveries" or "SelfReleaseRequests" or "EventSpectatorWaits" or "EventCheckinItems" or "CheckinItemPresets" or "EventCheckinConfirmations" or "ApprovalRecords")).SequenceEqual(["UserLastLogins"])&&tablesBefore.Except(tablesAfter).Count()==0,"（最終ログイン）増える表は UserLastLogins だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserLastLogins")==0,"（最終ログイン）既存の利用者へ行を作らない（行なし＝不明）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('UserLastLogins') WHERE name IN ('UserId','LastLoginAt') AND \"notnull\"=1")==2&&await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('UserLastLogins')")==2,"（最終ログイン）列は UserId・LastLoginAt（NOT NULL）の2つだけ");
 await Execute(db,"INSERT INTO UserLastLogins (UserId,LastLoginAt) VALUES ('synthetic-user',1800000000)");
 Check(await Rejects(db,"INSERT INTO UserLastLogins (UserId,LastLoginAt) VALUES ('synthetic-user',1800000001)"),"（最終ログイン）利用者ごとに1行（主キー）");
 Check(await Rejects(db,"INSERT INTO UserLastLogins (UserId,LastLoginAt) VALUES ('missing-user',1800000000)"),"（最終ログイン）存在しない利用者は拒否（FK）");
 Check(await Rejects(db,"UPDATE UserLastLogins SET LastLoginAt=0 WHERE UserId='synthetic-user'"),"（最終ログイン）0以下の時刻は拒否（CHECK）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（最終ログイン）記録のある利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（最終ログイン）FK・整合性に問題なし");
});
// アカウント削除（migration AddAccountDeletion）：直前migration（AddUserLastLogin）の隔離合成DBを更新し、
// 新しい2表だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。主キー・部分一意索引・CHECK・FK（Restrict）。
await Run(async db=>{
 const string previous="20261222011617_AddUserLastLogin";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==59,"（アカウント削除）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（アカウント削除）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（アカウント削除）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "AccountDevices" or "UserServiceNoticeOptOuts" or "UserNotificationKindSettings" or "EventPresetSections" or "AccountRecoveryRequests" or "AdminNotificationPreferences" or "AdminNotificationDeliveries" or "SelfReleaseRequests" or "EventSpectatorWaits" or "EventCheckinItems" or "CheckinItemPresets" or "EventCheckinConfirmations" or "ApprovalRecords")).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["AccountDeletionRequests","DeletedAccounts"])&&tablesBefore.Except(tablesAfter).Count()==0,"（アカウント削除）増える表は AccountDeletionRequests・DeletedAccounts だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AccountDeletionRequests")==0&&await Scalar(db,"SELECT COUNT(*) FROM DeletedAccounts")==0,"（アカウント削除）既存DBへ行を作らない");
 await Execute(db,"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt) VALUES ('r1','synthetic-user','synthetic reason','Pending',1800000000)");
 Check(await Rejects(db,"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt) VALUES ('r2','synthetic-user','synthetic reason','Pending',1800000001)"),"（アカウント削除）確認待ちは利用者ごとに1件（部分一意索引）");
 Check(await Rejects(db,"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt) VALUES ('r3','missing-user','synthetic reason','Pending',1800000000)"),"（アカウント削除）存在しない利用者は拒否（FK）");
 Check(await Rejects(db,"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt) VALUES ('r4','synthetic-user','ab','Cancelled',1800000000)"),"（アカウント削除）判断済みは理由が空であること（CHECK）");
 Check(await Rejects(db,"UPDATE AccountDeletionRequests SET Status='Done' WHERE Id='r1'"),"（アカウント削除）状態は4種だけ（CHECK）");
 await Execute(db,"UPDATE AccountDeletionRequests SET Status='Approved',Reason='',DecidedAt=1800000100,DecidedBy='synthetic-user' WHERE Id='r1'");
 await Execute(db,"INSERT INTO AccountDeletionRequests (Id,UserId,Reason,Status,CreatedAt) VALUES ('r5','synthetic-user','synthetic reason','Pending',1800000200)");
 var hash=new string('a',64);
 await Execute(db,"INSERT INTO DeletedAccounts (UserId,DeletedAt,RecoveryKeyHash,RequestId) VALUES ('synthetic-user',1800000100,'"+hash+"','r1')");
 Check(await Rejects(db,"INSERT INTO DeletedAccounts (UserId,DeletedAt,RecoveryKeyHash,RequestId) VALUES ('synthetic-user',1800000100,'"+new string('b',64)+"','r5')"),"（アカウント削除）削除済みの印は利用者ごとに1行（主キー）");
 Check(await Rejects(db,"UPDATE DeletedAccounts SET RecoveryKeyHash='short' WHERE UserId='synthetic-user'"),"（アカウント削除）復旧キーのハッシュは64字（CHECK）");
 Check(await Rejects(db,"UPDATE DeletedAccounts SET RecoveredAt=1800000300 WHERE UserId='synthetic-user'"),"（アカウント削除）復旧の時刻と先は対で指定（CHECK）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（アカウント削除）記録のある利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（アカウント削除）FK・整合性に問題なし");
});
// イベントのプリセット区画（migration AddEventPresetSections）：直前migration（AddAccountDeletion）の隔離合成DBを更新し、
// 新しい表だけが増え、既存の全表の行が変わらないこと。行は作らない（行なし＝未設定）。主キー・CHECK（区画名・JSON・版）。
await Run(async db=>{
 const string previous="20261227131318_AddAccountDeletion";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==60,"（プリセット区画）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（プリセット区画）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（プリセット区画）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "AccountDevices" or "UserServiceNoticeOptOuts" or "UserNotificationKindSettings" or "AccountRecoveryRequests" or "AdminNotificationPreferences" or "AdminNotificationDeliveries" or "SelfReleaseRequests" or "EventSpectatorWaits" or "EventCheckinItems" or "CheckinItemPresets" or "EventCheckinConfirmations" or "ApprovalRecords")).SequenceEqual(["EventPresetSections"])&&tablesBefore.Except(tablesAfter).Count()==0,"（プリセット区画）増える表は EventPresetSections だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventPresetSections")==0,"（プリセット区画）行を作らない（行なし＝未設定）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventPresetSections') WHERE name IN ('Section','Body','RowVersion') AND \"notnull\"=1")==3&&await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventPresetSections')")==3,"（プリセット区画）列は Section・Body・RowVersion（NOT NULL）の3つだけ");
 await Execute(db,"INSERT INTO EventPresetSections (Section,Body,RowVersion) VALUES ('Phase','{\"items\":[]}',1)");
 Check(await Rejects(db,"INSERT INTO EventPresetSections (Section,Body,RowVersion) VALUES ('Phase','{}',1)"),"（プリセット区画）区画ごとに1行（主キー）");
 Check(await Rejects(db,"INSERT INTO EventPresetSections (Section,Body,RowVersion) VALUES ('Other','{}',1)"),"（プリセット区画）区画名は Phase・Timetable・Question だけ（CHECK）");
 Check(await Rejects(db,"INSERT INTO EventPresetSections (Section,Body,RowVersion) VALUES ('Timetable','not json',1)"),"（プリセット区画）JSONでない本文は拒否（CHECK）");
 Check(await Rejects(db,"INSERT INTO EventPresetSections (Section,Body,RowVersion) VALUES ('Question','{}',0)"),"（プリセット区画）版は1以上（CHECK）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（プリセット区画）FK・整合性に問題なし");
});
// アカウント復旧（migration AddAccountRecovery）：直前migration（AddEventPresetSections）の隔離合成DBを更新し、
// 新しい1表だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。部分一意索引・CHECK・FK（Restrict）。
await Run(async db=>{
 const string previous="20261227152421_AddEventPresetSections";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==61,"（アカウント復旧）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（アカウント復旧）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（アカウント復旧）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "AccountDevices" or "UserServiceNoticeOptOuts" or "UserNotificationKindSettings" or "AdminNotificationPreferences" or "AdminNotificationDeliveries" or "SelfReleaseRequests" or "EventSpectatorWaits" or "EventCheckinItems" or "CheckinItemPresets" or "EventCheckinConfirmations" or "ApprovalRecords")).SequenceEqual(["AccountRecoveryRequests"])&&tablesBefore.Except(tablesAfter).Count()==0,"（アカウント復旧）増える表は AccountRecoveryRequests だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AccountRecoveryRequests")==0,"（アカウント復旧）既存DBへ行を作らない");
 await Execute(db,"INSERT INTO AspNetUsers (Id,UserName,NormalizedUserName,DisplayName,Enabled,IsAdmin,Bootstrap,EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount) VALUES ('synthetic-old','deleted:synthetic-old','DELETED:SYNTHETIC-OLD','旧',0,0,0,0,0,0,0,0)");
 await Execute(db,"INSERT INTO AccountRecoveryRequests (Id,UserId,DeletedUserId,Explanation,Status,CreatedAt) VALUES ('q1','synthetic-user','synthetic-old','synthetic explanation','Pending',1800000000)");
 Check(await Rejects(db,"INSERT INTO AccountRecoveryRequests (Id,UserId,DeletedUserId,Explanation,Status,CreatedAt) VALUES ('q2','synthetic-user','synthetic-old','synthetic explanation','Pending',1800000001)"),"（アカウント復旧）確認待ちは復旧先ごとに1件（部分一意索引）");
 Check(await Rejects(db,"INSERT INTO AccountRecoveryRequests (Id,UserId,DeletedUserId,Explanation,Status,CreatedAt) VALUES ('q3','missing-user','synthetic-old','synthetic explanation','Cancelled',1800000001)"),"（アカウント復旧）存在しない利用者は拒否（FK）");
 Check(await Rejects(db,"INSERT INTO AccountRecoveryRequests (Id,UserId,DeletedUserId,Explanation,Status,CreatedAt) VALUES ('q4','synthetic-user','synthetic-user','synthetic explanation','Cancelled',1800000001)"),"（アカウント復旧）復旧先と削除済みは別の利用者（CHECK）");
 Check(await Rejects(db,"UPDATE AccountRecoveryRequests SET Status='Done' WHERE Id='q1'"),"（アカウント復旧）状態は4種だけ（CHECK）");
 Check(await Rejects(db,"UPDATE AccountRecoveryRequests SET Status='Approved',DecidedAt=1800000100 WHERE Id='q1'"),"（アカウント復旧）判断済みは説明が空であること（CHECK）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-old'"),"（アカウント復旧）記録のある利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（アカウント復旧）FK・整合性の検査が通る");
});
// 管理者向け通知（migration AddAdminNotifications）：直前migration（AddAccountRecovery）の隔離合成DBを更新し、
// 新しい2表だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。主キー・CHECK・FK（Restrict）。
await Run(async db=>{
 const string previous="20261227155929_AddAccountRecovery";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==62,"（管理者向け通知）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（管理者向け通知）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（管理者向け通知）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "AccountDevices" or "UserServiceNoticeOptOuts" or "UserNotificationKindSettings" or "SelfReleaseRequests" or "EventSpectatorWaits" or "EventCheckinItems" or "CheckinItemPresets" or "EventCheckinConfirmations" or "ApprovalRecords")).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["AdminNotificationDeliveries","AdminNotificationPreferences"])&&tablesBefore.Except(tablesAfter).Count()==0,"（管理者向け通知）増える表は AdminNotificationDeliveries・AdminNotificationPreferences だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AdminNotificationPreferences")==0&&await Scalar(db,"SELECT COUNT(*) FROM AdminNotificationDeliveries")==0,"（管理者向け通知）既存DBへ行を作らない");
 await Execute(db,"INSERT INTO AdminNotificationPreferences (UserId,Kind,MailEnabled,PushEnabled,Version,ChangedAt) VALUES ('synthetic-user','InvitationRequested',1,0,1,1800000000)");
 Check(await Rejects(db,"INSERT INTO AdminNotificationPreferences (UserId,Kind,MailEnabled,PushEnabled,Version,ChangedAt) VALUES ('synthetic-user','InvitationRequested',0,0,1,1800000000)"),"（管理者向け通知）設定は利用者×種類ごとに1行（主キー）");
 Check(await Rejects(db,"INSERT INTO AdminNotificationPreferences (UserId,Kind,MailEnabled,PushEnabled,Version,ChangedAt) VALUES ('missing-user','InvitationRequested',0,0,1,1800000000)"),"（管理者向け通知）存在しない利用者は拒否（FK）");
 Check(await Rejects(db,"INSERT INTO AdminNotificationPreferences (UserId,Kind,MailEnabled,PushEnabled,Version,ChangedAt) VALUES ('synthetic-user','x',0,0,0,1800000000)"),"（管理者向け通知）版は1以上（CHECK）");
 await Execute(db,"INSERT INTO AdminNotificationDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:a','Mail','synthetic-user','InvitationRequested',1800000000,1800086400,'Pending',0)");
 await Execute(db,"INSERT INTO AdminNotificationDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:a','Push','synthetic-user','InvitationRequested',1800000000,1800000600,'Pending',0)");
 Check(await Rejects(db,"INSERT INTO AdminNotificationDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:a','Mail','synthetic-user','InvitationRequested',1800000000,1800086400,'Pending',0)"),"（管理者向け通知）同じ通知・同じ経路は1行（主キー）");
 Check(await Rejects(db,"INSERT INTO AdminNotificationDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:b','Sms','synthetic-user','InvitationRequested',1800000000,1800086400,'Pending',0)"),"（管理者向け通知）経路は Mail・Push だけ（CHECK）");
 Check(await Rejects(db,"UPDATE AdminNotificationDeliveries SET Status='Done' WHERE MessageId='ntf:a' AND Channel='Mail'"),"（管理者向け通知）状態は5種だけ（CHECK）");
 Check(await Rejects(db,"UPDATE AdminNotificationDeliveries SET Status='Sending' WHERE MessageId='ntf:a' AND Channel='Mail'"),"（管理者向け通知）送信中は Claim と LeaseUntil が要る（CHECK）");
 Check(await Rejects(db,"DELETE FROM AspNetUsers WHERE Id='synthetic-user'"),"（管理者向け通知）記録のある利用者の削除はRestrictで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（管理者向け通知）FK・整合性に問題なし");
});
// 本人の登録取り消しの申請（migration AddSelfReleaseRequests）：直前migration（AddDesignStyle）の隔離合成DBを更新し、
// 履歴の末尾が AddDesignStyle の公開版のDBから、そのまま最新へ進めること（IDの並びがマージ順と食い違い、更新が unknown-history で止まった事故の再発防止）。
// 新しい1表だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。部分一意索引・CHECK・FK（Restrict）。
await Run(async db=>{
 const string previous="20261228235629_AddDesignStyle";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==64,"（取り消し申請）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 db.GetService<IMigrator>().Migrate("20261229003000_AddSelfReleaseRequests");
 Check((await db.Database.GetAppliedMigrationsAsync()).Last()=="20261229003000_AddSelfReleaseRequests"&&(await db.Database.GetAppliedMigrationsAsync()).Count()==65,"（取り消し申請）履歴の末尾が AddDesignStyle のDBから最新（65件）へ進める");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（取り消し申請）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).SequenceEqual(["SelfReleaseRequests"])&&tablesBefore.Except(tablesAfter).Count()==0,"（取り消し申請）増える表は SelfReleaseRequests だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM SelfReleaseRequests")==0,"（取り消し申請）既存DBへ行を作らない");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_SelfReleaseRequests_EventId_UserId_Target' AND sql LIKE '%UNIQUE%' AND sql LIKE '%Pending%'")==1,"（取り消し申請）同じ対象の承認待ちは1件だけ（部分一意索引）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE name='SelfReleaseRequests' AND sql LIKE '%CK_SelfReleaseRequest_Status%' AND sql LIKE '%CK_SelfReleaseRequest_Reason%' AND sql LIKE '%CK_SelfReleaseRequest_At%'")==1,"（取り消し申請）状態・理由・時刻のCHECKがある");
 Check(await Rejects(db,"INSERT INTO SelfReleaseRequests (Id,EventId,UserId,Target,Reason,Status,CreatedAt) VALUES ('srr:x','missing-event','synthetic-user','spectator','合成の理由','Pending',1800000000)"),"（取り消し申請）存在しないイベントは拒否（FK）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（取り消し申請）FK・整合性に問題なし");
});
// 画面デザインの選択（migration AddDesignStyle）：直前migration（AddAdminNotifications）の隔離合成DBを更新し、
// 個人・サイトの2表へ列 Style（NULL可）だけが増え、既存行・認証表が変わらないこと。CHECKは0〜3。
await Run(async db=>{
 const string previous="20261227162038_AddAdminNotifications";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==63,"（画面デザイン）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO UserThemePreferences (UserId,ThemeId,Mode,RowVersion) VALUES ('synthetic-user',NULL,1,2)");
 await Execute(db,"INSERT INTO SiteThemePreferences (Id,ThemeId,Mode,RowVersion) VALUES (1,NULL,2,3)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore.Where(t=>t is not("UserThemePreferences" or "SiteThemePreferences")).ToArray());
 db.GetService<IMigrator>().Migrate("20261228235629_AddDesignStyle");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==64,"（画面デザイン）直前から更新");
 var others=tablesBefore.Where(t=>t is not("UserThemePreferences" or "SiteThemePreferences")).ToArray();
 var dataAfter=await TableData(db,others);
 Check(others.All(t=>dataBefore[t]==dataAfter[t]),"（画面デザイン）他の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Where(NotNoticeTable).Where(t=>t!="SelfReleaseRequests").SequenceEqual(tablesBefore),"（画面デザイン）表は増減しない");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('UserThemePreferences') WHERE name='Style' AND \"notnull\"=0")==1&&await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('SiteThemePreferences') WHERE name='Style' AND \"notnull\"=0")==1,"（画面デザイン）列 Style はNULL可で2表へ増える");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserThemePreferences WHERE UserId='synthetic-user' AND Mode=1 AND RowVersion=2 AND Style IS NULL")==1&&await Scalar(db,"SELECT COUNT(*) FROM SiteThemePreferences WHERE Id=1 AND Mode=2 AND RowVersion=3 AND Style IS NULL")==1,"（画面デザイン）既存行は保たれ、Styleは未設定（既定のA）");
 await Execute(db,"UPDATE UserThemePreferences SET Style=3 WHERE UserId='synthetic-user'");
 await Execute(db,"UPDATE SiteThemePreferences SET Style=0 WHERE Id=1");
 Check(await Rejects(db,"UPDATE UserThemePreferences SET Style=4 WHERE UserId='synthetic-user'")&&await Rejects(db,"UPDATE SiteThemePreferences SET Style=-1 WHERE Id=1"),"（画面デザイン）Style は0〜3だけ（CHECK）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（画面デザイン）FK・整合性に問題なし");
});
// 画面CSSの上書き（migration AddCustomCss）：直前migration（AddEventWaitlist）の隔離合成DBを更新し、
// 個人・サイトの2表へ列 CustomCss（NULL可）・CustomCssEnabled（既定0）だけが増え、既存行・認証表が変わらないこと。CHECKは有効0/1・本文16384文字まで。
await Run(async db=>{
 const string previous="20261229012609_AddEventWaitlist";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==66,"（画面CSS）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO UserThemePreferences (UserId,ThemeId,Mode,Style,RowVersion) VALUES ('synthetic-user',NULL,1,2,2)");
 await Execute(db,"INSERT INTO SiteThemePreferences (Id,ThemeId,Mode,Style,RowVersion) VALUES (1,NULL,2,3,3)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var others=tablesBefore.Where(t=>t is not("UserThemePreferences" or "SiteThemePreferences")).ToArray();
 var dataBefore=await TableData(db,others);
 db.GetService<IMigrator>().Migrate("20261229030655_AddCustomCss");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==67,"（画面CSS）直前から更新");
 Check(others.All(t=>dataBefore[t]==TableData(db,others).Result[t]),"（画面CSS）他の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Where(NotNoticeTable).Where(t=>t!="ApprovalRecords").SequenceEqual(tablesBefore),"（画面CSS）表は増減しない（以後に追加した承認履歴の表を除く）");
 foreach(var t in new[]{"UserThemePreferences","SiteThemePreferences"})
  Check(await Scalar(db,$"SELECT COUNT(*) FROM pragma_table_info('{t}') WHERE name='CustomCss' AND \"notnull\"=0")==1&&await Scalar(db,$"SELECT COUNT(*) FROM pragma_table_info('{t}') WHERE name='CustomCssEnabled' AND \"notnull\"=1 AND dflt_value='0'")==1,"（画面CSS）"+t+" の列は CustomCss（NULL可）・CustomCssEnabled（NOT NULL・既定0）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserThemePreferences WHERE UserId='synthetic-user' AND Mode=1 AND Style=2 AND RowVersion=2 AND CustomCss IS NULL AND CustomCssEnabled=0")==1&&await Scalar(db,"SELECT COUNT(*) FROM SiteThemePreferences WHERE Id=1 AND Mode=2 AND Style=3 AND RowVersion=3 AND CustomCss IS NULL AND CustomCssEnabled=0")==1,"（画面CSS）既存行は他の値を保ち、本文なし・無効");
 await Execute(db,"UPDATE UserThemePreferences SET CustomCss='a{}',CustomCssEnabled=1 WHERE UserId='synthetic-user'");
 await Execute(db,"UPDATE SiteThemePreferences SET CustomCss='a{}',CustomCssEnabled=1 WHERE Id=1");
 Check(await Rejects(db,"UPDATE UserThemePreferences SET CustomCssEnabled=2 WHERE UserId='synthetic-user'")&&await Rejects(db,"UPDATE SiteThemePreferences SET CustomCssEnabled=-1 WHERE Id=1"),"（画面CSS）有効は0/1だけ（CHECK）");
 Check(await Rejects(db,"UPDATE UserThemePreferences SET CustomCss=printf('%.*c',16385,'a') WHERE UserId='synthetic-user'")&&await Rejects(db,"UPDATE SiteThemePreferences SET CustomCss=printf('%.*c',16385,'a') WHERE Id=1"),"（画面CSS）本文は16384文字まで（CHECK）");
 await Execute(db,"UPDATE UserThemePreferences SET CustomCss=printf('%.*c',16384,'a') WHERE UserId='synthetic-user'");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（画面CSS）FK・整合性に問題なし");
});
// 操作履歴・監査履歴（migration AddOperationHistory）：直前migration（AddCustomCss）の隔離合成DBを更新し、
// Audits へ列 BeforeState・AfterState（NULL可）が増え、新しい表 ApprovalRecords ができ、既存の全表の行（Audits の既存行を含む）が変わらないこと。
await Run(async db=>{
 const string previous="20261229030655_AddCustomCss";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==67,"（操作履歴）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO Audits (Id,ActorId,Action,EntityId,At,Detail) VALUES ('synthetic-audit','synthetic-user','SiteSettingsUpdated','site',1700000000,'既存の行')");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 db.GetService<IMigrator>().Migrate("20261229150952_AddOperationHistory");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==68,"（操作履歴）直前から最新へ更新");
 Check(tablesBefore.All(t=>dataBefore[t]==TableData(db,tablesBefore).Result[t]||t=="Audits"),"（操作履歴）他の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).SequenceEqual(["ApprovalRecords"])&&tablesBefore.Except(tablesAfter).Count()==0,"（操作履歴）増える表は ApprovalRecords だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM Audits WHERE Id='synthetic-audit' AND Detail='既存の行' AND BeforeState IS NULL AND AfterState IS NULL")==1&&await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('Audits') WHERE name IN ('BeforeState','AfterState') AND \"notnull\"=0")==2,"（操作履歴）既存の監査行は変わらず、新しい2列はNULL可で既存行はNULL");
 await Execute(db,"UPDATE Audits SET BeforeState='{\"a\":\"b\"}',AfterState='{\"a\":\"c\"}' WHERE Id='synthetic-audit'");
 Check(await Rejects(db,"UPDATE Audits SET BeforeState='' WHERE Id='synthetic-audit'")&&await Rejects(db,"UPDATE Audits SET AfterState=printf('%.*c',4001,'a') WHERE Id='synthetic-audit'"),"（操作履歴）状態データは1〜4000文字（CHECK）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ApprovalRecords")==0,"（操作履歴）既存DBへ承認履歴の行を作らない");
 const string ok="INSERT INTO ApprovalRecords (Id,Kind,RequestId,EventId,ApplicantId,ReviewerId,Result,RequestedAt,DecidedAt,Summary,ApplicantReason,DecisionReason) VALUES ";
 await Execute(db,ok+"('r1','InvitationRequest','q1',NULL,'a','b','Approved',10,20,'要約',NULL,NULL)");
 Check(await Rejects(db,ok+"('r2','InvitationRequest','q1',NULL,'a','b','Rejected',10,20,'要約',NULL,NULL)"),"（操作履歴）同じ種類・同じ申請は1行だけ（一意）");
 Check(await Rejects(db,ok+"('r3','Unknown','q3',NULL,'a','b','Approved',10,20,'要約',NULL,NULL)")&&await Rejects(db,ok+"('r4','SelfRelease','q4',NULL,'a','b','Pending',10,20,'要約',NULL,NULL)")&&await Rejects(db,ok+"('r5','SelfRelease','q5',NULL,'a','b','Approved',30,20,'要約',NULL,NULL)")&&await Rejects(db,ok+"('r6','SelfRelease','q6',NULL,'a','b','Approved',10,20,'',NULL,NULL)")&&await Rejects(db,ok+"('r7','SelfRelease','q7',NULL,'a','b','Approved',10,20,'要約','',NULL)"),"（操作履歴）種類・結果・時刻の順・空の要約・空の理由はCHECKで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（操作履歴）FK・整合性に問題なし");
});
// 観覧のキャンセル待ち（migration AddEventWaitlist）：直前migration（AddDesignStyle）の隔離合成DBを更新し、
// 新しい表 EventSpectatorWaits と SessionEvents の2列だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。
await Run(async db=>{
 const string previous="20261228235629_AddDesignStyle";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==64,"（キャンセル待ち）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 db.GetService<IMigrator>().Migrate("20261229012609_AddEventWaitlist");
 Check((await db.Database.GetAppliedMigrationsAsync()).Last()=="20261229012609_AddEventWaitlist"&&(await db.Database.GetAppliedMigrationsAsync()).Count()==66,"（キャンセル待ち）履歴の末尾が AddDesignStyle のDBから、AddSelfReleaseRequests と AddEventWaitlist の2件を続けて最新（66件）へ進める");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]||t=="SessionEvents"),"（キャンセル待ち）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["EventSpectatorWaits","SelfReleaseRequests"])&&tablesBefore.Except(tablesAfter).Count()==0,"（キャンセル待ち）増える表は EventSpectatorWaits・SelfReleaseRequests だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventSpectatorWaits")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('SessionEvents') WHERE name IN ('WaitlistEnabled','WaitlistDeadline')")==2,"（キャンセル待ち）既存DBへ行を作らず、SessionEvents に2列が増える");
 Check(await Rejects(db,"INSERT INTO EventSpectatorWaits (EventId,UserId,Sequence,RegisteredAt,RegisteredBy) VALUES ('missing-event','synthetic-user',1,'x','synthetic-user')"),"（キャンセル待ち）存在しないイベントはFKで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（キャンセル待ち）FK・整合性に問題なし");
});
// 公開版（履歴の末尾が AddDesignStyle）から、AddSelfReleaseRequests → AddEventWaitlist → AddCustomCss → AddOperationHistory → AddCheckinItems → AddServiceNoticeAndDevices → AddEventNotificationLeadMinutes → MergeAdminNotificationKinds → AddUserNotificationKindSettings → AddDailyDigestMinute → AddEventSlotLocks → AddTableDensity → AddEventChangeNotices → AddNotificationConfirmation → AddNoticeQuestions の16件を続けて適用できること（1回の適用で済ませる運用の前提）。
await Run(async db=>{
 db.GetService<IMigrator>().Migrate("20261228235629_AddDesignStyle");
 Check((await db.Database.GetAppliedMigrationsAsync()).Last()=="20261228235629_AddDesignStyle"&&(await db.Database.GetAppliedMigrationsAsync()).Count()==64,"（4件続けて）更新前は履歴の末尾が AddDesignStyle");
 await SeedIdentity(db);
 var pending=(await db.Database.GetPendingMigrationsAsync()).ToArray();
 Check(pending.Select(m=>m.Split('_',2)[1]).SequenceEqual(["AddSelfReleaseRequests","AddEventWaitlist","AddCustomCss","AddOperationHistory","AddCheckinItems","AddServiceNoticeAndDevices","AddEventNotificationLeadMinutes","MergeAdminNotificationKinds","AddUserNotificationKindSettings","AddDailyDigestMinute","AddEventSlotLocks","AddTableDensity","AddEventChangeNotices","AddNotificationConfirmation","AddNoticeQuestions","AddNoticeDeliveries","AddAccountMailSchema","AddEventPhaseNotices","AddRegistrationMailItems","AddCheckinShortCode","RelaxEventQuestionPublicText","AddCombinedPartRequests","AddEventViewAfterRecruitment"]),"（23件続けて）保留はこの順の23件だけ");
 var usersBefore=await Scalar(db,"SELECT COUNT(*) FROM AspNetUsers");
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0&&await Scalar(db,"SELECT COUNT(*) FROM AspNetUsers")==usersBefore,"（22件続けて）22件を続けて適用でき、認証表の行は変わらない");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（12件続けて）FK・整合性に問題なし");
});
// チェックイン項目（migration AddCheckinItems）：直前migration（AddCustomCss）の隔離合成DBを更新し、新表3つだけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。
await Run(async db=>{
 db.GetService<IMigrator>().Migrate("20261229150952_AddOperationHistory");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==68,"（チェックイン項目）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 db.GetService<IMigrator>().Migrate("20261229151030_AddCheckinItems");
 Check((await db.Database.GetAppliedMigrationsAsync()).Last()=="20261229151030_AddCheckinItems"&&(await db.Database.GetAppliedMigrationsAsync()).Count()==69,"（チェックイン項目）履歴の末尾が AddCheckinItems");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（チェックイン項目）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["CheckinItemPresets","EventCheckinConfirmations","EventCheckinItems"])&&tablesBefore.Except(tablesAfter).Count()==0,"（チェックイン項目）増えたのは新表3つだけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventCheckinItems")==0&&await Scalar(db,"SELECT COUNT(*) FROM CheckinItemPresets")==0&&await Scalar(db,"SELECT COUNT(*) FROM EventCheckinConfirmations")==0,"（チェックイン項目）既存DBへ行を作らない");
 Check(await Rejects(db,"INSERT INTO EventCheckinItems (Id,EventId,Text,SortOrder) VALUES ('i1','missing-event','x',0)"),"（チェックイン項目）存在しないイベントの項目は拒否");
 Check(await Rejects(db,"INSERT INTO CheckinItemPresets (Id,Text,SortOrder) VALUES ('p1','',0)")&&await Rejects(db,"INSERT INTO CheckinItemPresets (Id,Text,SortOrder) VALUES ('p2','"+new string('a',201)+"',0)"),"（チェックイン項目）文言は1〜200字だけ");
 Check(await Rejects(db,"INSERT INTO EventCheckinConfirmations (EventId,UserId,ConfirmedAt,ItemsHash) VALUES ('missing-event','synthetic-user','x','"+new string('a',64)+"')"),"（チェックイン項目）存在しないイベントの確認は拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（チェックイン項目）FK・整合性に問題なし");
});
// 本人宛てのサービス通知のオフ設定と端末の記録（migration AddServiceNoticeAndDevices）：直前migration（AddCheckinItems）の隔離合成DBを更新し、
// 新しい2表（UserServiceNoticeOptOuts・AccountDevices）だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。CHECK・一意・FKを確かめる。
await Run(async db=>{
 const string previous="20261229151030_AddCheckinItems";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==69,"（サービス通知・端末）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（サービス通知・端末）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（サービス通知・端末）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries" or "UserNotificationKindSettings")).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["AccountDevices","UserServiceNoticeOptOuts"])&&tablesBefore.Except(tablesAfter).Count()==0,"（サービス通知・端末）増える表は2表だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserServiceNoticeOptOuts")==0&&await Scalar(db,"SELECT COUNT(*) FROM AccountDevices")==0,"（サービス通知・端末）既存DBへ行を作らない（行なし＝オン／端末なし）");
 await Execute(db,"INSERT INTO UserServiceNoticeOptOuts (UserId,Kind,ChangedAt) VALUES ('synthetic-user','InvitationDecided',1)");
 Check(await Rejects(db,"INSERT INTO UserServiceNoticeOptOuts (UserId,Kind,ChangedAt) VALUES ('synthetic-user','InvitationDecided',2)")&&await Rejects(db,"INSERT INTO UserServiceNoticeOptOuts (UserId,Kind,ChangedAt) VALUES ('synthetic-user','Other',0)")&&await Rejects(db,"INSERT INTO UserServiceNoticeOptOuts (UserId,Kind,ChangedAt) VALUES ('missing-user','InvitationDecided',1)"),"（サービス通知・端末）オフ設定は利用者×種類で一意・時刻は正・存在しない利用者はFKで拒否");
 await Execute(db,"INSERT INTO AccountDevices (Id,UserId,DeviceClass,Browser,Os,FirstSeenAt,LastSeenAt) VALUES ('d1','synthetic-user','pc','Chrome','Windows',10,10)");
 Check(await Rejects(db,"INSERT INTO AccountDevices (Id,UserId,DeviceClass,Browser,Os,FirstSeenAt,LastSeenAt) VALUES ('d2','synthetic-user','pc','Chrome','Windows',10,10)")&&await Rejects(db,"INSERT INTO AccountDevices (Id,UserId,DeviceClass,Browser,Os,FirstSeenAt,LastSeenAt) VALUES ('d3','synthetic-user','fridge','Chrome','Mac',10,10)")&&await Rejects(db,"INSERT INTO AccountDevices (Id,UserId,DeviceClass,Browser,Os,FirstSeenAt,LastSeenAt) VALUES ('d4','synthetic-user','pc','Firefox','Mac',10,9)")&&await Rejects(db,"INSERT INTO AccountDevices (Id,UserId,DeviceClass,Browser,Os,FirstSeenAt,LastSeenAt) VALUES ('d5','missing-user','pc','Chrome','Mac',10,10)"),"（サービス通知・端末）端末は分類ごとに一意・種類と時刻はCHECK・存在しない利用者はFKで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('AccountDevices') WHERE name IN ('Ip','IpAddress','UserAgent','Address')")==0,"（サービス通知・端末）IPアドレス・User-Agentの列を持たない");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（サービス通知・端末）FK・整合性に問題なし");
});
// 表の行の高さ（migration AddTableDensity）：直前migration（AddDailyDigestMinute）の隔離合成DBを更新し、既存の行は NULL＝標準のまま、他の表の行は変わらないこと。
await Run(async db=>{
 const string previous="20261230064500_AddDailyDigestMinute";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==74,"（表の行の高さ）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO UserThemePreferences (UserId,Mode,RowVersion) VALUES ('synthetic-user',1,3)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','UserThemePreferences') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（表の行の高さ）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（表の行の高さ）他の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserThemePreferences WHERE UserId='synthetic-user' AND Mode=1 AND RowVersion=3 AND TableDensity IS NULL")==1,"（表の行の高さ）既存の行は保たれ、行の高さは未設定（標準）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（表の行の高さ）外部キー・整合性に問題なし");
});
// 日時・会場の変更通知（migration AddEventChangeNotices）：直前migration（AddTableDensity）の隔離合成DBを更新し、新表 EventChangeNotices だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。
await Run(async db=>{
 const string previous="20261230075000_AddTableDensity";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==76,"（変更通知）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(!tablesBefore.Contains("EventChangeNotices"),"（変更通知）更新前に新表はない");
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（変更通知）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（変更通知）既存の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='EventChangeNotices'")==1&&await Scalar(db,"SELECT COUNT(*) FROM EventChangeNotices")==0,"（変更通知）新表が増え、行は空");
 await Execute(db,"INSERT INTO SessionEvents (Id,Title,Description,DescriptionFormat,Location,LocationUrl,ScheduledDate,AnnouncementMessage,DefaultPrepSeconds,RoundStarts,ClockFormat,DurationFormat,SongIcon,PhaseKind,ManualPhaseOverride,ImportHistoryKnown,HasEverRegistrationPhase,SelfReleaseAllowed,WaitlistEnabled,CreatedAt,RowVersion,Icon) VALUES ('ev-cn','合成','','text','','','2026-10-25T00:00:00Z','',600,1,'seconds','units','🎵','Hidden',0,1,0,0,0,'2026-01-01T00:00:00.000Z',1,'🎵')");
 await Execute(db,"INSERT INTO EventChangeNotices (EventId,BaseScheduledDate,BaseOpensAt,BaseLocation,LastChangedAt) VALUES ('ev-cn','2026-10-25T00:00:00Z',NULL,'旧会場',1)");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventChangeNotices")==1,"（変更通知）イベントごとに1行を保存できる");
 var dup=false; try{ await Execute(db,"INSERT INTO EventChangeNotices (EventId,BaseScheduledDate,BaseLocation,LastChangedAt) VALUES ('ev-cn','x','y',2)"); }catch{ dup=true; }
 Check(dup,"（変更通知）同じイベントの2行目は入らない（主キー）");
 var bad=false; try{ await Execute(db,"UPDATE EventChangeNotices SET LastChangedAt=0"); }catch{ bad=true; }
 Check(bad,"（変更通知）時刻が0以下は入らない（CHECK）");
 var fk=false; try{ await Execute(db,"INSERT INTO EventChangeNotices (EventId,BaseScheduledDate,BaseLocation,LastChangedAt) VALUES ('none','x','y',2)"); }catch{ fk=true; }
 Check(fk,"（変更通知）存在しないイベントは入らない（外部キー）");
 await Execute(db,"DELETE FROM EventChangeNotices");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（変更通知）外部キー・整合性に問題なし");
});
// 受信箱の通知の配信キュー（migration AddNoticeDeliveries）：直前migration（AddEventChangeNotices）の隔離合成DBを更新し、新表 NoticeDeliveries だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。
await Run(async db=>{
 const string previous="20261230153210_AddNoticeQuestions";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==79,"（配信キュー）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(!tablesBefore.Contains("NoticeDeliveries"),"（配信キュー）更新前に新表はない");
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（配信キュー）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（配信キュー）既存の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='NoticeDeliveries'")==1&&await Scalar(db,"SELECT COUNT(*) FROM NoticeDeliveries")==0,"（配信キュー）新表が増え、行は空");
 await Execute(db,"INSERT INTO NoticeDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts,ExcludeSessionHash) VALUES ('ntf:a','Push','synthetic-user','event-change',0,600,'Pending',0,'s-1')");
 Check(await Scalar(db,"SELECT COUNT(*) FROM NoticeDeliveries")==1,"（配信キュー）通知×経路で1行を保存できる");
 Check(await Rejects(db,"INSERT INTO NoticeDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:a','Push','synthetic-user','event-change',0,600,'Pending',0)"),"（配信キュー）同じ通知・経路の2行目は入らない（主キー）");
 Check(await Rejects(db,"INSERT INTO NoticeDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:b','Sms','synthetic-user','event-change',0,600,'Pending',0)"),"（配信キュー）経路はMail・Pushだけ（CHECK）");
 Check(await Rejects(db,"UPDATE NoticeDeliveries SET Status='Done'"),"（配信キュー）状態は決まった値だけ（CHECK）");
 Check(await Rejects(db,"UPDATE NoticeDeliveries SET Status='Sending'"),"（配信キュー）送信中は Claim と LeaseUntil が必要（CHECK）");
 Check(await Rejects(db,"UPDATE NoticeDeliveries SET ExcludeSessionHash=''"),"（配信キュー）除外するセッションの指紋は空にできない（CHECK）");
 Check(await Rejects(db,"INSERT INTO NoticeDeliveries (MessageId,Channel,UserId,Kind,Due,Expires,Status,Attempts) VALUES ('ntf:c','Push','no-such-user','event-change',0,600,'Pending',0)"),"（配信キュー）存在しない利用者は入らない（外部キー）");
 await Execute(db,"DELETE FROM NoticeDeliveries");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（配信キュー）外部キー・整合性に問題なし");
});
// パスキー削除のメール確認・アカウント削除の完了メール（migration AddAccountMailSchema）：直前migration（AddNoticeDeliveries）の隔離合成DBを更新し、PasskeyDeletionProofs へNULL可の列3つ・新表 AccountDeletionMails だけが増え、既存の行・認証表が変わらないこと。
await Run(async db=>{
 const string previous="20261230180916_AddNoticeDeliveries";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==80,"（アカウント通知メール）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(!tablesBefore.Contains("AccountDeletionMails"),"（アカウント通知メール）更新前に新表はない");
 var userId=(await Rows(db,"SELECT Id FROM AspNetUsers LIMIT 1"))[0][0];
 await Execute(db,"INSERT INTO PasskeyDeletionProofs (Id,UserId,CredentialHash,SessionHash,SecurityStamp,ChallengeHash,CreatedAt,ExpiresAt) VALUES ('p1','"+userId+"',hex(zeroblob(32)),hex(zeroblob(32)),'st',hex(zeroblob(32)),1,2)");
 var otherTables=tablesBefore.Where(t=>t!="PasskeyDeletionProofs").ToArray();
 var dataBefore=await TableData(db,otherTables);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（アカウント通知メール）直前から最新へ更新");
 var dataAfter=await TableData(db,otherTables);
 Check(otherTables.All(t=>dataBefore[t]==dataAfter[t]),"（アカウント通知メール）既存の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM PasskeyDeletionProofs WHERE Id='p1' AND length(CredentialHash)=64 AND CreatedAt=1 AND ExpiresAt=2 AND EmailTokenHash IS NULL AND EmailSentAt IS NULL AND EmailConfirmedAt IS NULL")==1,"（アカウント通知メール）既存の削除の証明の行は変わらず、新しい列はNULL");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AccountDeletionMails'")==1&&await Scalar(db,"SELECT COUNT(*) FROM AccountDeletionMails")==0,"（アカウント通知メール）新表が増え、行は空");
 await Execute(db,"INSERT INTO AccountDeletionMails (RequestId,ProtectedPayload,Status,Attempts,Due,Expires) VALUES ('r1','enc','Pending',0,0,600)");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AccountDeletionMails")==1,"（アカウント通知メール）申請ごとに1行を保存できる");
 Check(await Rejects(db,"INSERT INTO AccountDeletionMails (RequestId,ProtectedPayload,Status,Attempts,Due,Expires) VALUES ('r1','enc','Pending',0,0,600)"),"（アカウント通知メール）同じ申請の2行目は入らない（主キー）");
 Check(await Rejects(db,"UPDATE AccountDeletionMails SET Status='Done'"),"（アカウント通知メール）状態は決まった値だけ（CHECK）");
 Check(await Rejects(db,"UPDATE AccountDeletionMails SET Status='Sending'"),"（アカウント通知メール）送信中は Claim と LeaseUntil が必要（CHECK）");
 Check(await Rejects(db,"UPDATE AccountDeletionMails SET ProtectedPayload=''"),"（アカウント通知メール）暗号化した宛先は空にできない（CHECK）");
 await Execute(db,"DELETE FROM AccountDeletionMails"); await Execute(db,"DELETE FROM PasskeyDeletionProofs");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（アカウント通知メール）外部キー・整合性に問題なし");
});
// 受付コード（migration AddCheckinShortCode）：直前migration（RelaxEventQuestionPublicText）の隔離合成DBを更新し、受付QRの表に列が増えるだけで既存の行が変わらず、既存の行はコードなし（NULL）であること。
await Run(async db=>{
 const string previous="20261231063548_AddRegistrationMailItems";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==83,"（受付コード）更新前は直前migrationまで");
 await SeedIdentity(db);
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventParticipantQrs') WHERE name='ShortCodeHash'")==0,"（受付コード）更新前に列はない");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（受付コード）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.Where(t=>t!="EventParticipantQrs").All(t=>dataBefore[t]==dataAfter[t]),"（受付コード）受付QR以外の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventParticipantQrs') WHERE name='ShortCodeHash' AND \"notnull\"=0")==1&&await Scalar(db,"SELECT COUNT(*) FROM EventParticipantQrs WHERE ShortCodeHash IS NOT NULL")==0,"（受付コード）NULL可の列が増え、既存の行はコードなし");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_index_list('EventParticipantQrs') WHERE \"unique\"=1 AND name LIKE '%ShortCodeHash%'")==1,"（受付コード）(EventId, ShortCodeHash) の一意索引がある");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（受付コード）外部キー・整合性に問題なし");
});
// 登録メール集約の送信待ち（migration AddRegistrationMailItems）：直前migration（AddEventPhaseNotices）の隔離合成DBを更新し、新表が増えるだけで既存の全表の行が変わらず、新表は空であること。
await Run(async db=>{
 const string previous="20261231031224_AddEventPhaseNotices";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==82,"（登録メール集約）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(!tablesBefore.Contains("RegistrationMailItems"),"（登録メール集約）更新前に新表はない");
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（登録メール集約）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（登録メール集約）既存の全表（認証表・BusinessNotificationsを含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='RegistrationMailItems'")==1&&await Scalar(db,"SELECT COUNT(*) FROM RegistrationMailItems")==0,"（登録メール集約）新表が増え、行は空");
 Check(await Rejects(db,"INSERT INTO RegistrationMailItems (Id,EventId,UserId,Kind,CreatedAt,ProtectedPayload,Due,Status,Attempts) VALUES ('x','no-such-event','no-such-user','SpectatorConfirmed','2026-01-01T00:00:00.000Z','p',1,'Pending',0)"),"（登録メール集約）存在しないイベント・利用者は入らない（外部キー）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（登録メール集約）外部キー・整合性に問題なし");
});
// フェーズの変更通知の基準（migration AddEventPhaseNotices）：直前migration（AddAccountMailSchema）の隔離合成DBを更新し、新表が増えるだけで既存の全表の行が変わらず、既存のイベントへ行を作らないこと。
await Run(async db=>{
 const string previous="20261230235318_AddAccountMailSchema";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==81,"（フェーズ通知）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(!tablesBefore.Contains("EventPhaseNotices"),"（フェーズ通知）更新前に新表はない");
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（フェーズ通知）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（フェーズ通知）既存の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='EventPhaseNotices'")==1&&await Scalar(db,"SELECT COUNT(*) FROM EventPhaseNotices")==0,"（フェーズ通知）新表が増え、行は空（既存のイベントへ行を作らない）");
 Check(await Rejects(db,"INSERT INTO EventPhaseNotices (EventId,ObservedClass,Published,UpdatedAt) VALUES ('no-such-event','Hidden',0,1)"),"（フェーズ通知）存在しないイベントは入らない（外部キー）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（フェーズ通知）外部キー・整合性に問題なし");
});
// 日次ダイジェスト送信時刻の分（migration AddDailyDigestMinute）：直前migration（AddServiceNoticeAndDevices）の隔離合成DBを更新し、既存の行の分が0（従来どおり HH:00）で、他の表の行は変わらないこと。
await Run(async db=>{
 const string previous="20261229194502_AddServiceNoticeAndDevices";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==70,"（送信時刻の分）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO ServiceSettings (Id,Name,Description,RowVersion,DeliveryRetentionDays,DailyDigestHourJst) VALUES (1,'合成サイト','',1,90,9)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory','ServiceSettings') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（送信時刻の分）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（送信時刻の分）他の全表（認証表を含む）の行が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM ServiceSettings WHERE Id=1 AND DailyDigestHourJst=9 AND DailyDigestMinuteJst=0 AND DeliveryRetentionDays=90")==1,"（送信時刻の分）既存の行は時刻を保ち、分は0");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（送信時刻の分）外部キー・整合性に問題なし");
});
// パート参加の仮申し込みのロック（migration AddEventSlotLocks）：直前migration（AddServiceNoticeAndDevices）の隔離合成DBを更新し、
// 新表 EventSlotLocks だけが増え、既存の全表の行・認証表が変わらないこと。行は作らない。主キー（1枠1行）・FK（イベント・利用者）を確かめる。
await Run(async db=>{
 const string previous="20261229194502_AddServiceNoticeAndDevices";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==70,"（ロック）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（ロック）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（ロック）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("UserNotificationKindSettings" or "EventChangeNotices" or "NoticeDeliveries")).OrderBy(t=>t,StringComparer.Ordinal).SequenceEqual(["EventSlotLocks"])&&tablesBefore.Except(tablesAfter).Count()==0,"（ロック）増える表は EventSlotLocks だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventSlotLocks")==0,"（ロック）既存DBへ行を作らない");
 Check(await Rejects(db,"INSERT INTO EventSlotLocks (SlotId,EventId,UserId,LockedAt,ExpiresAt) VALUES ('s1','missing-event','synthetic-user','x','y')")&&await Rejects(db,"INSERT INTO EventSlotLocks (SlotId,EventId,UserId,LockedAt,ExpiresAt) VALUES ('s1','missing-event','missing-user','x','y')"),"（ロック）存在しないイベント・利用者はFKで拒否");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（ロック）FK・整合性に問題なし");
});
Console.WriteLine(JsonSerializer.Serialize(new{checks,scope="合成メモリDBの互換・保護検証。実DB・実鍵・実認証・PostgreSQLの検証ではない。"},new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
Console.WriteLine(JsonSerializer.Serialize(new{checks,scope="合成メモリDBの互換・保護検証。実DB・実鍵・実認証・PostgreSQLの検証ではない。"},new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
// 通知の何分前（migration AddEventNotificationLeadMinutes）：直前migration（AddServiceNoticeAndDevices）の隔離合成DBを更新し、
// EventPushRules へ列 LeadMinutes（NULL可）が増えるだけで、既存の全表の行（既存のルール行を含む）が変わらず、既存行は NULL（＝サービスの既定）のままであること。
await Run(async db=>{
 const string previous="20261229194502_AddServiceNoticeAndDevices";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==70,"（何分前）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（何分前）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（何分前）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Where(NotNoticeTable).Where(t=>t is not ("UserNotificationKindSettings" or "EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries")).SequenceEqual(tablesBefore),"（何分前）増える表はない（以後のmigrationの表を除く）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('EventPushRules') WHERE name='LeadMinutes' AND \"notnull\"=0 AND type='INTEGER'")==1,"（何分前）EventPushRules に NULL可の整数列 LeadMinutes が増える");
 Check(await Scalar(db,"SELECT COUNT(*) FROM EventPushRules WHERE LeadMinutes IS NOT NULL")==0,"（何分前）既存のルール行は NULL（サービスの既定）のまま");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（何分前）FK・整合性に問題なし");
});
// 承認通知の統合（migration MergeAdminNotificationKinds）：直前migration（AddEventNotificationLeadMinutes）の隔離合成DBに、旧3種類の受け取り方法の行を入れて更新し、
// 旧3種類のどれか1つでもオンの経路が新しい1行（approval-required）でもオンになり、旧行が消え、他の全表（認証表を含む）が変わらないこと。
await Run(async db=>{
 const string previous="20261230044853_AddEventNotificationLeadMinutes";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==71,"（承認通知の統合）更新前は直前migrationまで");
 await SeedIdentity(db);
 foreach(var u in new[]{"u-one","u-all","u-off","u-new","u-two"})await Execute(db,"INSERT INTO AspNetUsers (Id,UserName,NormalizedUserName,Email,NormalizedEmail,EmailConfirmed,SecurityStamp,ConcurrencyStamp,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount,DisplayName,Enabled,IsAdmin,Bootstrap) VALUES ('"+u+"','"+u+"@example.invalid','"+u.ToUpperInvariant()+"@EXAMPLE.INVALID','"+u+"@example.invalid','"+u.ToUpperInvariant()+"@EXAMPLE.INVALID',1,'stamp-"+u+"','concurrency-"+u+"',0,0,0,0,'合成管理者',1,1,0)");
 const string ins="INSERT INTO AdminNotificationPreferences (UserId,Kind,MailEnabled,PushEnabled,Version,ChangedAt) VALUES ";
 await Execute(db,ins+"('u-one','InvitationRequested',1,0,3,1800000100)");                       // 1行だけ（行のない2種類は既定＝Push オン）
 await Execute(db,ins+"('u-all','InvitationRequested',0,0,1,1800000100),('u-all','account-deletion-request',0,0,1,1800000200),('u-all','account-recovery-request',0,0,1,1800000300)"); // 3種類とも全オフ
 await Execute(db,ins+"('u-off','InvitationRequested',0,0,1,1800000100),('u-off','account-deletion-request',0,1,1,1800000200),('u-off','account-recovery-request',1,0,1,1800000300)");
 await Execute(db,ins+"('u-two','account-deletion-request',0,0,1,1800000200),('u-two','account-recovery-request',0,0,1,1800000300)");
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87,"（承認通知の統合）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]||t=="AdminNotificationPreferences"),"（承認通知の統合）受け取り方法の表以外の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Where(NotNoticeTable).Where(t=>t is not ("UserNotificationKindSettings" or "EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries")).SequenceEqual(tablesBefore),"（承認通知の統合）表は増えも減りもしない（データだけの変更）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AdminNotificationPreferences WHERE Kind IN ('InvitationRequested','account-deletion-request','account-recovery-request')")==0,"（承認通知の統合）旧3種類の行は残らない");
 async Task<string> Row(string user)=>string.Join(",",(await Rows(db,"SELECT MailEnabled,PushEnabled,Version,ChangedAt FROM AdminNotificationPreferences WHERE Kind='approval-required' AND UserId='"+user+"'")).Select(r=>string.Join("/",r)));
 Check(await Row("u-one")=="1/1/1/1800000100","（承認通知の統合）1種類だけメールをオンにしていた人：メールもオン。行のない種類は既定（Push）なのでPushもオン");
 Check(await Row("u-all")=="0/0/1/1800000300","（承認通知の統合）3種類とも全オフの人：オフのまま引き継ぐ（実際に使う値は送信側で既定のPushに戻す）");
 Check(await Row("u-off")=="1/1/1/1800000300","（承認通知の統合）種類ごとにオンが分かれていた人：どれか1つでもオンの経路はオン");
 Check(await Row("u-two")=="0/1/1/1800000300","（承認通知の統合）2種類だけ行がある人：行のない種類は既定（Pushオン）として数える");
 Check(await Row("u-new")=="","（承認通知の統合）行を持たない管理者には行を作らない（既定のまま）");
 Check(await Scalar(db,"SELECT COUNT(*) FROM AdminNotificationPreferences")==4,"（承認通知の統合）統合後の行は、行を持っていた4人の1行ずつ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（承認通知の統合）FK・整合性に問題なし");
});
// 通知の種類ごとの設定（migration AddUserNotificationKindSettings）：直前migration（MergeAdminNotificationKinds）の隔離合成DBを更新し、
// 新しい表 UserNotificationKindSettings だけが増え、既存の全表（認証表を含む）の行が変わらず、行は作らないこと。CHECK・主キー・FKを確かめる。
await Run(async db=>{
 const string previous="20261230052355_MergeAdminNotificationKinds";
 db.GetService<IMigrator>().Migrate(previous);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==72,"（種類ごとの設定）更新前は直前migrationまで");
 await SeedIdentity(db);
 var tablesBefore=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 var dataBefore=await TableData(db,tablesBefore);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（種類ごとの設定）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（種類ごとの設定）既存の全表（認証表を含む）の行が一致");
 var tablesAfter=(await Rows(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name")).Select(r=>r[0]).ToArray();
 Check(tablesAfter.Except(tablesBefore).Where(NotNoticeTable).Where(t=>t is not ("EventSlotLocks" or "EventChangeNotices" or "NoticeDeliveries")).SequenceEqual(["UserNotificationKindSettings"])&&tablesBefore.Except(tablesAfter).Count()==0,"（種類ごとの設定）増える表は1表だけ");
 Check(await Scalar(db,"SELECT COUNT(*) FROM UserNotificationKindSettings")==0,"（種類ごとの設定）既存DBへ行を作らない（行なし＝既定）");
 const string ins="INSERT INTO UserNotificationKindSettings (UserId,Kind,MailEnabled,PushEnabled,LeadMinutes,Version,ChangedAt) VALUES ";
 await Execute(db,ins+"('synthetic-user','PartStart',0,1,5,1,10)");
 Check(await Rejects(db,ins+"('synthetic-user','PartStart',1,1,NULL,1,10)")&&await Rejects(db,ins+"('missing-user','PartStart',1,1,NULL,1,10)"),"（種類ごとの設定）同じ本人・種類の重複と存在しない本人のFKを拒否");
 Check(await Rejects(db,ins+"('synthetic-user','A',2,0,NULL,1,10)")&&await Rejects(db,ins+"('synthetic-user','B',0,0,0,1,10)")&&await Rejects(db,ins+"('synthetic-user','C',0,0,1441,1,10)")&&await Rejects(db,ins+"('synthetic-user','D',0,0,NULL,0,10)")&&await Rejects(db,ins+"('synthetic-user','E',0,0,NULL,1,0)"),"（種類ごとの設定）フラグ・何分前・版・時刻のCHECKを拒否");
 await Execute(db,ins+"('synthetic-user','F',1,0,1440,1,10)");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（種類ごとの設定）FK・整合性に問題なし");
});
// 兼務の例外の申請（migration AddCombinedPartRequests）：直前migration（RelaxEventQuestionPublicText）の隔離合成DBを更新し、表 PartExceptionRequests だけが増え、
// 作り直す ApprovalRecords を含む既存の全表の行・索引が変わらず、判断の記録に PartException を書けること。CHECK・確認待ちの一意・FKを確かめる。
await Run(async db=>{
 db.GetService<IMigrator>().Migrate("20261231192407_RelaxEventQuestionPublicText");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==85,"（兼務の例外）更新前は直前migrationまで");
 await SeedIdentity(db);
 const string rec="INSERT INTO ApprovalRecords (Id,Kind,RequestId,EventId,ApplicantId,ReviewerId,Result,RequestedAt,DecidedAt,Summary,ApplicantReason,DecisionReason) VALUES ";
 await Execute(db,rec+"('r1','SelfRelease','q1',NULL,'synthetic-user','synthetic-user','Approved',10,20,'合成の要約','合成の理由',NULL)");
 Check(await Rejects(db,rec+"('r2','PartException','q2',NULL,'synthetic-user','synthetic-user','Approved',10,20,'合成の要約',NULL,NULL)"),"（兼務の例外）更新前は新しい種類を記録できない");
 const string tableSql="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name";
 var tablesBefore=(await Rows(db,tableSql)).Select(r=>r[0]).ToArray();var dataBefore=await TableData(db,tablesBefore);var schemaBefore=await SchemaMap(db);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（兼務の例外）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore);var schemaAfter=await SchemaMap(db);
 Check(tablesBefore.All(t=>dataBefore[t]==dataAfter[t]),"（兼務の例外）既存の全表（認証表・作り直した ApprovalRecords を含む）の行が一致");
 Check((await Rows(db,tableSql)).Select(r=>r[0]).Except(tablesBefore).SequenceEqual(["PartExceptionRequests"])&&schemaBefore.Keys.Where(k=>k!="table:ApprovalRecords").All(k=>schemaAfter.TryGetValue(k,out var x)&&x==schemaBefore[k]),"（兼務の例外）増える表は1表だけ・ApprovalRecords 以外の表と全索引の定義が一致");
 await Execute(db,rec+"('r2','PartException','q2',NULL,'synthetic-user','synthetic-user','Rejected',10,20,'合成の要約',NULL,NULL)");
 Check(await Rejects(db,rec+"('r3','Other','q3',NULL,'synthetic-user','synthetic-user','Approved',10,20,'合成の要約',NULL,NULL)"),"（兼務の例外）判断の記録は PartException だけが増え、不明な種類は拒否");
 const string ins="INSERT INTO PartExceptionRequests (Id,EventId,UserId,SlotId,Reason,Status,CreatedAt,DecidedAt) VALUES ";
 Check(await Rejects(db,ins+"('per-1','missing-event','synthetic-user','s','合成の理由','Pending',10,NULL)"),"（兼務の例外）存在しないイベントのFKを拒否");
 await Execute(db,"PRAGMA foreign_keys=OFF");
 await Execute(db,ins+"('per-1','e','synthetic-user','s','合成の理由','Pending',10,NULL)");
 Check(await Rejects(db,ins+"('per-2','e','synthetic-user','s','合成の理由','Pending',11,NULL)"),"（兼務の例外）同じ本人・枠の確認待ちは1件だけ");
 await Execute(db,ins+"('per-3','e','synthetic-user','s','','Cancelled',11,12)");
 Check(await Rejects(db,ins+"('per-4','e','synthetic-user','t','短い','Pending',10,NULL)")&&await Rejects(db,ins+"('per-5','e','synthetic-user','t','合成の理由','Approved',10,12)")&&await Rejects(db,ins+"('per-6','e','synthetic-user','t','合成の理由','Other',10,NULL)")&&await Rejects(db,ins+"('per-7','e','synthetic-user','','合成の理由','Pending',10,NULL)"),"（兼務の例外）理由・状態・枠のCHECKを拒否");
 await Execute(db,"DELETE FROM PartExceptionRequests");await Execute(db,"PRAGMA foreign_keys=ON");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（兼務の例外）FK・整合性に問題なし");
});

// 募集終了後の表示（migration AddEventViewAfterRecruitment）：直前migration（AddCombinedPartRequests）の隔離合成DBを更新し、SessionEvents へ列 ViewAfterRecruitment（INTEGER NOT NULL・既定0）だけが増え、
// 既存のイベントの行は0（維持）になり、ほかの全表の行・全索引の定義が変わらないことを確かめる。
await Run(async db=>{
 db.GetService<IMigrator>().Migrate("20261231193406_AddCombinedPartRequests");
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==86,"（募集終了後の表示）更新前は直前migrationまで");
 await SeedIdentity(db);
 await Execute(db,"INSERT INTO SessionEvents (Id,Title,Description,DescriptionFormat,Location,LocationUrl,ScheduledDate,AnnouncementMessage,DefaultPrepSeconds,RoundStarts,ClockFormat,DurationFormat,SongIcon,PhaseKind,ManualPhaseOverride,ImportHistoryKnown,HasEverRegistrationPhase,Icon,CreatedAt,RowVersion) VALUES ('ev1','合成','','text','','', '2031-01-01T00:00:00.000Z','',600,1,'seconds','units','🎵','Hidden',0,1,0,'','2026-01-01T00:00:00.000Z',1)");
 const string tableSql="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsLock','__EFMigrationsHistory') ORDER BY name";
 var tablesBefore=(await Rows(db,tableSql)).Select(r=>r[0]).ToArray();var dataBefore=await TableData(db,tablesBefore.Where(t=>t!="SessionEvents").ToArray());var schemaBefore=await SchemaMap(db);
 await SqliteStorageInitializer.InitializeAsync(db);
 Check((await db.Database.GetAppliedMigrationsAsync()).Count()==87&&(await db.Database.GetPendingMigrationsAsync()).Count()==0,"（募集終了後の表示）直前から最新へ更新");
 var dataAfter=await TableData(db,tablesBefore.Where(t=>t!="SessionEvents").ToArray());var schemaAfter=await SchemaMap(db);
 Check(tablesBefore.Where(t=>t!="SessionEvents").All(t=>dataBefore[t]==dataAfter[t])&&(await Rows(db,tableSql)).Select(r=>r[0]).SequenceEqual(tablesBefore),"（募集終了後の表示）表は増えず、SessionEvents 以外の全表（認証表を含む）の行が一致");
 Check(schemaBefore.Keys.Where(k=>k!="table:SessionEvents").All(k=>schemaAfter.TryGetValue(k,out var x)&&x==schemaBefore[k]),"（募集終了後の表示）SessionEvents 以外の全表・全索引の定義が一致");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_table_info('SessionEvents') WHERE name='ViewAfterRecruitment' AND type='INTEGER' AND \"notnull\"=1 AND dflt_value='0'")==1,"（募集終了後の表示）列は INTEGER NOT NULL・既定0");
 Check(await Scalar(db,"SELECT ViewAfterRecruitment FROM SessionEvents WHERE Id='ev1'")==0,"（募集終了後の表示）既存のイベントは0（直前のフェーズを維持）");
 await Execute(db,"UPDATE SessionEvents SET ViewAfterRecruitment=1 WHERE Id='ev1'");
 Check(await Scalar(db,"SELECT ViewAfterRecruitment FROM SessionEvents WHERE Id='ev1'")==1,"（募集終了後の表示）1を書ける");
 Check(await Scalar(db,"SELECT COUNT(*) FROM pragma_foreign_key_check")==0&&await Scalar(db,"SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check<>'ok'")==0,"（募集終了後の表示）FK・整合性に問題なし");
});
