using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みのテーマ1件の保存（新規は <c>Key</c>、既存は <c>Id</c>。どちらか一方だけ）。名前は前後の空白を除いた値、色は大文字の #RRGGBB。</summary>
public sealed record ThemeUpsertInput(string? Id, string? Key, long ExpectedVersion, string Name, string Accent, string Background, string Surface, string Text);
public sealed record ThemeDeleteInput(string Id, long ExpectedVersion);
/// <summary>サイト既定の変更。テーマは既存の <c>ThemeId</c>、同じ要求で作る新規の <c>ThemeKey</c>、または両方null（継承）。</summary>
public sealed record SiteThemeInput(long ExpectedVersion, string? ThemeId, string? ThemeKey, int? Mode, int? Style = null);
public sealed record ThemeSaveInput(string OperationId, ThemeUpsertInput[] Upserts, ThemeDeleteInput[] Deleted, SiteThemeInput? Site);

public sealed record ThemeView(string Id, string Name, string Accent, string Background, string Surface, string Text, bool BuiltIn, long Version, bool InUse);
public sealed record SiteThemeView(string? ThemeId, string? Mode, long Version, string? Style = null);
public sealed record ThemeEditorView(ThemeView[] Themes, SiteThemeView Site);
public sealed record ThemeCreated(string Key, string Id);
public sealed record ThemeResult(EventAdminStatus Status, ThemeEditorView? View = null, string? Code = null, long CurrentVersion = 0,
    string? ThemeId = null, string[]? Layers = null, ThemeCreated[]? Created = null);

public sealed class ThemeInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// テーマ保存の入力検査（WP22 PR⑤）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 名前は前後の空白を除いて1〜30字（Unicodeの1文字を1とする。制御・書式・孤立サロゲートは不可）、色は #RRGGBB（大文字へ正規化）。
/// 新規は <c>key</c>（<c>new-1</c>〜<c>new-999</c>）、既存は <c>id</c>。配列は各100件まで。要求は正規形（key／idの順）へ並べ替える。
/// </summary>
public static class ThemeEditRules
{
    public const int NameMax = 30, CustomMax = 40, ArrayMax = 100;
    static readonly string[] Root = ["operationId", "upserts", "deleted", "site"];
    static readonly string[] UpsertFields = ["id", "key", "expectedVersion", "name", "accent", "background", "surface", "text"];
    static readonly string[] DeleteFields = ["id", "expectedVersion"];
    static readonly string[] SiteFields = ["expectedVersion", "theme", "mode", "style"];
    // ThemeCatalogEntries.Id のCHECK制約（1〜64文字・小文字英数とハイフン・先頭／末尾／連続のハイフン不可）と同じ形。
    static readonly Regex IdPattern = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex KeyPattern = new("^new-[0-9]{1,3}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex ColorPattern = new("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static Dictionary<string, JsonElement> Exact(JsonElement e, string[] fields, string code)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new ThemeInputException(code);
        var properties = e.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            !fields.All(f => properties.Any(p => p.Name == f))) throw new ThemeInputException(code);
        return properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    static long Version(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var v) || v is < 0 or > (1L << 53)) throw new ThemeInputException("body");
        return v;
    }

    static string? OptionalText(JsonElement e, string code) => e.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => e.GetString(),
        _ => throw new ThemeInputException(code)
    };

    static string Text(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String) throw new ThemeInputException(code);
        try { return e.GetString()!; }
        catch (InvalidOperationException) { throw new ThemeInputException("body"); } // 変換できない文字列（孤立サロゲート等）
    }

    static string Color(JsonElement e)
    {
        var text = Text(e, "color");
        if (!ColorPattern.IsMatch(text)) throw new ThemeInputException("color");
        return text.ToUpperInvariant();
    }

    public static ThemeSaveInput Parse(JsonElement root)
    {
        var o = Exact(root, Root, "body");
        var op = o["operationId"];
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new ThemeInputException("operationId");
        if (o["upserts"].ValueKind != JsonValueKind.Array || o["deleted"].ValueKind != JsonValueKind.Array ||
            o["upserts"].GetArrayLength() > ArrayMax || o["deleted"].GetArrayLength() > ArrayMax) throw new ThemeInputException("body");

        var upserts = new List<ThemeUpsertInput>();
        foreach (var item in o["upserts"].EnumerateArray())
        {
            var f = Exact(item, UpsertFields, "body");
            var id = OptionalText(f["id"], "themeId"); var key = OptionalText(f["key"], "themeId");
            if ((id is null) == (key is null)) throw new ThemeInputException("themeId");
            if (id is not null && (id.Length is < 1 or > 64 || !IdPattern.IsMatch(id))) throw new ThemeInputException("themeId");
            if (key is not null && !KeyPattern.IsMatch(key)) throw new ThemeInputException("themeId");
            var expected = Version(f["expectedVersion"]);
            if (key is not null && expected != 0) throw new ThemeInputException("body");
            var name = Text(f["name"], "name");
            if (!SiteSettingsEditRules.Clean(name)) throw new ThemeInputException("name");
            name = name.Trim();
            if (name.Length == 0 || SiteSettingsEditRules.Length(name) > NameMax) throw new ThemeInputException("name");
            upserts.Add(new(id, key, expected, name, Color(f["accent"]), Color(f["background"]), Color(f["surface"]), Color(f["text"])));
        }
        var deleted = new List<ThemeDeleteInput>();
        foreach (var item in o["deleted"].EnumerateArray())
        {
            var f = Exact(item, DeleteFields, "body");
            var id = f["id"].ValueKind == JsonValueKind.String ? f["id"].GetString() : null;
            if (id is null || id.Length is < 1 or > 64 || !IdPattern.IsMatch(id)) throw new ThemeInputException("themeId");
            deleted.Add(new(id, Version(f["expectedVersion"])));
        }
        var ids = upserts.Where(u => u.Id is not null).Select(u => u.Id!).Concat(deleted.Select(d => d.Id)).ToArray();
        var keys = upserts.Where(u => u.Key is not null).Select(u => u.Key!).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length) throw new ThemeInputException("themeId");

        SiteThemeInput? site = null;
        if (o["site"].ValueKind != JsonValueKind.Null)
        {
            var f = Exact(o["site"], SiteFields, "body");
            var expected = Version(f["expectedVersion"]);
            string? themeId = null, themeKey = null;
            var theme = f["theme"];
            if (theme.ValueKind == JsonValueKind.Object)
            {
                var props = theme.EnumerateObject().ToArray();
                if (props.Length != 1 || props[0].Value.ValueKind != JsonValueKind.String) throw new ThemeInputException("siteTheme");
                string v;
                try { v = props[0].Value.GetString()!; } catch (InvalidOperationException) { throw new ThemeInputException("siteTheme"); }
                if (props[0].Name == "id" && v.Length is >= 1 and <= 64 && IdPattern.IsMatch(v)) themeId = v;
                else if (props[0].Name == "key" && KeyPattern.IsMatch(v) && keys.Contains(v, StringComparer.Ordinal)) themeKey = v;
                else throw new ThemeInputException("siteTheme");
            }
            else if (theme.ValueKind != JsonValueKind.Null) throw new ThemeInputException("siteTheme");
            int? mode = null;
            var m = f["mode"];
            if (m.ValueKind == JsonValueKind.String)
                mode = m.GetString() switch { "system" => 0, "light" => 1, "dark" => 2, _ => throw new ThemeInputException("mode") };
            else if (m.ValueKind != JsonValueKind.Null) throw new ThemeInputException("mode");
            int? style = null;
            var st = f["style"];
            if (st.ValueKind == JsonValueKind.String)
                style = DesignStyles.Parse(st.GetString()) ?? throw new ThemeInputException("style");
            else if (st.ValueKind != JsonValueKind.Null) throw new ThemeInputException("style");
            site = new(expected, themeId, themeKey, mode, style);
        }
        if (upserts.Count == 0 && deleted.Count == 0 && site is null) throw new ThemeInputException("body"); // 何も変えない要求
        return new(opGuid.ToString("D"),
            upserts.OrderBy(u => u.Key ?? u.Id, StringComparer.Ordinal).ToArray(), deleted.OrderBy(d => d.Id, StringComparer.Ordinal).ToArray(), site);
    }
}

/// <summary>
/// 全体管理者によるテーマ（<c>ThemeCatalogEntries</c>）とサイト既定（<c>SiteThemePreferences</c> の唯一の行）の読取と保存（WP22 PR⑤。UIは未接続）。
/// カタログを書く経路はこのサービスだけ。権限は毎回DBで確認する。保存は BEGIN IMMEDIATE の1トランザクション：
/// 操作者の全体管理者を再確認 → 冪等照合 → 版の照合（削除・更新対象＝<c>RowVersion</c>、サイト既定＝行なしは0）→ 名前の重複・件数・サイト既定のテーマの存在 →
/// 新規INSERT（サーバーが <c>c-</c>＋hex16 のIdを生成）→ 既存の条件付きUPDATE（行数確認）→ サイト既定の変更（削除より先）→
/// 削除対象の参照（利用者・イベント・サイト既定の各層）の確認 → <c>DELETE ... WHERE Id AND RowVersion AND BuiltIn = 0</c> の行数確認 → Audits → コミット。
/// 参照が残る・FK制約に反する場合は409 themeInUse（全体を巻き戻す）。組み込みテーマは名前・色を編集でき、削除はできない（400 builtIn）。
/// 冪等性（migrationなし）：<c>Audits.Id = "thm:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// 同じ操作番号・同じ内容の再送は現在の状態と作成したIdの対応を200で返し、内容違いは409 operationId。
/// 監査は操作の種類とEntityIdだけで、名前・色は書かない。
/// </summary>
public sealed class ThemeEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string CreatedAction = "SystemThemeCreated", UpdatedAction = "SystemThemeUpdated", DeletedAction = "SystemThemeDeleted", SiteAction = "SiteThemeChanged", SiteEntity = "site";
    public static readonly string[] LayerNames = ["user", "event", "site"];
    const string KeyPrefix = "thm:";
    static readonly string[] BuiltInOrder = ["green", "blue", "purple", "amber", "rose", "teal", "slate", "navy", "coral", "mono"];

    sealed class Abort(ThemeResult result) : Exception { public ThemeResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    static string Canonical(ThemeSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.Upserts.Select(u => new object?[] { u.Id, u.Key, u.ExpectedVersion, u.Name, u.Accent, u.Background, u.Surface, u.Text }).ToArray(),
        i.Deleted.Select(d => new object[] { d.Id, d.ExpectedVersion }).ToArray(),
        i.Site is null ? null : new object?[] { i.Site.ExpectedVersion, i.Site.ThemeId, i.Site.ThemeKey, i.Site.Mode, i.Site.Style }
    });

    static string? ModeName(int? mode) => mode switch { null => null, 0 => "system", 1 => "light", 2 => "dark", _ => throw new InvalidOperationException() };

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    async Task<ThemeEditorView> ViewAsync(CancellationToken ct)
    {
        var rows = await db.ThemeCatalogEntries.AsNoTracking().Select(t => new { t.Id, t.Name, t.Accent, t.Background, t.Surface, t.Text, t.BuiltIn, t.RowVersion }).ToListAsync(ct);
        var used = new HashSet<string>(StringComparer.Ordinal);
        used.UnionWith(await db.UserThemePreferences.AsNoTracking().Where(p => p.ThemeId != null).Select(p => p.ThemeId!).Distinct().ToListAsync(ct));
        used.UnionWith(await db.EventThemePreferences.AsNoTracking().Where(p => p.ThemeId != null).Select(p => p.ThemeId!).Distinct().ToListAsync(ct));
        used.UnionWith(await db.SiteThemePreferences.AsNoTracking().Where(p => p.ThemeId != null).Select(p => p.ThemeId!).Distinct().ToListAsync(ct));
        var themes = rows
            .OrderBy(t => t.BuiltIn ? 0 : 1).ThenBy(t => { var r = Array.IndexOf(BuiltInOrder, t.Id); return r >= 0 ? r : BuiltInOrder.Length; })
            .ThenBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal)
            .Select(t => new ThemeView(t.Id, t.Name, t.Accent.ToUpperInvariant(), t.Background.ToUpperInvariant(), t.Surface.ToUpperInvariant(), t.Text.ToUpperInvariant(), t.BuiltIn, t.RowVersion, used.Contains(t.Id)))
            .ToArray();
        var site = await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => new { p.ThemeId, p.Mode, p.RowVersion, p.Style }).SingleOrDefaultAsync(ct);
        return new(themes, site is null ? new(null, null, 0) : new(site.ThemeId, ModeName(site.Mode), site.RowVersion, DesignStyles.Name(site.Style)));
    }

    async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> body, T failed, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var result = await body(ct);
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(c => AdminCoreAsync(s, c), EventAdminStatus.Failed, ct);

    /// <summary>編集用の読取（全体管理者だけ）。権限と値を同じスナップショットで読む。</summary>
    public Task<ThemeResult> EditorAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        return auth != EventAdminStatus.Ok ? new ThemeResult(auth) : new(EventAdminStatus.Ok, await ViewAsync(c));
    }, new ThemeResult(EventAdminStatus.Failed), ct);

    public async Task<ThemeResult> SaveAsync(AccountPasskeySession s, ThemeSaveInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の保存が割り込まない。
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
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 外部キー制約違反（SQLITE_CONSTRAINT・"FOREIGN KEY constraint failed"）だけを「参照が残る」として扱う。他の失敗（トリガーのABORT・CHECK等）は500のまま。
    // 拡張コードは接続の設定により得られないため、SQLiteの固定メッセージで判別する。
    static bool IsForeignKey(Exception e) =>
        (e as DbUpdateException)?.InnerException is var inner && (inner ?? e) is SqliteException { SqliteErrorCode: 19 } sql && sql.Message.Contains("FOREIGN KEY constraint failed", StringComparison.Ordinal);

    async Task<string[]> LayersAsync(string id, CancellationToken ct)
    {
        var layers = new List<string>();
        if (await db.UserThemePreferences.AsNoTracking().AnyAsync(p => p.ThemeId == id, ct)) layers.Add("user");
        if (await db.EventThemePreferences.AsNoTracking().AnyAsync(p => p.ThemeId == id, ct)) layers.Add("event");
        if (await db.SiteThemePreferences.AsNoTracking().AnyAsync(p => p.ThemeId == id, ct)) layers.Add("site");
        return layers.ToArray();
    }

    async Task<ThemeResult> SaveCoreAsync(AccountPasskeySession s, ThemeSaveInput input, CancellationToken ct)
    {
        var auth = await AdminCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));
        var newKeys = input.Upserts.Where(u => u.Key is not null).Select(u => u.Key!).ToArray(); // 正規形の順。作成の監査もこの順

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態と作成したIdを返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.Action, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (!previous.Any(a => a.Id == key || a.Id.StartsWith(key + "#", StringComparison.Ordinal))) throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
            var createdIds = previous.Where(a => a.Action == CreatedAction && (a.Id == key || a.Id.StartsWith(key + "#", StringComparison.Ordinal)))
                .OrderBy(a => a.Id == key ? 0 : int.Parse(a.Id[(key.Length + 1)..], System.Globalization.CultureInfo.InvariantCulture)).Select(a => a.EntityId).ToArray();
            return new(EventAdminStatus.Ok, await ViewAsync(ct), Created: newKeys.Zip(createdIds, (k, id) => new ThemeCreated(k, id)).ToArray());
        }

        var existing = await db.ThemeCatalogEntries.AsNoTracking().Select(t => new { t.Id, t.Name, t.BuiltIn, t.RowVersion }).ToListAsync(ct);
        var byId = existing.ToDictionary(t => t.Id, StringComparer.Ordinal);
        // 操作履歴の「操作前」用に、更新・削除する行の現在値（名前と色。個人情報・秘密値なし）を控える。
        var touchedIds = input.Deleted.Select(d => d.Id).Concat(input.Upserts.Where(u => u.Id is not null).Select(u => u.Id!)).ToList();
        var beforeRows = (await db.ThemeCatalogEntries.AsNoTracking().Where(t => touchedIds.Contains(t.Id)).Select(t => new { t.Id, t.Name, t.Accent, t.Background, t.Surface, t.Text }).ToListAsync(ct))
            .ToDictionary(t => t.Id, t => AuditState.Build(("名前", t.Name), ("アクセント色", t.Accent), ("背景色", t.Background), ("面の色", t.Surface), ("文字色", t.Text)), StringComparer.Ordinal);
        var siteBefore = await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => new { p.ThemeId, p.Mode, p.Style }).SingleOrDefaultAsync(ct);

        // 削除・更新の対象：存在と版。組み込みの削除は版より先に400。
        foreach (var d in input.Deleted)
        {
            if (!byId.TryGetValue(d.Id, out var t)) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeVersion"));
            if (t.BuiltIn) throw new Abort(new(EventAdminStatus.Invalid, Code: "builtIn"));
            if (t.RowVersion != d.ExpectedVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeVersion"));
        }
        foreach (var u in input.Upserts.Where(u => u.Id is not null))
            if (!byId.TryGetValue(u.Id!, out var t) || t.RowVersion != u.ExpectedVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeVersion"));

        var siteRow = await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
        var siteVersion = siteRow ?? 0;
        if (input.Site is not null && input.Site.ExpectedVersion != siteVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "siteVersion", CurrentVersion: siteVersion));

        // 保存後の集合での検査：名前の重複（大文字小文字を区別しない）・カスタム件数・サイト既定のテーマの存在。
        var deletedIds = input.Deleted.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var renamed = input.Upserts.Where(u => u.Id is not null).ToDictionary(u => u.Id!, u => u.Name, StringComparer.Ordinal);
        var names = existing.Where(t => !deletedIds.Contains(t.Id)).Select(t => renamed.GetValueOrDefault(t.Id, t.Name))
            .Concat(input.Upserts.Where(u => u.Key is not null).Select(u => u.Name)).ToList();
        if (names.Select(n => n.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Count() != names.Count) throw new Abort(new(EventAdminStatus.Invalid, Code: "duplicate"));
        if (existing.Count(t => !t.BuiltIn && !deletedIds.Contains(t.Id)) + newKeys.Length > ThemeEditRules.CustomMax) throw new Abort(new(EventAdminStatus.Invalid, Code: "count"));
        if (input.Site?.ThemeId is { } siteThemeId && (!byId.ContainsKey(siteThemeId) || deletedIds.Contains(siteThemeId))) throw new Abort(new(EventAdminStatus.Invalid, Code: "siteTheme"));

        var at = clock.GetUtcNow().ToUnixTimeSeconds();
        var audits = new List<(string Action, string EntityId, string? Before, string? After)>();

        // ---- 新規：サーバーがIdを生成（衝突しないことを確認）。サイト既定が参照できるよう先に確定する。
        var created = new List<ThemeCreated>();
        foreach (var u in input.Upserts.Where(u => u.Key is not null))
        {
            string id;
            do { id = "c-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)); } while (byId.ContainsKey(id) || created.Any(c => c.Id == id));
            created.Add(new(u.Key!, id));
            db.ThemeCatalogEntries.Add(new ThemeCatalogEntry { Id = id, Name = u.Name, Accent = u.Accent, Background = u.Background, Surface = u.Surface, Text = u.Text, BuiltIn = false, RowVersion = 1 });
            audits.Add((CreatedAction, id, null, AuditState.Build(("名前", u.Name), ("アクセント色", u.Accent), ("背景色", u.Background), ("面の色", u.Surface), ("文字色", u.Text))));
        }
        if (created.Count > 0 && await db.SaveChangesAsync(ct) != created.Count) throw new Abort(new(EventAdminStatus.Failed));

        // ---- 既存の更新：版つき条件付きUPDATEと行数確認（組み込みも名前・色は編集できる）。
        foreach (var u in input.Upserts.Where(u => u.Id is not null))
        {
            var id = u.Id!; var expected = u.ExpectedVersion; var next = expected + 1;
            var changed = await db.ThemeCatalogEntries.Where(t => t.Id == id && t.RowVersion == expected)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.Name, u.Name).SetProperty(t => t.Accent, u.Accent).SetProperty(t => t.Background, u.Background)
                    .SetProperty(t => t.Surface, u.Surface).SetProperty(t => t.Text, u.Text).SetProperty(t => t.RowVersion, next), ct);
            if (changed != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeVersion"));
            audits.Add((UpdatedAction, id, beforeRows.GetValueOrDefault(id), AuditState.Build(("名前", u.Name), ("アクセント色", u.Accent), ("背景色", u.Background), ("面の色", u.Surface), ("文字色", u.Text))));
        }

        // ---- サイト既定：削除より先に適用する（既定から外して同じ要求で削除できる）。
        if (input.Site is { } site)
        {
            var themeId = site.ThemeKey is null ? site.ThemeId : created.Single(c => c.Key == site.ThemeKey).Id;
            var mode = site.Mode;
            if (siteRow is null)
            {
                db.SiteThemePreferences.Add(new SiteThemePreference { Id = 1, ThemeId = themeId, Mode = mode, Style = site.Style, RowVersion = 1 });
                if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventAdminStatus.Failed));
            }
            else
            {
                var expected = site.ExpectedVersion; var next = expected + 1;
                var changed = await db.SiteThemePreferences.Where(p => p.Id == 1 && p.RowVersion == expected)
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.ThemeId, themeId).SetProperty(p => p.Mode, mode).SetProperty(p => p.Style, site.Style).SetProperty(p => p.RowVersion, next), ct);
                if (changed != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "siteVersion", CurrentVersion: await db.SiteThemePreferences.AsNoTracking().Where(p => p.Id == 1).Select(p => p.RowVersion).SingleOrDefaultAsync(ct)));
            }
            audits.Add((SiteAction, SiteEntity,
                siteBefore is null ? null : AuditState.Build(("既定のテーマ", siteBefore.ThemeId), ("モード", siteBefore.Mode), ("スタイル", siteBefore.Style)),
                AuditState.Build(("既定のテーマ", themeId), ("モード", mode), ("スタイル", site.Style))));
        }

        // ---- 削除：参照が残るテーマは削除しない（409 themeInUse・全体を巻き戻す）。
        foreach (var d in input.Deleted)
        {
            var layers = await LayersAsync(d.Id, ct);
            if (layers.Length > 0) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeInUse", ThemeId: d.Id, Layers: layers));
            int removed;
            try { removed = await db.ThemeCatalogEntries.Where(t => t.Id == d.Id && t.RowVersion == d.ExpectedVersion && !t.BuiltIn).ExecuteDeleteAsync(ct); }
            catch (Exception e) when (IsForeignKey(e)) { throw new Abort(new(EventAdminStatus.Conflict, Code: "themeInUse", ThemeId: d.Id, Layers: await LayersAsync(d.Id, ct))); }
            if (removed != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "themeVersion"));
            audits.Add((DeletedAction, d.Id, beforeRows.GetValueOrDefault(d.Id), null));
        }

        // ---- 監査：操作の種類とEntityId、先頭の行にだけサーバーが組み立てた件数の要約（Detail。N04）。名前・色・理由は書かない。同じコミット。
        var counts = new List<string>();
        foreach (var (label, action) in new[] { ("追加", CreatedAction), ("変更", UpdatedAction), ("削除", DeletedAction) })
        {
            var n = audits.Count(a => a.Action == action);
            if (n > 0) counts.Add(label + n);
        }
        var summary = new List<string>();
        if (counts.Count > 0) summary.Add("システムテーマ " + string.Join("・", counts));
        if (audits.Any(a => a.Action == SiteAction)) summary.Add("サイト既定変更");
        var detail = summary.Count == 0 ? null : AuditDetailText.Summary(summary.ToArray());
        for (var i = 0; i < audits.Count; i++)
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = audits[i].Action, EntityId = audits[i].EntityId, Detail = i == 0 ? detail : null, BeforeState = audits[i].Before, AfterState = audits[i].After, At = at });
        if (await db.SaveChangesAsync(ct) != audits.Count) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, await ViewAsync(ct), Created: created.ToArray());
    }
}
