using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum CustomCssStatus { Ok, Unauthorized, Forbidden, Conflict, Invalid, Failed }
public sealed record CustomCssLayer(string Css, bool Enabled, long Version);
public sealed record CustomCssView(CustomCssLayer Site, CustomCssLayer Personal);
public sealed record CustomCssInput(long ExpectedVersion, string Css, bool Enabled);
public sealed record CustomCssResult(CustomCssStatus Status, CustomCssLayer? Saved = null, long CurrentVersion = 0, string? Code = null);
public sealed class CustomCssInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>保存要求の形の検査。余分・重複・欠落・型違いは固定語で拒否する。CSS本文の検査は <see cref="CustomCssRules"/>。</summary>
public static class CustomCssInputRules
{
    static readonly string[] Fields = ["expectedVersion", "css", "enabled"];

    public static CustomCssInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new CustomCssInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new CustomCssInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new CustomCssInputException("expectedVersion");
        var css = P("css");
        if (css.ValueKind != JsonValueKind.String) throw new CustomCssInputException("css");
        var enabled = P("enabled");
        if (enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new CustomCssInputException("enabled");
        var text = css.GetString() ?? "";
        // 長すぎる本文は検査の前に拒否する（正規表現・走査の対象にしない）。
        if (text.Length > CustomCssRules.MaxLength) throw new CustomCssInputException("size");
        var problem = CustomCssRules.Validate(text);
        if (problem is not null) throw new CustomCssInputException(problem);
        if (enabled.GetBoolean() && text.Trim().Length == 0) throw new CustomCssInputException("enabled");
        return new CustomCssInput(expected, text, enabled.GetBoolean());
    }
}

/// <summary>
/// 画面CSSの上書きの読取と保存。個人は本人の <c>UserThemePreferences</c> 行、サイトは <c>SiteThemePreferences</c>（Id=1）の列だけを扱い、IDを受け取らない。
/// 版は各行の <c>RowVersion</c>（配色の保存と共通。行なし＝0）。保存は BEGIN IMMEDIATE の1トランザクションで、サイトの変更は同じコミットで監査へ記録する
/// （本文は記録せず、有効・無効と文字数だけ。個人の設定は監査の対象外＝QN04）。本文を無効にしても消さず、直して再び有効にできる。
/// </summary>
public sealed class CustomCssService(ApplicationDbContext db, TimeProvider clock)
{
    public const string SiteAction = "SiteCustomCssChanged";
    sealed class Abort(CustomCssResult result) : Exception { public CustomCssResult Result { get; } = result; }

    public async Task<(CustomCssStatus Status, CustomCssView? View)> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            if (await AdminOrUserAsync(s, ct) is null) return (CustomCssStatus.Unauthorized, null);
            var site = await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => new CustomCssLayer(p.CustomCss ?? "", p.CustomCssEnabled && p.CustomCss != null, p.RowVersion)).SingleOrDefaultAsync(ct);
            var personal = await db.UserThemePreferences.AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new CustomCssLayer(p.CustomCss ?? "", p.CustomCssEnabled && p.CustomCss != null, p.RowVersion)).SingleOrDefaultAsync(ct);
            await snapshot.CommitAsync(ct);
            return (CustomCssStatus.Ok, new CustomCssView(Safe(site), Safe(personal)));
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>保存済みの本文が今の検査を通らないとき（検査の強化・保管の復元・DBの直接変更）は、適用しない（無効として返す）。本文は編集のため残す。</summary>
    static CustomCssLayer Safe(CustomCssLayer? layer) =>
        layer is null ? new("", false, 0) : layer.Enabled && CustomCssRules.Validate(layer.Css) is not null ? layer with { Enabled = false } : layer;

    /// <summary>有効な通常セッションの利用者なら、全体管理者かどうかを返す。無効ならnull。</summary>
    async Task<bool?> AdminOrUserAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return null;
        return user.IsAdmin;
    }

    public Task<CustomCssResult> SavePersonalAsync(AccountPasskeySession s, CustomCssInput input, CancellationToken ct) => SaveAsync(s, input, false, ct);
    public Task<CustomCssResult> SaveSiteAsync(AccountPasskeySession s, CustomCssInput input, CancellationToken ct) => SaveAsync(s, input, true, ct);

    async Task<CustomCssResult> SaveAsync(AccountPasskeySession s, CustomCssInput input, bool site, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, input, site, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct);
                return new(CustomCssStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<CustomCssResult> SaveCoreAsync(AccountPasskeySession s, CustomCssInput input, bool site, CancellationToken ct)
    {
        var admin = await AdminOrUserAsync(s, ct);
        if (admin is null) throw new Abort(new(CustomCssStatus.Unauthorized));
        if (site && admin != true) throw new Abort(new(CustomCssStatus.Forbidden));
        var body = input.Css.Trim().Length == 0 ? null : input.Css;
        var enabled = input.Enabled && body is not null;
        var next = input.ExpectedVersion + 1;
        var saved = new CustomCssLayer(body ?? "", enabled, next);
        long current;
        if (site)
        {
            var row = await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => new { p.RowVersion, p.CustomCss, p.CustomCssEnabled }).SingleOrDefaultAsync(ct);
            current = row?.RowVersion ?? 0;
            if (current != input.ExpectedVersion)
            {
                if (current == next && row is not null && row.CustomCss == body && row.CustomCssEnabled == enabled) return new(CustomCssStatus.Ok, saved);
                throw new Abort(new(CustomCssStatus.Conflict, CurrentVersion: current));
            }
            if (row is null) { db.SiteThemePreferences.Add(new SiteThemePreference { Id = 1, CustomCss = body, CustomCssEnabled = enabled, RowVersion = 1 }); if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(CustomCssStatus.Failed)); db.ChangeTracker.Clear(); }
            else if (await db.SiteThemePreferences.Where(p => p.Id == 1 && p.RowVersion == input.ExpectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.CustomCss, body).SetProperty(p => p.CustomCssEnabled, enabled).SetProperty(p => p.RowVersion, next), ct) != 1)
                throw new Abort(new(CustomCssStatus.Conflict, CurrentVersion: current));
            var detail = AuditDetailText.Summary(enabled ? "有効" : "無効", (body?.Length ?? 0) + "文字");
            var stateBefore = AuditState.Build(("カスタムCSSの有効", row?.CustomCssEnabled ?? false), ("文字数", row?.CustomCss?.Length ?? 0));
            var stateAfter = AuditState.Build(("カスタムCSSの有効", enabled), ("文字数", body?.Length ?? 0));
            db.Audits.Add(new Audit { Id = "css:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, Action = SiteAction, EntityId = "site", Detail = detail, At = clock.GetUtcNow().ToUnixTimeSeconds(), BeforeState = stateBefore, AfterState = stateAfter });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(CustomCssStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var row = await db.UserThemePreferences.AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new { p.RowVersion, p.CustomCss, p.CustomCssEnabled }).SingleOrDefaultAsync(ct);
            current = row?.RowVersion ?? 0;
            if (current != input.ExpectedVersion)
            {
                if (current == next && row is not null && row.CustomCss == body && row.CustomCssEnabled == enabled) return new(CustomCssStatus.Ok, saved);
                throw new Abort(new(CustomCssStatus.Conflict, CurrentVersion: current));
            }
            if (row is null) { db.UserThemePreferences.Add(new UserThemePreference { UserId = s.UserId, CustomCss = body, CustomCssEnabled = enabled, RowVersion = 1 }); if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(CustomCssStatus.Failed)); db.ChangeTracker.Clear(); }
            else if (await db.UserThemePreferences.Where(p => p.UserId == s.UserId && p.RowVersion == input.ExpectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.CustomCss, body).SetProperty(p => p.CustomCssEnabled, enabled).SetProperty(p => p.RowVersion, next), ct) != 1)
                throw new Abort(new(CustomCssStatus.Conflict, CurrentVersion: current));
        }
        return new(CustomCssStatus.Ok, saved);
    }
}
