using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum TableDensityStatus { Ok, Unauthorized, Conflict, Failed }
public sealed record TableDensityView(string Density, long Version);
public sealed record TableDensityInput(long ExpectedVersion, string Density);
public sealed record TableDensityResult(TableDensityStatus Status, TableDensityView? View = null, long CurrentVersion = 0);
public sealed class TableDensityInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>表の行の高さ（本人のアカウントに保存。どの端末でも同じ）の読取と保存。本人の <c>UserThemePreferences</c> 行の <c>TableDensity</c> 列だけを扱い、IDを受け取らない。版は同じ行の <c>RowVersion</c>（配色の保存と共通。行なし＝0）。</summary>
public sealed class TableDensityService(ApplicationDbContext db)
{
    public static readonly string[] Values = ["compact", "standard", "comfortable"];
    static readonly string[] Fields = ["expectedVersion", "density"];
    sealed class Abort(TableDensityResult result) : Exception { public TableDensityResult Result { get; } = result; }

    /// <summary>保存要求の形の検査。余分・重複・欠落・型違い・範囲外は固定語で拒否する。</summary>
    public static TableDensityInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new TableDensityInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length || !Fields.All(f => properties.Any(p => p.Name == f))) throw new TableDensityInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new TableDensityInputException("expectedVersion");
        var density = P("density");
        if (density.ValueKind != JsonValueKind.String || density.GetString() is not { } d || !Values.Contains(d, StringComparer.Ordinal)) throw new TableDensityInputException("density");
        return new TableDensityInput(expected, d);
    }

    async Task<bool> ActiveAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct)
        && !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    static string Safe(string? v) => v is not null && Values.Contains(v, StringComparer.Ordinal) ? v : "standard"; // 保管の復元・直接変更で範囲外なら標準へ

    public async Task<TableDensityResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        if (!await ActiveAsync(s, ct)) return new(TableDensityStatus.Unauthorized);
        var row = await db.UserThemePreferences.AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new { p.TableDensity, p.RowVersion }).SingleOrDefaultAsync(ct);
        return new(TableDensityStatus.Ok, new(Safe(row?.TableDensity), row?.RowVersion ?? 0));
    }

    public async Task<TableDensityResult> SaveAsync(AccountPasskeySession s, TableDensityInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try { var r = await CoreAsync(s, input, ct); await transaction.CommitAsync(ct); return r; }
            catch (Abort a) { await transaction.RollbackAsync(ct); return a.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); return new(TableDensityStatus.Failed); }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<TableDensityResult> CoreAsync(AccountPasskeySession s, TableDensityInput input, CancellationToken ct)
    {
        if (!await ActiveAsync(s, ct)) throw new Abort(new(TableDensityStatus.Unauthorized));
        var row = await db.UserThemePreferences.AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new { p.TableDensity, p.RowVersion }).SingleOrDefaultAsync(ct);
        var current = row?.RowVersion ?? 0; var next = input.ExpectedVersion + 1;
        var saved = new TableDensityView(input.Density, next);
        if (current != input.ExpectedVersion)
        {
            if (current == next && row?.TableDensity == input.Density) return new(TableDensityStatus.Ok, saved); // 同じ内容の再送
            throw new Abort(new(TableDensityStatus.Conflict, CurrentVersion: current));
        }
        if (row is null)
        {
            db.UserThemePreferences.Add(new UserThemePreference { UserId = s.UserId, TableDensity = input.Density, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(TableDensityStatus.Failed));
        }
        else if (await db.UserThemePreferences.Where(p => p.UserId == s.UserId && p.RowVersion == input.ExpectedVersion)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.TableDensity, input.Density).SetProperty(p => p.RowVersion, next), ct) != 1)
            throw new Abort(new(TableDensityStatus.Conflict, CurrentVersion: current));
        return new(TableDensityStatus.Ok, saved);
    }
}
