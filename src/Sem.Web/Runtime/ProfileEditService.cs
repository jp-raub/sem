using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>本人専用の編集用取得。読取DTOと同じ項目（公開用の登録一覧・画像有無は除く）に、文面の版と画像の版（<c>ProfileImages.RowVersion</c>、無ければ0）を加える。他人向けの読取DTOには版を出さない。</summary>
public sealed record ProfileEditorView(string Id, string DisplayName, string Reading, string CallName, string Icon, PublicSocial[] Social, PublicProfileAnswer[] Answers, long TextVersion, long ImageVersion);
public sealed record ProfileSaved(long Version, string DisplayName, string Reading, string CallName, string Icon, PublicSocial[] Social, string[] SkippedQuestions);
public enum ProfileEditStatus { Ok, Unauthorized, Conflict, Invalid, Failed }
public sealed record ProfileEditorResult(ProfileEditStatus Status, ProfileEditorView? View = null);
public sealed record ProfileSaveResult(ProfileEditStatus Status, ProfileSaved? Saved = null, long CurrentVersion = 0, string? Code = null);

/// <summary>
/// 本人プロフィール文面の保存（WP06 PR①）。対象は常に本人の行だけで、IDを受け取らない。
/// 保存は BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → <c>UserProfiles.RowVersion</c>の照合 → 条件付きUPDATEで版+1（1行確認）→
/// 表示名（<c>AspNetUsers.DisplayName</c>）・設問回答を同じコミットで保存。1つでも不正・0行なら全体を巻き戻す。
/// 版にはIdentityの楽観ロック用スタンプ（利用者行側）を使わない（メール変更など無関係な更新で競合しないように）。
/// 監査テーブル・ログへは入力値を書かない。画像は別の版で独立に扱う（PR②）。
/// </summary>
public sealed class ProfileEditService(ApplicationDbContext db, TimeProvider clock)
{
    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    public async Task<ProfileEditorResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            if (!await SessionValidAsync(s, ct)) return new(ProfileEditStatus.Unauthorized);
            var name = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.DisplayName).SingleAsync(ct);
            var profile = await db.UserProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == s.UserId, ct);
            PublicSocial[] social;
            try
            {
                if ((profile?.SocialJson.Length ?? 0) > ProfileTextRules.MaxSocialJson) return new(ProfileEditStatus.Invalid);
                social = JsonSerializer.Deserialize<PublicSocial[]>(profile?.SocialJson ?? "[]") ?? [];
                if (social.Any(x => x is null || x.Service is null || x.Url is null)) return new(ProfileEditStatus.Invalid);
                social = social.Where(x => EventLocationLink.IsSafe(x.Url)).ToArray();
            }
            catch (JsonException) { return new(ProfileEditStatus.Invalid); }
            var questions = await db.ProfileQuestions.AsNoTracking().Where(q => q.Enabled).OrderBy(q => q.SortOrder).ThenBy(q => q.Id).Select(q => new { q.Id, q.Text, q.Type }).ToArrayAsync(ct);
            var values = await db.ProfileAnswers.AsNoTracking().Where(a => a.UserId == s.UserId && db.ProfileQuestions.Any(q => q.Id == a.QuestionId && q.Enabled)).ToDictionaryAsync(a => a.QuestionId, a => a.Value, ct);
            if (questions.Any(q => q.Type is not ("Text" or "YesNo") || q.Type == "YesNo" && values.TryGetValue(q.Id, out var v) && v is not ("YES" or "NO" or ""))) return new(ProfileEditStatus.Invalid);
            var view = new ProfileEditorView(s.UserId, name, profile?.Reading ?? "", profile?.CallName ?? "", profile?.Icon ?? "", social,
                questions.Select(q => new PublicProfileAnswer(q.Id, q.Text, q.Type, values.GetValueOrDefault(q.Id))).ToArray(), profile?.RowVersion ?? 0,
                await db.ProfileImages.AsNoTracking().Where(i => i.UserId == s.UserId).Select(i => i.RowVersion).SingleOrDefaultAsync(ct));
            await snapshot.CommitAsync(ct);
            return new(ProfileEditStatus.Ok, view);
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    string Now => clock.GetUtcNow().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    sealed class Abort(ProfileSaveResult result) : Exception { public ProfileSaveResult Result { get; } = result; }

    public async Task<ProfileSaveResult> SaveAsync(AccountPasskeySession s, ProfileTextInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ版と更新の間に他の保存が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (ProfileInputException e) { await transaction.RollbackAsync(ct); return new(ProfileEditStatus.Invalid, Code: e.Code); }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProfileEditStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProfileSaveResult> SaveCoreAsync(AccountPasskeySession s, ProfileTextInput input, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(ProfileEditStatus.Unauthorized));
        var profile = await db.UserProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == s.UserId, ct);
        var current = profile?.RowVersion ?? 0;
        var socialJson = ProfileTextRules.SocialJson(input.Social);

        // 設問：存在しないIDは拒否、停止中は保存済みの値に触れず無視（skippedQuestions）、有効な設問は種別で検査する。
        var ids = input.Answers.Select(a => a.Id).ToArray();
        var questions = await db.ProfileQuestions.AsNoTracking().Where(q => ids.Contains(q.Id)).Select(q => new { q.Id, q.Type, q.Enabled }).ToDictionaryAsync(q => q.Id, ct);
        var skipped = new List<string>();
        var answers = new List<ProfileTextAnswer>();
        foreach (var a in input.Answers)
        {
            if (!questions.TryGetValue(a.Id, out var q)) throw new ProfileInputException("answers");
            if (!q.Enabled) { skipped.Add(a.Id); continue; }
            answers.Add(a with { Value = ProfileTextRules.TypedAnswer(q.Type, a.Value) });
        }
        var stored = await db.ProfileAnswers.AsNoTracking().Where(a => a.UserId == s.UserId && ids.Contains(a.QuestionId)).ToDictionaryAsync(a => a.QuestionId, a => a.Value, ct);
        var saved = new ProfileSaved(input.ExpectedVersion + 1, input.DisplayName, input.Reading, input.CallName, input.Icon, input.Social, skipped.ToArray());

        if (current != input.ExpectedVersion)
        {
            // 再送：版が期待値+1で、保存済みの内容が要求の正規化後と一致するときだけ、同じ結果を返す（書き込まない）。
            if (current == input.ExpectedVersion + 1 && profile is not null)
            {
                var name = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.DisplayName).SingleAsync(ct);
                if (name == input.DisplayName && profile.Reading == input.Reading && profile.CallName == input.CallName && profile.Icon == input.Icon &&
                    profile.SocialJson == socialJson && answers.All(a => stored.GetValueOrDefault(a.Id, "") == a.Value))
                    return new(ProfileEditStatus.Ok, saved);
            }
            throw new Abort(new(ProfileEditStatus.Conflict, CurrentVersion: current));
        }

        if (profile is null)
        {
            // 行が無い利用者（版0）は、旧実装・招待登録と同じ作り方で行を作る（版1）。IMMEDIATEトランザクション内なので競合しない。
            db.UserProfiles.Add(new UserProfile { UserId = s.UserId, Reading = input.Reading, CallName = input.CallName, Icon = input.Icon, SocialJson = socialJson, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(ProfileEditStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var next = input.ExpectedVersion + 1;
            var rows = await db.UserProfiles.Where(p => p.UserId == s.UserId && p.RowVersion == input.ExpectedVersion).ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Reading, input.Reading).SetProperty(p => p.CallName, input.CallName).SetProperty(p => p.Icon, input.Icon)
                .SetProperty(p => p.SocialJson, socialJson).SetProperty(p => p.RowVersion, next), ct);
            if (rows != 1) throw new Abort(new(ProfileEditStatus.Conflict, CurrentVersion: current));
        }
        if (await db.Users.Where(u => u.Id == s.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, input.DisplayName), ct) != 1)
            throw new Abort(new(ProfileEditStatus.Failed));

        var now = Now;
        foreach (var a in answers)
        {
            if (a.Value.Length == 0)
            {
                if (stored.ContainsKey(a.Id) && await db.ProfileAnswers.Where(x => x.UserId == s.UserId && x.QuestionId == a.Id).ExecuteDeleteAsync(ct) != 1) throw new Abort(new(ProfileEditStatus.Failed));
            }
            else if (!stored.TryGetValue(a.Id, out var old))
            {
                db.ProfileAnswers.Add(new ProfileAnswer { UserId = s.UserId, QuestionId = a.Id, Value = a.Value, UpdatedAt = now });
                if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(ProfileEditStatus.Failed));
                db.ChangeTracker.Clear();
            }
            else if (old != a.Value &&
                await db.ProfileAnswers.Where(x => x.UserId == s.UserId && x.QuestionId == a.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Value, a.Value).SetProperty(x => x.UpdatedAt, now), ct) != 1)
                throw new Abort(new(ProfileEditStatus.Failed));
        }
        return new(ProfileEditStatus.Ok, saved);
    }
}
