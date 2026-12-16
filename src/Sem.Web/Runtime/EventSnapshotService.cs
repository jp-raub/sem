using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum SnapshotStatus { Ok, Unauthorized, NotFound, Disabled, Unavailable, Busy, OperationConflict, Incompatible, Failed, Throttled }

/// <summary>1件の表示用の値。パス・ディレクトリ名は持たない。<see cref="At"/> はUNIX秒。<see cref="TakenBy"/> は現在の表示名（自動・不明は null）。</summary>
public sealed record SnapshotItem(string SnapshotId, string Kind, long At, bool Restorable, string? Reason, string? TakenBy, long Bytes);
public sealed record SnapshotListView(string State, IReadOnlyList<SnapshotItem> Items, bool Truncated);
public sealed record SnapshotListResult(SnapshotStatus Status, SnapshotListView? View = null);
public sealed record SnapshotTakeResult(SnapshotStatus Status, string? Code = null, SnapshotItem? Item = null, bool Replayed = false);
public sealed record RollbackReauthInput(string OperationId, string SnapshotId, string PreviewFingerprint);
public sealed record SnapshotReauthResult(SnapshotStatus Status, string? OptionsJson = null, DateTimeOffset ExpiresAt = default, string? Code = null);
public sealed record SnapshotPreviewResult(SnapshotStatus Status, SnapshotItem? Snapshot = null, RollbackPreviewResult? Preview = null);

/// <summary>手動取得の検証済み入力。<see cref="Reason"/> は前後の空白を除いた1〜200コードポイント。</summary>
public sealed record SnapshotTakeInput(string OperationId, string Reason);
public sealed class SnapshotInputException(string code) : Exception(code) { public string Code { get; } = code; }

public static class EventSnapshotRules
{
    public const int ReasonMax = 200;

    static JsonProperty[] Exact(JsonElement root, string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SnapshotInputException("body");
        try
        {
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length || !fields.All(f => properties.Any(p => p.Name == f)))
                throw new SnapshotInputException("body");
            return properties;
        }
        catch (InvalidOperationException) { throw new SnapshotInputException("body"); } // 孤立サロゲートの項目名
    }

    /// <summary>本文は <c>{operationId, reason}</c> だけ。理由は制御文字・孤立サロゲート不可、前後の空白を除いて1〜200字。</summary>
    public static SnapshotTakeInput ParseTake(JsonElement root)
    {
        var p = Exact(root, ["operationId", "reason"]);
        var id = p.Single(x => x.Name == "operationId").Value;
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty) throw new SnapshotInputException("operationId");
        var r = p.Single(x => x.Name == "reason").Value;
        if (r.ValueKind != JsonValueKind.String) throw new SnapshotInputException("reason");
        string reason;
        try { reason = r.GetString()!; }
        catch (InvalidOperationException) { throw new SnapshotInputException("body"); }
        if (!SiteSettingsEditRules.Clean(reason)) throw new SnapshotInputException("reason");
        reason = reason.Trim();
        var points = reason.EnumerateRunes().Count();
        if (points < 1 || points > ReasonMax) throw new SnapshotInputException("reason");
        return new(guid.ToString("D"), reason);
    }

    static bool LowerHex(string text, int length) => text.Length == length && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>本文は <c>{operationId, snapshotId, previewFingerprint}</c> だけ（T57 PR③a。ちょうどこの3項目）。operationId はGUID36字、snapshotId は32桁、previewFingerprint は64桁の小文字16進。</summary>
    public static RollbackReauthInput ParseRollbackReauth(JsonElement root)
    {
        var p = Exact(root, ["operationId", "snapshotId", "previewFingerprint"]);
        var id = p.Single(x => x.Name == "operationId").Value;
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty) throw new SnapshotInputException("operationId");
        var snapshot = p.Single(x => x.Name == "snapshotId").Value;
        if (snapshot.ValueKind != JsonValueKind.String || snapshot.GetString() is not { } sid || !LowerHex(sid, 32)) throw new SnapshotInputException("snapshotId");
        var fingerprint = p.Single(x => x.Name == "previewFingerprint").Value;
        if (fingerprint.ValueKind != JsonValueKind.String || fingerprint.GetString() is not { } fp || !LowerHex(fp, 64)) throw new SnapshotInputException("previewFingerprint");
        return new(guid.ToString("D"), sid, fp);
    }

    /// <summary>本文は <c>{snapshotId}</c> だけ。32桁の小文字16進。</summary>
    public static string ParsePreview(JsonElement root)
    {
        var p = Exact(root, ["snapshotId"]);
        var v = p[0].Value;
        if (v.ValueKind != JsonValueKind.String || v.GetString() is not { Length: 32 } id || !id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw new SnapshotInputException("snapshotId");
        return id;
    }
}

/// <summary>
/// イベント単位のスナップショットの一覧・手動取得・ロールバックのプレビュー（設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.5・5・7・8・11章、T57 PR②）。
/// 実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。<c>BackupSettings</c>（<c>SEM_BACKUP_DIRECTORY</c>）が未登録なら <c>Disabled</c>。
/// 権限は毎回DBで確認する（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者または当該イベントの担当管理者）。
/// 非担当・不明イベント・別イベントの snapshotId は区別せず同じ <c>NotFound</c>。
/// 一覧・プレビューは読み取りだけ（業務行・監査・ファイルを書かない）。手動取得はファイルを作り、検証済みになった後に監査 <c>EventSnapshotTaken</c> を書く
/// （<c>Id = "esn:" + H(操作者|イベント|operationId) + ":" + H(理由)</c> で冪等。理由・パス・名前は監査に書かない）。理由は <c>SnapshotMeta</c> にだけ残る。
/// ロールバックの実行は含めない。
/// </summary>
public sealed class EventSnapshotService(ApplicationDbContext db, TimeProvider clock, IServiceProvider services)
{
    public const string TakenAction = "EventSnapshotTaken";
    const string KeyPrefix = "esn:";
    const string TakenDetail = "手動スナップショットの取得";
    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    BackupSettings? Settings => services.GetService<BackupSettings>();

    /// <summary>権限の確認。Ok／Unauthorized／NotFound（非担当・不明イベントは同じ）／Failed。</summary>
    public async Task<SnapshotStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        try
        {
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return SnapshotStatus.Unauthorized;
            var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
            return e is null || !user.IsAdmin && !e.Admin ? SnapshotStatus.NotFound : SnapshotStatus.Ok;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return SnapshotStatus.Failed; }
    }

    /// <summary>ロールバックの再認証の束縛値（設計 3.4）。URLのイベントIDと本文の値から毎回作り直す。JSON配列で直列化してからSHA-256（小文字16進）。</summary>
    public static string RollbackBinding(string eventId, string snapshotId, string previewFingerprint, string operationId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "event-rollback/v1", eventId, snapshotId, previewFingerprint, operationId }))));

    /// <summary>
    /// ロールバックの再認証のoptionsを発行する（設計 3.5。③a：消費は実行API（③c）が <see cref="BoundActionReauthentication.ConsumeAsync"/> で行う）。<paramref name="locked"/> は失敗ロック中かの判定（429 reauth-locked）。
    /// 権限（担当管理者または全体管理者）は発行前とトランザクション内で確かめる。外れたら <c>NotFound</c>。<c>BackupSettings</c> が未登録なら <c>Disabled</c>。
    /// スナップショットの存在・指紋の一致はここでは確かめない（束縛に入っているので別の対象には使えない）。
    /// </summary>
    public async Task<SnapshotReauthResult> RollbackReauthOptionsAsync(AccountPasskeySession s, string eventId, RollbackReauthInput input, Func<bool> locked, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is null || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Disabled);
        if (locked()) return new(SnapshotStatus.Throttled, Code: "reauth-locked"); // 失敗ロック（設計 3.7）。発行より前
        try
        {
            var issued = await services.GetRequiredService<BoundActionReauthentication>().IssueAsync(s, BoundActionReauthentication.EventRollbackPurpose,
                RollbackBinding(eventId, input.SnapshotId, input.PreviewFingerprint, input.OperationId), ct, async c => await AuthorizeAsync(s, eventId, c) == SnapshotStatus.Ok);
            return issued.Status switch
            {
                BoundReauthStatus.Ok => new(SnapshotStatus.Ok, issued.OptionsJson, issued.ExpiresAt),
                BoundReauthStatus.Throttled => new(SnapshotStatus.Throttled, Code: "throttled"),
                _ => new(SnapshotStatus.NotFound)
            };
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or JsonException) { return new(SnapshotStatus.Failed); }
    }

    string LiveDb() => Path.GetFullPath(db.Database.GetDbConnection().DataSource);

    async Task<string[]> CurrentMigrationsAsync(CancellationToken ct) => (await db.Database.GetAppliedMigrationsAsync(ct)).Order(StringComparer.Ordinal).ToArray();

    SnapshotItem ToItem(EventSnapshotEntry e, string[] current, IReadOnlyDictionary<string, string> names) =>
        new(e.SnapshotId, e.Kind, e.At, e.Migrations.Order(StringComparer.Ordinal).SequenceEqual(current, StringComparer.Ordinal),
            e.Kind == "manual" ? SafeReason(e.Reason) : null,
            e.ActorId is not null && names.TryGetValue(e.ActorId, out var n) && n.Length > 0 ? n : null, e.Bytes);

    // ファイル内の理由は書込み時に検査済みだが、読むときにも制御文字・長さを確かめ、外れたものは出さない。
    static string? SafeReason(string? reason)
    {
        if (reason is null || !SiteSettingsEditRules.Clean(reason)) return null;
        var t = reason.Trim();
        return t.Length == 0 || t.EnumerateRunes().Count() > EventSnapshotRules.ReasonMax ? null : t;
    }

    async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string?> ids, CancellationToken ct)
    {
        var wanted = ids.Where(i => i is not null).Select(i => i!).Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0) return [];
        var rows = await db.Users.AsNoTracking().Where(u => wanted.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
        return rows.ToDictionary(x => x.Id, x => AuditDetailText.Name(x.DisplayName, ""), StringComparer.Ordinal);
    }

    public async Task<SnapshotListResult> ListAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is not { } settings || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Ok, new("disabled", [], false));
        try
        {
            var listed = await Task.Run(() => OperatingSystem.IsLinux() ? EventSnapshotStore.List(settings.Directory, eventId) : null, ct);
            if (listed is not { } l) return new(SnapshotStatus.Ok, new("unavailable", [], false));
            var current = await CurrentMigrationsAsync(ct);
            var names = await NamesAsync(l.Items.Select(i => i.ActorId), ct);
            var state = await Task.Run(() => OperatingSystem.IsLinux() && EventSnapshotStore.IsBusy(settings.Directory), ct) ? "busy" : "idle";
            return new(SnapshotStatus.Ok, new(state, l.Items.Select(i => ToItem(i, current, names)).ToArray(), l.Truncated));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or IOException) { return new(SnapshotStatus.Failed); }
    }

    /// <summary>手動取得。冪等：同じ操作者・イベント・operationId・理由の再送は再実行せず、記録済みとして返す。同じ operationId で理由が違えば <c>OperationConflict</c>。</summary>
    public async Task<SnapshotTakeResult> TakeAsync(AccountPasskeySession s, string eventId, SnapshotTakeInput input, Func<bool> allowNew, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is not { } settings || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Disabled);
        try
        {
            var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + input.OperationId) + ":";
            var key = prefix + H(input.Reason);
            var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
            var existing = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0 && a.Action == TakenAction).Select(a => a.Id).Take(2).ToListAsync(ct);
            if (existing.Count > 0) return existing.Contains(key) ? new(SnapshotStatus.Ok, Replayed: true) : new(SnapshotStatus.OperationConflict, "operationId");
            if (!allowNew()) return new(SnapshotStatus.Failed, "cooldown");

            var outcome = await EventSnapshotStore.TakeManualAsync(settings.Directory, LiveDb(), eventId, s.UserId, input.Reason, clock, ct: CancellationToken.None);
            switch (outcome.Stage)
            {
                case "ok": break;
                case "busy": return new(SnapshotStatus.Busy);
                case "unavailable": return new(SnapshotStatus.Unavailable);
                default: return new(SnapshotStatus.Failed, outcome.Stage); // 固定語の段階（space／copy／verify／mark／remnant-limit）
            }
            // 検証済みになった後に監査を書く（理由・パス・名前は書かない）。
            var at = clock.GetUtcNow().ToUnixTimeSeconds();
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = TakenAction, EntityId = eventId, At = at, Detail = TakenDetail });
            try { await db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); return new(SnapshotStatus.Failed, "audit"); }
            finally { db.ChangeTracker.Clear(); }
            var item = new SnapshotItem(EventSnapshotStore.SnapshotIdFor(outcome.Name!, eventId), "manual", at, true, null, null, outcome.Bytes);
            return new(SnapshotStatus.Ok, Item: item);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or IOException) { return new(SnapshotStatus.Failed); }
    }

    /// <summary>ロールバックの影響プレビュー。何も保存しない（ファイル・DB・監査を書かない）。別イベントの snapshotId・存在しないIDは <c>NotFound</c>。</summary>
    public async Task<SnapshotPreviewResult> PreviewAsync(AccountPasskeySession s, string eventId, string snapshotId, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is not { } settings || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Disabled);
        try
        {
            var entry = await Task.Run(() => OperatingSystem.IsLinux() ? EventSnapshotStore.Find(settings.Directory, eventId, snapshotId) : null, ct);
            if (entry is null) return new(SnapshotStatus.NotFound);
            var live = LiveDb();
            var result = await Task.Run(() => OperatingSystem.IsLinux() && EventSnapshotStore.VerifyFile(entry) ? EventRollbackPreview.Compute(entry, live, eventId) : new RollbackPreviewResult("failed"), ct);
            if (result.Status == "incompatible") return new(SnapshotStatus.Incompatible);
            if (result.Status != "ok") return new(SnapshotStatus.Failed);
            var names = await NamesAsync(new[] { entry.ActorId }, ct);
            return new(SnapshotStatus.Ok, ToItem(entry, await CurrentMigrationsAsync(ct), names), result);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or IOException) { return new(SnapshotStatus.Failed); }
    }
}
