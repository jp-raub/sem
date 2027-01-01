using System.ComponentModel.DataAnnotations;
using System.Buffers.Binary;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
public sealed record PublicDefinition(string Id,string Name,string Category);
/// <summary><c>Locked</c>＝他の人が仮申し込み（5分のロック）で手続き中。自分のロックは含めない（自分の分は <see cref="EntryLockView"/>）。</summary>
public sealed record PublicSlot(string Id,string SongId,string DefinitionId,string? DisplayName,bool IsOwn,string? UserId,bool Locked=false);
/// <summary>本人の仮申し込み。<c>ExpiresAt</c> と <c>ServerNow</c> はサーバーの時刻（画面の残り時間は両者の差で計算する）。</summary>
public sealed record EntryLockView(string[] SlotIds,string ExpiresAt,string ServerNow);
public sealed record PublicSongEntry(string Title,string[] Parts);
public sealed record PublicParticipant(string Id,string DisplayName,bool Spectator,PublicSongEntry[] Songs);
public sealed record PublicComment(string Id,string DisplayName,string Body,string? CreatedAt,bool IsOwn);
public sealed record EventDetailView(string Id,string SiteName,string Title,string Icon,string Location,string? LocationUrl,string ScheduledDate,string? OpensAt,
 string DescriptionHtml,string AnnouncementMessage,string PhaseKind,string PhaseName,int MaxPicks,bool CanManage,int? Capacity,
 bool RoundStarts,string ClockFormat,string DurationFormat,int DefaultPrepSeconds,string? PlannedEndAt,CalculatedTimetable Timetable,
 PublicDefinition[] Definitions,PublicSlot[] Slots,PublicParticipant[] Participants,PublicComment[] Comments,int OwnPhaseSongs,bool HasHeader,AnswerSummary[] PublicAnswers,bool CanComment,string PhaseId,string SelfState,EntryQuestion[] EntryQuestions,Dictionary<string,string> OwnAnswers,ManagedSpectator[]? ManagedSpectators=null,ProxyChange[]? ProxyChanges=null,bool SelfReleaseAllowed=false,WaitlistView? Waitlist=null,EntryLockView? EntryLock=null);
/// <summary>観覧のキャンセル待ちの状態。<c>Position</c> は本人の順番（1始まり。並んでいなければ null）。<c>Waiters</c>（待ちの人の表示名と申込み日時、先着順）と <c>Count</c> は管理者だけ。<c>Deadline</c> は実効の期限（UTC）。</summary>
public sealed record WaitlistView(bool Enabled,bool Open,string? Deadline,bool Custom,int? Position,int? Count,WaitingPerson[]? Waiters);
public sealed record WaitingPerson(string UserId,string DisplayName,string RegisteredAt);
/// <summary>本人だけに返す「管理者が代わりに変更した」表示（種別・日時・変更者の表示名）。理由・回答値・変更者のIDは含めない。</summary>
public sealed record ProxyChange(string Kind,string At,string? ByName);
/// <summary>管理者だけに返す観覧申込みの一覧（解除の対象。名前・メールは含めない。名前は名簿の同じIDから引く）。</summary>
public sealed record ManagedSpectator(string UserId,string RegisteredAt);
public sealed record EventDetailResult(string State,EventDetailView? View=null,byte[]? Image=null);
public static class EventDetailReader
{
 // 入力入口の参照ヒント。将来の投稿保存でも現権限と期限をトランザクション内で再確認する。
 public static bool CommentOpen(bool manage,DateTimeOffset scheduled,DateTimeOffset now)=>manage||now.ToOffset(TimeSpan.FromHours(9)).Date<=scheduled.ToOffset(TimeSpan.FromHours(9)).Date;
 // 保存済みのイベント列を表示・登録に使えるかの判定。詳細の読取と演奏登録（EventEntryService）で同じ基準を使う。
 public static bool StoredEventValid(SessionEvent e)=>!(e.Description.Length>1048576||e.DefaultPrepSeconds<0||e.Capacity is <0||e.ClockFormat is not("seconds" or "minutes")||e.DurationFormat is not("units" or "colon")||
      e.OpensAt is not null&&(EventListReader.Instant(e.OpensAt) is not{} opening||opening>EventListReader.Instant(e.ScheduledDate))||
      e.PlannedEndAt is not null&&(EventListReader.Instant(e.PlannedEndAt) is not{} end||end<EventListReader.Instant(e.ScheduledDate)));
 // 観覧申込みの一覧（申込み日時の古い順・同時刻はID順）。管理者（全体または担当）のときだけ呼ぶ。
 static async Task<ManagedSpectator[]> ManagedSpectatorsAsync(ApplicationDbContext db,string id,CancellationToken ct){
  var rows=await db.EventSpectators.AsNoTracking().Where(x=>x.EventId==id).Select(x=>new{x.UserId,x.RegisteredAt}).ToArrayAsync(ct);
  return rows.OrderBy(x=>EventListReader.Instant(x.RegisteredAt)).ThenBy(x=>x.UserId,StringComparer.Ordinal)
   .Select(x=>new ManagedSpectator(x.UserId,EventListReader.Instant(x.RegisteredAt)?.ToUniversalTime().ToString("O")??x.RegisteredAt)).ToArray();
 }
 // キャンセル待ちの状態（本人の順番。管理者には待ちの人の一覧）。
 static async Task<WaitlistView> WaitlistAsync(ApplicationDbContext db,SessionEvent e,string userId,bool manage,DateTimeOffset now,CancellationToken ct){
  var waits=await db.EventSpectatorWaits.AsNoTracking().Where(x=>x.EventId==e.Id).OrderBy(x=>x.Sequence).Select(x=>new{x.UserId,x.RegisteredAt}).ToArrayAsync(ct);
  var own=Array.FindIndex(waits,x=>x.UserId==userId);
  WaitingPerson[]? waiters=null;
  if(manage){var ids=waits.Select(x=>x.UserId).ToArray();var nm=await db.Users.AsNoTracking().Where(u=>ids.Contains(u.Id)).Select(u=>new{u.Id,u.DisplayName}).ToDictionaryAsync(u=>u.Id,u=>u.DisplayName,ct);
   waiters=waits.Select(x=>new WaitingPerson(x.UserId,nm.GetValueOrDefault(x.UserId,"不明"),EventListReader.Instant(x.RegisteredAt)?.ToUniversalTime().ToString("O")??x.RegisteredAt)).ToArray();}
  return new(e.WaitlistEnabled,EventWaitlistService.Open(e,now),EventWaitlistService.Deadline(e.ScheduledDate,e.WaitlistDeadline)?.ToUniversalTime().ToString("O"),e.WaitlistDeadline is not null,own<0?null:own+1,manage?waits.Length:null,waiters);
 }
 // 本人が対象で操作者が別人（管理者の代理）の確定済み操作を新しい順に最大3件（種別 register／answers／release）。同じ詳細読取のsnapshot内で引くだけで、追加の要求・保存・既読管理はない。
 // 理由・回答値・操作者のIDは選ばない。値が1つも変わらなかった代理の回答更新は本人の状態に影響がないので除く。
 public const int ProxyChangeMax=3;
 public static async Task<ProxyChange[]> ProxyChangesAsync(ApplicationDbContext db,string eventId,string userId,CancellationToken ct){
  var rows=await db.RegistrationOperations.AsNoTracking().Where(o=>o.EventId==eventId&&o.SubjectId==userId&&o.ActorId!=userId&&(o.Kind=="Register"||o.Kind=="Answers"||o.Kind=="Release"||o.Kind=="RemoveSpectator"))
   .OrderByDescending(o=>o.At).ThenBy(o=>o.Id).Take(50).Select(o=>new{o.Id,o.Kind,o.At,o.ActorId,o.ResultJson,Name=db.Users.Where(u=>u.Id==o.ActorId).Select(u=>u.DisplayName).FirstOrDefault()}).ToArrayAsync(ct);
  bool Changed(string json){try{using var d=System.Text.Json.JsonDocument.Parse(json);return d.RootElement.ValueKind!=System.Text.Json.JsonValueKind.Object||!d.RootElement.TryGetProperty("changed",out var n)||!n.TryGetInt32(out var count)||count>0;}catch(System.Text.Json.JsonException){return true;}}
  return rows.Where(o=>o.Kind!="Answers"||Changed(o.ResultJson)).Select(o=>{var at=EventListReader.Instant(o.At)?.ToUniversalTime().ToString("O")??o.At;
    // 代理の登録・回答は操作者の表示名を出す（代理操作の設計どおり。通知メールも同じ）。解除は名前を出さない（QRL1＝A。解除メール・監査と同じ）。本人の取り消し申請を管理者が承認した記録（キーが slf:）は「取り消しが承認された」として区別する。
    if(o.Kind=="Register")return new ProxyChange("register",at,AuditDetailText.Name(o.Name??"管理者"));
    if(o.Kind=="Answers")return new ProxyChange("answers",at,AuditDetailText.Name(o.Name??"管理者"));
    if(o.Id.StartsWith("slf:",StringComparison.Ordinal))return new ProxyChange("selfRelease",at,null);
    return new ProxyChange(o.Kind=="RemoveSpectator"?"removeSpectator":"release",at,null);})
   .Distinct().Take(ProxyChangeMax).ToArray();
 }
 // 概要／名簿／画像のどの入口でも、失効・現権限・実効フェーズを同一snapshot内で再確認する。
 public static async Task<EventDetailResult> ReadAsync(ApplicationDbContext db,ClaimsPrincipal principal,IdentityOptions identity,string id,DateTimeOffset now,bool image=false,CancellationToken ct=default) {
  await db.Database.OpenConnectionAsync(ct);
  try {
   using var snapshot=((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred:true);
   await using var transaction=await db.Database.UseTransactionAsync(snapshot,ct);
   if(!await AuthenticationSession.ValidAsync(db,principal,identity,ct))return new("unauthorized");
   var userId=AuthenticationSession.SingleClaim(principal,identity.ClaimsIdentity.UserIdClaimType)!;
   var admin=await db.Users.AsNoTracking().Where(u=>u.Id==userId).Select(u=>u.IsAdmin).SingleAsync(ct);
   var e=await db.SessionEvents.AsNoTracking().Include(x=>x.Phases).Include(x=>x.Admins).SingleOrDefaultAsync(x=>x.Id==id,ct);
   var phase=e is null?null:EventListReader.Effective(e,now);var manage=e is not null&&(admin||e.Admins.Any(x=>x.UserId==userId));
   if(e is null||phase is null||EventListReader.Instant(e.ScheduledDate) is null||phase.Kind=="Hidden"&&!manage)return new("not-found");
   if(image){var stored=await db.EventHeaderImages.AsNoTracking().Where(x=>x.EventId==id).Select(x=>new{x.Data,x.Width,x.Height}).SingleOrDefaultAsync(ct);
    if(stored is null)return new("not-found");
    // 保存済みの正規化PNGだけを配信する。アップロード／変換はこの段階に含めない。
    var bytes=stored.Data;
    if(bytes.Length is <24 or >1048576||!bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})||!bytes.AsSpan(12,4).SequenceEqual("IHDR"u8)||stored.Width is <1 or >1600||stored.Height is <1 or >1600||BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16,4))!=stored.Width||BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20,4))!=stored.Height)return new("invalid");
    await snapshot.CommitAsync(ct);return new("ok",Image:bytes);
   }
   if(!StoredEventValid(e))return new("invalid");
   var songs=await db.Songs.AsNoTracking().Where(x=>x.EventId==id&&x.DeletedAt==null).ToArrayAsync(ct);
   var parts=await db.TimeParts.AsNoTracking().Where(x=>x.EventId==id&&x.DeletedAt==null).ToArrayAsync(ct);
   if(parts.Count(x=>x.Kind=="Song")!=songs.Length||parts.Where(x=>x.Kind=="Song").Select(x=>x.SongId).Distinct().Count()!=songs.Length)return new("invalid");
   CalculatedTimetable timetable;try{timetable=TimetableCalculator.Calculate(e,parts,songs);}catch(ValidationException){return new("invalid");}
   var definitions=await db.EventPartDefinitions.AsNoTracking().Where(x=>x.EventId==id&&x.DeletedAt==null).OrderBy(x=>x.SortOrder).ThenBy(x=>x.Id).Select(x=>new PublicDefinition(x.Id,x.Name,x.Category)).ToArrayAsync(ct);
   var definitionIds=definitions.Select(x=>x.Id).ToArray();var songIds=songs.Select(x=>x.Id).ToArray();
   var slots=await db.SongParts.AsNoTracking().Where(x=>x.EventId==id&&songIds.Contains(x.SongId)&&definitionIds.Contains(x.PartDefinitionId)).OrderBy(x=>x.Id).Select(x=>new{x.Id,x.SongId,x.PartDefinitionId,x.AssignedUserId,x.PhaseId}).ToArrayAsync(ct);
   var lockStamp=ProfileQrService.Format(now);
   var activeLocks=await db.EventSlotLocks.AsNoTracking().Where(x=>x.EventId==id&&x.ExpiresAt.CompareTo(lockStamp)>0).Select(x=>new{x.SlotId,x.UserId,x.ExpiresAt}).ToArrayAsync(ct);
   var ownLocks=activeLocks.Where(x=>x.UserId==userId).ToArray();
   var spectators=await db.EventSpectators.AsNoTracking().Where(x=>x.EventId==id).Select(x=>x.UserId).ToArrayAsync(ct);
   var comments=await db.EventComments.AsNoTracking().Where(x=>x.EventId==id).Select(x=>new{x.Id,x.UserId,x.Body,x.CreatedAt}).ToArrayAsync(ct);
   var people=slots.Where(x=>x.AssignedUserId!=null).Select(x=>x.AssignedUserId!).Concat(spectators).Distinct().ToArray();
   var names=await db.Users.AsNoTracking().Where(x=>people.Contains(x.Id)||comments.Select(c=>c.UserId).Contains(x.Id)).Select(x=>new{x.Id,x.DisplayName}).ToDictionaryAsync(x=>x.Id,x=>x.DisplayName,ct);
   string Name(string person)=>names.GetValueOrDefault(person,"不明");
   var roster=people.Select(person=>{var assigned=slots.Where(x=>x.AssignedUserId==person).ToArray();return new PublicParticipant(person,Name(person),assigned.Length==0,
    timetable.Rows.Where(x=>x.SongId!=null&&assigned.Any(a=>a.SongId==x.SongId)).Select(row=>new PublicSongEntry(row.Title,definitions.SelectMany(d=>assigned.Where(a=>a.SongId==row.SongId&&a.PartDefinitionId==d.Id).Select(_=>d.Name)).ToArray())).ToArray());}).OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   string? Utc(string? text)=>text is null?null:EventListReader.Instant(text)?.ToUniversalTime().ToString("O");
   var site=await db.ServiceSettings.AsNoTracking().Where(x=>x.Id==1).Select(x=>x.Name).SingleOrDefaultAsync(ct)??await db.SiteStates.AsNoTracking().Where(x=>x.Id==1).Select(x=>x.Name).SingleOrDefaultAsync(ct)??"SESSION ROOM";
   if(await EventEntryQuestions.ReadAsync(db,id,userId,ct) is not{} entry)return new("invalid");
   var result=new EventDetailView(e.Id,site,e.Title,e.Icon,e.Location,EventLocationLink.IsSafe(e.LocationUrl)?e.LocationUrl:null,Utc(e.ScheduledDate)!,Utc(e.OpensAt),EventDescription.Render(e.Description,e.DescriptionFormat),e.AnnouncementMessage,
    phase.Kind,phase.Kind=="Hidden"?"非公開":phase.Kind=="View"?"閲覧":phase.Name,phase.MaxPicks,manage,e.Capacity,e.RoundStarts,e.ClockFormat,e.DurationFormat,e.DefaultPrepSeconds,Utc(e.PlannedEndAt),timetable,definitions.Where(d=>slots.Any(s=>s.PartDefinitionId==d.Id)).ToArray(),
    slots.Select(x=>new PublicSlot(x.Id,x.SongId,x.PartDefinitionId,x.AssignedUserId is{} person?Name(person):null,x.AssignedUserId==userId,x.AssignedUserId,x.AssignedUserId is null&&activeLocks.Any(l=>l.SlotId==x.Id&&l.UserId!=userId))).ToArray(),roster,
    comments.OrderByDescending(x=>EventListReader.Instant(x.CreatedAt)).ThenBy(x=>x.Id,StringComparer.Ordinal).Select(x=>new PublicComment(x.Id,Name(x.UserId),x.Body,Utc(x.CreatedAt),x.UserId==userId)).ToArray(),
    slots.Where(x=>x.AssignedUserId==userId&&x.PhaseId==phase.Id).Select(x=>x.SongId).Distinct().Count(),await db.EventHeaderImages.AsNoTracking().AnyAsync(x=>x.EventId==id,ct),await PublicAnswerProjection.ReadAsync(db,id,ct),CommentOpen(manage,EventListReader.Instant(e.ScheduledDate)!.Value,now),
    phase.Id,slots.Any(x=>x.AssignedUserId==userId)?"performer":spectators.Contains(userId)?"spectator":"none",entry.Questions,entry.Own,manage?await ManagedSpectatorsAsync(db,id,ct):null,await ProxyChangesAsync(db,id,userId,ct),e.SelfReleaseAllowed,await WaitlistAsync(db,e,userId,manage,now,ct),ownLocks.Length==0?null:new EntryLockView(ownLocks.Select(x=>x.SlotId).Order(StringComparer.Ordinal).ToArray(),ownLocks.Min(x=>x.ExpiresAt)!,lockStamp));
   await snapshot.CommitAsync(ct);return new("ok",result);
  }finally{await db.Database.CloseConnectionAsync();}
 }
}
