using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>プロフィールの公開文面（読み・呼称・絵文字・安全なSNS・有効な設問と回答）。登録履歴・画像・版は含めない。</summary>
public sealed record PublicProfileText(string Reading, string CallName, string Icon, PublicSocial[] Social, PublicProfileAnswer[] Answers);

/// <summary>
/// プロフィール公開文面の投影。<c>ProfileReader</c>（認証済み閲覧）と<c>ProfileQrService</c>（QR経由の最小公開）で同じ公開ルールを共有する。
/// 呼び出し側が開いたSQLite読取snapshot内で使う。保存JSONが不正なら null（呼び出し側が固定の失敗にする）。
/// </summary>
public static class ProfilePublicProjection
{
    public static async Task<PublicProfileText?> LoadAsync(ApplicationDbContext db, string target, CancellationToken ct)
    {
        var profile = await db.UserProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == target, ct);
        PublicSocial[] social;
        try
        {
            if ((profile?.SocialJson.Length ?? 0) > 32000) return null;
            social = JsonSerializer.Deserialize<PublicSocial[]>(profile?.SocialJson ?? "[]") ?? [];
            if (social.Any(s => s is null || s.Service is null || s.Url is null)) return null;
            social = social.Where(s => EventLocationLink.IsSafe(s.Url)).ToArray();
        }
        catch (JsonException) { return null; }
        var questions = await db.ProfileQuestions.AsNoTracking().Where(q => q.Enabled).OrderBy(q => q.SortOrder).ThenBy(q => q.Id).Select(q => new { q.Id, q.Text, q.Type }).ToArrayAsync(ct);
        var values = await db.ProfileAnswers.AsNoTracking().Where(a => a.UserId == target && db.ProfileQuestions.Any(q => q.Id == a.QuestionId && q.Enabled)).ToDictionaryAsync(a => a.QuestionId, a => a.Value, ct);
        if (questions.Any(q => q.Type is not ("Text" or "YesNo") || q.Type == "YesNo" && values.TryGetValue(q.Id, out var value) && value is not ("YES" or "NO" or ""))) return null;
        return new PublicProfileText(profile?.Reading ?? "", profile?.CallName ?? "", profile?.Icon ?? "", social,
            questions.Select(q => new PublicProfileAnswer(q.Id, q.Text, q.Type, values.GetValueOrDefault(q.Id))).ToArray());
    }
}
