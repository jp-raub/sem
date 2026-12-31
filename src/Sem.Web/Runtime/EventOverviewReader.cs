using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Core;
namespace Sem.Web.Runtime;
public sealed record OverviewTheme(string Id,string Name);
public sealed record EventOverviewView(string ActorId,string EventId,string Title,string ScheduledDate,string? OpensAt,string Location,string LocationUrl,string Icon,int? Capacity,int ParticipantCount,string Description,string DescriptionFormat,string DescriptionHtml,string AnnouncementMessage,bool HasHeader,string? Color,string? Mode,OverviewTheme[] Choices,long Version,long ThemeVersion,bool SelfReleaseAllowed,bool WaitlistEnabled,string? WaitlistDeadline);
public sealed record EventOverviewResult(string State,EventOverviewView? View=null);
public static class EventOverviewReader {
 public static async Task<EventOverviewResult> ReadAsync(ApplicationDbContext db,ClaimsPrincipal principal,IdentityOptions identity,string id,DateTimeOffset now,CancellationToken ct=default){
  await db.Database.OpenConnectionAsync(ct);
  try{using var snapshot=((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred:true);await using var tx=await db.Database.UseTransactionAsync(snapshot,ct);
   if(!await AuthenticationSession.ValidAsync(db,principal,identity,ct))return new("unauthorized");
   var actor=AuthenticationSession.SingleClaim(principal,identity.ClaimsIdentity.UserIdClaimType)!;
   var admin=await db.Users.AsNoTracking().Where(u=>u.Id==actor).Select(u=>u.IsAdmin).SingleAsync(ct);
   var e=await db.SessionEvents.AsNoTracking().Where(e=>e.Id==id).Include(e=>e.Phases).Include(e=>e.Admins).SingleOrDefaultAsync(ct);
   // 公開イベントでも原文を一般閲覧者へ渡さない。担当権限は現DBだけを正とする。
   if(e is null||!admin&&!e.Admins.Any(a=>a.UserId==actor)||EventListReader.Effective(e,now) is null)return new("not-found");
   if(EventListReader.Instant(e.ScheduledDate) is null||e.OpensAt is not null&&(EventListReader.Instant(e.OpensAt) is not{} opening||opening>EventListReader.Instant(e.ScheduledDate))||e.Capacity is <0||e.DescriptionFormat is not("text" or "markdown" or "html")||e.Description.Length>1048576||e.Title.Length>4096||e.Location.Length>8192||e.LocationUrl.Length>8192||e.Icon.Length>256||e.AnnouncementMessage.Length>65536)return new("invalid");
   var theme=await db.EventThemePreferences.AsNoTracking().Where(t=>t.EventId==id).Select(t=>new{t.ThemeId,t.Mode,t.RowVersion}).SingleOrDefaultAsync(ct);
   var choices=await db.ThemeCatalogEntries.AsNoTracking().OrderBy(t=>t.Id).Select(t=>new OverviewTheme(t.Id,t.Name)).Take(1025).ToArrayAsync(ct);
   if(theme?.Mode is not(null or 0 or 1 or 2)||choices.Length>1024||choices.Any(t=>string.IsNullOrWhiteSpace(t.Id)||t.Id.Length>128||string.IsNullOrWhiteSpace(t.Name)||t.Name.Length>256)||theme?.ThemeId is{} chosen&&choices.All(t=>t.Id!=chosen))return new("invalid");
   var participantCount=await db.SongParts.AsNoTracking().Where(p=>p.EventId==id&&p.AssignedUserId!=null&&db.Songs.Any(s=>s.Id==p.SongId&&s.EventId==id&&s.DeletedAt==null)&&db.EventPartDefinitions.Any(d=>d.Id==p.PartDefinitionId&&d.EventId==id&&d.DeletedAt==null)).Select(p=>p.AssignedUserId!).Union(db.EventSpectators.AsNoTracking().Where(p=>p.EventId==id).Select(p=>p.UserId)).CountAsync(ct);
   var view=new EventOverviewView(actor,id,e.Title,EventListReader.Instant(e.ScheduledDate)!.Value.ToUniversalTime().ToString("O"),e.OpensAt is null?null:EventListReader.Instant(e.OpensAt)!.Value.ToUniversalTime().ToString("O"),e.Location,e.LocationUrl,e.Icon,e.Capacity,participantCount,e.Description,e.DescriptionFormat,EventDescription.Render(e.Description,e.DescriptionFormat),e.AnnouncementMessage,await db.EventHeaderImages.AsNoTracking().AnyAsync(h=>h.EventId==id,ct),theme?.ThemeId,theme?.Mode is null?null:theme.Mode==0?"system":theme.Mode==1?"light":"dark",choices.OrderBy(t=>Array.IndexOf(new[]{"green","blue","purple","amber","rose","teal","slate","navy","coral","mono"},t.Id) is var rank&&rank>=0?rank:10).ThenBy(t=>t.Id,StringComparer.Ordinal).ToArray(),e.RowVersion,theme?.RowVersion??0,e.SelfReleaseAllowed,e.WaitlistEnabled,e.WaitlistDeadline is null?null:EventListReader.Instant(e.WaitlistDeadline)?.ToUniversalTime().ToString("O"));
   await snapshot.CommitAsync(ct);return new("ok",view);
  }finally{await db.Database.CloseConnectionAsync();}
 }
}
public static class EventOverviewEndpoints {
 public static void MapSemEventOverview(this WebApplication app){
 // 担当管理者（または全体管理者）による概要の保存（WP09 PR②）。実認証モードだけに登録される。
 app.MapSemEventOverviewEdit();
 // 担当管理者（または全体管理者）によるヘッダー画像の保存・削除。実認証モードだけに登録される。
 app.MapSemEventHeaderImage();
 // 担当管理者（または全体管理者）による、本人による登録の取り消しの許可設定（イベントごと。既定は許可しない）。実認証モードだけに登録される。
 app.MapSemEventSelfReleaseSetting();
 app.MapSemEventWaitlistSetting();
 // 担当管理者（または全体管理者）によるフェーズ管理（WP10 PR①）。実認証モードだけに登録される。
 app.MapSemEventPhases();
 // 担当管理者（または全体管理者）によるタイムテーブル編集（WP12 PR①）。実認証モードだけに登録される。
 app.MapSemEventTimetable();
 // 担当管理者（または全体管理者）によるイベント設問の管理（WP13 PR①）。実認証モードだけに登録される。
 app.MapSemEventQuestions();
 // チェックイン項目（受付時の確認・対応事項）の編集・既定値・本人の確認。実認証モードだけに登録される。
 app.MapSemCheckinItems();
 // 担当管理者（または全体管理者）によるイベント設問の回答一覧の閲覧（管理者のみ。閲覧を監査へ残す）。実認証モードだけに登録される。
 app.MapSemEventAnswerList();
 // 担当管理者（または全体管理者）による担当管理者の割当（WP14 PR①）。実認証モードだけに登録される。
 app.MapSemEventAdminAssign();
 // 担当管理者（または全体管理者）による代理登録の対象者の検索・現状読取（代理登録 PR②。読み取りのみ）。実認証モードだけに登録される。
 app.MapSemProxySubject();
 // 担当管理者（または全体管理者）による代理登録（代理登録 PR③）。本人へのメール通知を必ず積む。実認証モードだけに登録される。
 app.MapSemProxyRegistration();
 app.MapSemProxySpectator();
 // 担当管理者（または全体管理者）による代理の回答更新（代理登録 PR④）。本人へのメール通知を必ず積む。実認証モードだけに登録される。
 app.MapSemProxyAnswers();
 // 担当管理者（または全体管理者）による演奏枠の解除・観覧申込みの削除（WP16 PR③）。実認証モードだけに登録される。
 app.MapSemEventRelease();
 // 担当管理者（または全体管理者）によるイベント監査ログの閲覧（WP14 PR③。読取専用）。実認証モードだけに登録される。
 app.MapSemEventAudit();
 app.MapSemGlobalAudit();
 app.MapSemApprovalHistory();
 app.MapGet("/api/ui/events/{id}/overview/editor",async(HttpContext c,ApplicationDbContext db,Microsoft.Extensions.Options.IOptions<IdentityOptions> i,TimeProvider t,string id)=>{
  if(id.Length is <1 or >128||c.Request.QueryString.HasValue||c.Request.ContentLength is >0||c.Request.Headers.ContainsKey("Transfer-Encoding"))return Results.BadRequest();
  var r=await EventOverviewReader.ReadAsync(db,c.User,i.Value,id,t.GetUtcNow(),c.RequestAborted);
  return r.State switch{"unauthorized"=>Results.Unauthorized(),"not-found"=>Results.NotFound(),"invalid"=>Results.Problem(statusCode:422,title:"保存済み概要を表示できません。管理者へ確認してください。"),_=>Results.Json(r.View)};
 }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
 }
}
