using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
public sealed record MessageItem(string Id,string Title,string? CreatedAt,bool IsRead);
public sealed record MessageBox(string ActorId,string SiteName,int Page,bool HasMore,MessageItem[] Messages);
public sealed record UnreadMessages(string ActorId,int Count);
/// <summary>Confirm＝確認方法（none／view／button）。ConfirmedAt＝確認済みの時刻（未確認・要確認でないときは null）。</summary>
public sealed record MessageBody(string ActorId,string Id,string Title,string Body,string? CreatedAt,bool IsRead,string Confirm,string? ConfirmedAt,NoticeQuestionItem[] Questions,Dictionary<string,string> Answers);
public sealed record MessageResult(string State,object? View=null);
// 一覧の生SQLの取得結果（列名＝プロパティ名）。本文・宛先は含めない。
sealed record MessageRaw(string Id,string Title,long Created,bool IsRead);
public static class MessageReader {
 static string? Stamp(long n)=>n==0?null:DateTimeOffset.FromUnixTimeSeconds(n).ToString("O");
 public static async Task<MessageResult> ReadAsync(ApplicationDbContext db,ClaimsPrincipal principal,IdentityOptions identity,int page=0,string? id=null,bool unread=false,CancellationToken ct=default){
  if(page<0||page>int.MaxValue/100)return new("invalid-request");await db.Database.OpenConnectionAsync(ct);
  try{using var snapshot=((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred:true);await using var tx=await db.Database.UseTransactionAsync(snapshot,ct);
   if(!await AuthenticationSession.ValidAsync(db,principal,identity,ct))return new("unauthorized");
   var actor=AuthenticationSession.SingleClaim(principal,identity.ClaimsIdentity.UserIdClaimType)!;var mine=db.Messages.AsNoTracking().Where(m=>m.UserId==actor);object view;
   if(unread)view=new UnreadMessages(actor,await mine.CountAsync(m=>m.ReadAt==null,ct));
   else if(id is not null){var m=await mine.Where(m=>m.Id==id).Select(m=>new{m.Id,m.Title,m.Body,m.Created,IsRead=m.ReadAt!=null}).SingleOrDefaultAsync(ct);if(m is null)return new("not-found");if(m.Title.Length>2000||m.Body.Length>65536)return new("invalid");var cf=await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r=>r.Id==m.Id&&r.UserId==actor).Join(db.Set<ManualNotificationOperation>().AsNoTracking(),r=>r.OperationId,o=>o.Id,(r,o)=>new{o.ConfirmMode,r.ConfirmedAt}).SingleOrDefaultAsync(ct);var qa=await NoticeQuestionService.ForMessageAsync(db,m.Id,actor,ct);view=new MessageBody(actor,m.Id,m.Title,m.Body,Stamp(m.Created),m.IsRead,ManualNotificationRules.ConfirmWire(cf?.ConfirmMode??ManualNotificationRules.ConfirmNone),cf?.ConfirmedAt is long t?Stamp(t):null,qa.Questions,qa.Answers);}
   else{
    // 並びは「Created の降順→rowid の降順」（同じ秒なら後に書かれた行が先）。Created は秒精度で Id はランダムのため、Id では同一秒の行がページ境界で重複・欠落しうる。
    // LINQ では rowid を並べ替えに使えないため生SQL（値はすべて補間文字列のパラメーター。LIKE・文字列連結は使わない。本文は選ばない。保存モデル・migrationは変えない）。将来のプロバイダー切替ではここを挿入順の列へ置き換える。
    var skip=checked(page*100);const int take=101;
    var rows=await db.Database.SqlQuery<MessageRaw>($"""
     SELECT m."Id" AS "Id", m."Title" AS "Title", m."Created" AS "Created", (m."ReadAt" IS NOT NULL) AS "IsRead"
     FROM "Messages" AS m
     WHERE m."UserId" = {actor}
     ORDER BY m."Created" DESC, m.rowid DESC
     LIMIT {take} OFFSET {skip}
     """).ToArrayAsync(ct);if(rows.Any(m=>m.Id.Length>128||m.Title.Length>2000))return new("invalid");var site=await db.ServiceSettings.AsNoTracking().Where(s=>s.Id==1).Select(s=>s.Name).SingleOrDefaultAsync(ct)??await db.SiteStates.AsNoTracking().Where(s=>s.Id==1).Select(s=>s.Name).SingleOrDefaultAsync(ct)??"SESSION ROOM";view=new MessageBox(actor,site,page,rows.Length>100,rows.Take(100).Select(m=>new MessageItem(m.Id,m.Title,Stamp(m.Created),m.IsRead)).ToArray());}
   await snapshot.CommitAsync(ct);return new("ok",view);
  }catch(ArgumentOutOfRangeException){return new("invalid");}finally{await db.Database.CloseConnectionAsync();}
 }
}
public static class MessageEndpoints {
 public static void MapSemMessages(this WebApplication app){
  app.MapGet("/api/ui/messages",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i)=>Read(c,db,i)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
  app.MapGet("/api/ui/messages/unread",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i)=>Read(c,db,i,unread:true)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
  app.MapGet("/api/ui/messages/page/{page:int}",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i,int page)=>Read(c,db,i,page)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
  app.MapGet("/api/ui/messages/{id}",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i,string id)=>Read(c,db,i,id:id)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
 app.MapSemMessageReadEdit();
 app.MapSemNoticeQuestions();
 app.MapSemMessageDelete();
 }
 static async Task<IResult> Read(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i,int page=0,string? id=null,bool unread=false){
  if(c.Request.QueryString.HasValue||c.Request.ContentLength is >0||c.Request.Headers.ContainsKey("Transfer-Encoding")||id is not null&&id.Length is <1 or >128)return Results.BadRequest();
  var r=await MessageReader.ReadAsync(db,c.User,i.Value,page,id,unread,c.RequestAborted);return r.State switch{"unauthorized"=>Results.Unauthorized(),"not-found"=>Results.NotFound(),"invalid-request"=>Results.BadRequest(),"invalid"=>Results.Problem(statusCode:422,title:"保存済みメッセージを表示できません。管理者へ確認してください。"),_=>Results.Json(r.View)};
 }
}
