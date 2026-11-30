using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
public static class AdminUsersEndpoints {
 // 実認証モードだけで登録する（demoには存在しない）。GETのみ。読取は既存の読取制限（180回／分）に従う。
 public static void MapSemAdminUsers(this WebApplication app){
  app.MapGet("/api/ui/admin/users",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i)=>AdminUsersReader.Respond(c,db,i,0)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
  app.MapGet("/api/ui/admin/users/page/{page:int}",(HttpContext c,ApplicationDbContext db,IOptions<IdentityOptions> i,int page)=>AdminUsersReader.Respond(c,db,i,page)).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
 }
}
