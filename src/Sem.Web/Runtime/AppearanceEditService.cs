using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum AppearanceEditStatus { Ok, Unauthorized, Conflict, Invalid, Failed }

/// <summary>個人の配色保存の入力。<c>Mode</c>は保存形式（null＝継承、0＝system、1＝light、2＝dark）。</summary>
public sealed record AppearanceEditInput(long ExpectedVersion, string? ThemeId, int? Mode, int? Style = null);

/// <summary>保存済みの個人の層。<c>Mode</c>は編集DTOと同じ文字列（system／light／dark）、nullは継承。</summary>
public sealed record AppearanceSaved(long Version, string? ThemeId, string? Mode, string? Style = null);
public sealed record AppearanceSaveResult(AppearanceEditStatus Status, AppearanceSaved? Saved = null, long CurrentVersion = 0, string? Code = null);

public sealed class AppearanceInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>個人の配色の入力検査。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答へ含めない。</summary>
public static class AppearanceEditRules
{
    static readonly string[] Fields = ["expectedVersion", "themeId", "mode", "style"];
    // ThemeCatalogEntries.Id のCHECK制約（1〜64文字・小文字英数とハイフン・先頭／末尾／連続のハイフン不可）と同じ形。
    static readonly Regex ThemeIdPattern = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string? ModeName(int? mode) => mode switch { null => null, 0 => "system", 1 => "light", 2 => "dark", _ => throw new InvalidOperationException() };

    public static AppearanceEditInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new AppearanceInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new AppearanceInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new AppearanceInputException("expectedVersion");
        string? themeId = null;
        var theme = P("themeId");
        if (theme.ValueKind == JsonValueKind.String)
        {
            themeId = theme.GetString();
            if (themeId is null || themeId.Length is < 1 or > 64 || !ThemeIdPattern.IsMatch(themeId)) throw new AppearanceInputException("themeId");
        }
        else if (theme.ValueKind != JsonValueKind.Null) throw new AppearanceInputException("themeId");
        int? mode = null;
        var m = P("mode");
        if (m.ValueKind == JsonValueKind.String)
            mode = m.GetString() switch { "system" => 0, "light" => 1, "dark" => 2, _ => throw new AppearanceInputException("mode") };
        else if (m.ValueKind != JsonValueKind.Null) throw new AppearanceInputException("mode");
        int? style = null;
        var st = P("style");
        if (st.ValueKind == JsonValueKind.String)
            style = DesignStyles.Parse(st.GetString()) ?? throw new AppearanceInputException("style");
        else if (st.ValueKind != JsonValueKind.Null) throw new AppearanceInputException("style");
        return new AppearanceEditInput(expected, themeId, mode, style);
    }
}

/// <summary>
/// 本人の配色（個人の層）の保存（WP08-A）。対象は常に本人の <c>UserThemePreferences</c> 行だけで、IDを受け取らない。
/// 保存は BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → テーマ存在確認 → 版照合（行なし＝0）→ 追加（版1）／条件付きUPDATE（版+1・1行確認）。
/// 「個人設定を取り消す」は themeId・mode とも null の保存で表す。行は削除せず両方NULLで残し、版を戻さない
/// （削除して版0へ戻すと、古い画面の版0の保存が別の保存を黙って上書きできるため）。読取側はNULLの層を継承として扱う。
/// 配色は個人の好みで認証・個人情報ではないため、監査テーブル・ログへは書かない。
/// </summary>
public sealed class AppearanceEditService(ApplicationDbContext db)
{
    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    sealed class Abort(AppearanceSaveResult result) : Exception { public AppearanceSaveResult Result { get; } = result; }

    public async Task<AppearanceSaveResult> SaveAsync(AccountPasskeySession s, AppearanceEditInput input, CancellationToken ct)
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
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(AppearanceEditStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<AppearanceSaveResult> SaveCoreAsync(AccountPasskeySession s, AppearanceEditInput input, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(AppearanceEditStatus.Unauthorized));
        if (input.ThemeId is not null && !await db.ThemeCatalogEntries.AsNoTracking().AnyAsync(t => t.Id == input.ThemeId, ct))
            throw new Abort(new(AppearanceEditStatus.Invalid, Code: "themeId"));
        var row = await db.UserThemePreferences.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == s.UserId, ct);
        var current = row?.RowVersion ?? 0;
        var saved = new AppearanceSaved(input.ExpectedVersion + 1, input.ThemeId, AppearanceEditRules.ModeName(input.Mode), DesignStyles.Name(input.Style));

        if (current != input.ExpectedVersion)
        {
            // 再送：版が期待値+1で、保存済みの内容が要求と一致するときだけ同じ結果を返す（書き込まない）。
            if (current == input.ExpectedVersion + 1 && row is not null && row.ThemeId == input.ThemeId && row.Mode == input.Mode && row.Style == input.Style)
                return new(AppearanceEditStatus.Ok, saved);
            throw new Abort(new(AppearanceEditStatus.Conflict, CurrentVersion: current));
        }
        if (row is null)
        {
            db.UserThemePreferences.Add(new UserThemePreference { UserId = s.UserId, ThemeId = input.ThemeId, Mode = input.Mode, Style = input.Style, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(AppearanceEditStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var next = input.ExpectedVersion + 1;
            var rows = await db.UserThemePreferences.Where(p => p.UserId == s.UserId && p.RowVersion == input.ExpectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.ThemeId, input.ThemeId).SetProperty(p => p.Mode, input.Mode).SetProperty(p => p.Style, input.Style).SetProperty(p => p.RowVersion, next), ct);
            if (rows != 1) throw new Abort(new(AppearanceEditStatus.Conflict, CurrentVersion: current));
        }
        return new(AppearanceEditStatus.Ok, saved);
    }
}
