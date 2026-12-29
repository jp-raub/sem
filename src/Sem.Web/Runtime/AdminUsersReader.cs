using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
// サービス管理 #/admin/users のアカウント表（閲覧専用）。全体管理者だけが読める最小投影で、DBを変更しない。
// メール・SecurityStamp・パスキーの鍵情報・トークン・理由は返さない。このファイルは検査用の合成認証ホスト（tests/Sem.Authentication.Fixture）も
// 同じソースをそのままコンパイルして使う（製品の読み取り処理を実HTTPSの検査で通すため。ルート登録とレート制限は AdminUsersEndpoints.cs に分けている）。
public sealed record AdminUserRecovery(string OperationId,string Mode,string Status,string? ExpiresAt,bool EmailConfirmed);
// RegisteredAt：登録完了の監査（招待からの登録＝JoinCompleted／初期管理者＝PrivilegedSetupCompleted。操作者は本人）のうち最も古い時刻。監査が無い人（記録を始める前の人）はnull＝「不明」（作成日時などで推測しない）。保存モデルは増やさない。
// LastLoginAt：パスキーでのログイン成功時に記録した最終ログイン（UserLastLogins）。記録のない人（この記録を始める前の人）はnull＝「不明」（推測や作成日時・更新日時で補わない）。
public sealed record AdminUserRow(string Id,string DisplayName,bool IsAdmin,bool Privileged,bool EventAdmin,string? RegisteredAt,string? LastLoginAt,bool Enabled,bool Self,bool EmailConfirmed,bool CanRecover,AdminUserRecovery? Recovery);
public sealed record AdminUsers(string ActorId,string SiteName,int Page,bool More,AdminUserRow[] Users);
public sealed record AdminUsersResult(string State,AdminUsers? View=null);
public static class AdminUsersReader {
 public const int PageSize=100;
 static string Stamp(long n)=>DateTimeOffset.FromUnixTimeSeconds(n).ToString("O");
 public static async Task<AdminUsersResult> ReadAsync(ApplicationDbContext db,ClaimsPrincipal principal,IdentityOptions identity,int page,CancellationToken ct=default){
  if(page<0||page>int.MaxValue/PageSize)return new("invalid-request");await db.Database.OpenConnectionAsync(ct);
  try{using var snapshot=((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred:true);await using var tx=await db.Database.UseTransactionAsync(snapshot,ct);
   // 毎回DBで、有効・メール確認済み・stamp一致・失効なしの実セッションと、現在の全体管理者を同じ読取snapshotで確認する（claimだけでは許可しない）。
   if(!await AuthenticationSession.ValidAsync(db,principal,identity,ct))return new("unauthorized");
   var id=AuthenticationSession.SingleClaim(principal,identity.ClaimsIdentity.UserIdClaimType)!;
   if(!await db.Users.AsNoTracking().AnyAsync(u=>u.Id==id&&u.IsAdmin,ct))return new("forbidden");
   var rows=await db.Users.AsNoTracking().Where(u=>!db.DeletedAccounts.Any(d=>d.UserId==u.Id)).OrderBy(u=>u.DisplayName).ThenBy(u=>u.Id).Skip(checked(page*PageSize)).Take(PageSize+1)
    .Select(u=>new{u.Id,u.DisplayName,u.IsAdmin,u.Bootstrap,u.Enabled,u.EmailConfirmed,Complete=u.Email!=null&&u.Email!=""&&u.NormalizedEmail!=null&&u.NormalizedEmail!=""&&u.SecurityStamp!=null&&u.SecurityStamp!=""}).ToArrayAsync(ct);
   var shown=rows.Take(PageSize).ToArray();var ids=shown.Select(r=>r.Id).ToArray();
   if(shown.Any(r=>r.Id.Length is 0 or >128||r.DisplayName.Length>2000))return new("invalid");
   var lastLogins=(await db.UserLastLogins.AsNoTracking().Where(l=>ids.Contains(l.UserId)).Select(l=>new{l.UserId,l.LastLoginAt}).ToArrayAsync(ct)).ToDictionary(l=>l.UserId,l=>l.LastLoginAt);
   var registered=(await db.Audits.AsNoTracking().Where(a=>ids.Contains(a.ActorId)&&(a.Action=="JoinCompleted"||a.Action=="PrivilegedSetupCompleted")).GroupBy(a=>a.ActorId).Select(g=>new{UserId=g.Key,At=g.Min(a=>a.At)}).ToArrayAsync(ct)).ToDictionary(a=>a.UserId,a=>a.At);
   var eventAdmins=(await db.EventAdmins.AsNoTracking().Where(a=>ids.Contains(a.UserId)).Select(a=>a.UserId).Distinct().ToArrayAsync(ct)).ToHashSet();
   var operations=(await db.PasskeyRecoveryOperations.AsNoTracking().Where(o=>ids.Contains(o.UserId)).Select(o=>new{o.Id,o.UserId,o.RecoveryMode,o.Status,o.ExpiresAt,o.EmailVerifiedAt,o.DisabledForRecovery}).ToArrayAsync(ct)).ToDictionary(o=>o.UserId);
   var site=await db.ServiceSettings.AsNoTracking().Where(s=>s.Id==1).Select(s=>s.Name).SingleOrDefaultAsync(ct)??await db.SiteStates.AsNoTracking().Where(s=>s.Id==1).Select(s=>s.Name).SingleOrDefaultAsync(ct)??"SESSION ROOM";
   var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
   var list=shown.Select(u=>{
    operations.TryGetValue(u.Id,out var op);
    // 復旧API（管理者起点の復旧）の対象資格（対象の読み込み処理）と同じ条件。表示のための写しで、実際の可否はAPIがその時点で再確認する。
    var inProgress=op is not null&&(op.Status is "HostPrepared" or "EmailConfirmed"||op.Status=="Pending"&&op.ExpiresAt>now);
    var restartable=op is {DisabledForRecovery:true,RecoveryMode:"Administrator"}&&(op.Status is "Cancelled" or "Expired" or "Invalidated"||op.Status=="Pending");
    var self=u.Id==id;
    var can=!self&&!u.Bootstrap&&u.EmailConfirmed&&u.Complete&&!inProgress&&(u.Enabled||restartable);
    var status=op is null?null:op.Status=="Pending"&&op.ExpiresAt<=now?"Expired":op.Status;
    AdminUserRecovery? recovery=op is null||status=="Completed"?null:new(op.Id,op.RecoveryMode,status!,op.ExpiresAt>0?Stamp(op.ExpiresAt):null,op.EmailVerifiedAt is not null);
    return new AdminUserRow(u.Id,u.DisplayName,u.IsAdmin,u.Bootstrap,eventAdmins.Contains(u.Id),registered.TryGetValue(u.Id,out var reg)&&reg>0?Stamp(reg):null,lastLogins.TryGetValue(u.Id,out var login)?Stamp(login):null,u.Enabled,self,u.EmailConfirmed,can,recovery);
   }).ToArray();
   var view=new AdminUsers(id,site,page,rows.Length>PageSize,list);
   await snapshot.CommitAsync(ct);return new("ok",view);
  }catch(ArgumentOutOfRangeException){return new("invalid");}finally{await db.Database.CloseConnectionAsync();}
 }
 // 呼び出し境界。クエリ・本文を持つ要求は拒否し、失敗は固定の状態だけ返す。
 public static async Task<IResult> Respond(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i,int page){
  if(c.Request.QueryString.HasValue||c.Request.ContentLength is >0||c.Request.Headers.ContainsKey("Transfer-Encoding"))return Results.BadRequest();
  var r=await ReadAsync(db,c.User,i.Value,page,c.RequestAborted);return r.State switch{"unauthorized"=>Results.Unauthorized(),"forbidden"=>Results.StatusCode(403),"invalid-request"=>Results.BadRequest(),"invalid"=>Results.Problem(statusCode:422,title:"保存済みアカウント情報を表示できません。"),_=>Results.Json(r.View)};
 }
}
