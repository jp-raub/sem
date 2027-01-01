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

public enum SnapshotStatus { Ok, Unauthorized, NotFound, Disabled, Unavailable, Busy, OperationConflict, Incompatible, Failed, Throttled, ReceptionExists, PublishedHidden, ReauthFailed, Changed, Conflict, ChecksInvalid, TooManyUsers }

/// <summary>1件の表示用の値。パス・ディレクトリ名は持たない。<see cref="At"/> はUNIX秒。<see cref="TakenBy"/> は現在の表示名（自動・不明は null）。</summary>
public sealed record SnapshotItem(string SnapshotId, string Kind, long At, bool Restorable, string? Reason, string? TakenBy, long Bytes);
public sealed record SnapshotListView(string State, IReadOnlyList<SnapshotItem> Items, bool Truncated);
public sealed record SnapshotListResult(SnapshotStatus Status, SnapshotListView? View = null);
public sealed record SnapshotTakeResult(SnapshotStatus Status, string? Code = null, SnapshotItem? Item = null, bool Replayed = false);
public sealed record RollbackReauthInput(string OperationId, string SnapshotId, string PreviewFingerprint);
public sealed record SnapshotReauthResult(SnapshotStatus Status, string? OptionsJson = null, DateTimeOffset ExpiresAt = default, string? Code = null);
/// <summary>ロールバック実行の入力（検証済み）。<see cref="Reason"/> は前後の空白を除いた1〜200コードポイント。<see cref="Credential"/> は秘密値（<c>ToString()</c>・ログへ出さない）。</summary>
public sealed record RollbackExecuteRequest(string OperationId, string SnapshotId, string PreviewFingerprint, string Reason, IReadOnlyList<RollbackCheck> Checks, string Credential)
{
    public override string ToString() => nameof(RollbackExecuteRequest);
}
public sealed record SnapshotRollbackResult(SnapshotStatus Status, string? Code = null, RollbackDone? Done = null, SnapshotItem? Snapshot = null, bool Replayed = false);
public sealed record SnapshotPreviewResult(SnapshotStatus Status, SnapshotItem? Snapshot = null, RollbackPreviewResult? Preview = null);

/// <summary>手動取得の検証済み入力。<see cref="Reason"/> は前後の空白を除いた1〜200コードポイント。</summary>
public sealed record SnapshotTakeInput(string OperationId, string Reason);
/// <summary>検査専用の差し込み（段階ごとの例外注入・トランザクション直前の変更）。製品では登録しない（登録がなければ何もしない）。</summary>
public sealed class EventRollbackStageHook { public Func<string, Task>? OnStage { get; set; } }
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

    public const int ChecksMax = 2000, CredentialMax = 50_000;

    /// <summary>
    /// 本文は <c>{operationId, snapshotId, previewFingerprint, reason, checks, credential}</c> だけ（T57 PR③c。ちょうどこの6項目）。<c>checks</c> は <c>{key（32桁16進）, changeHash（64桁16進）}</c> の配列で、
    /// 要素の項目はちょうど2つ・<c>key</c> の重複なし・最大2000件（外れたら <c>checks</c>）。<c>credential</c> は1〜50,000字の文字列。
    /// </summary>
    public static RollbackExecuteRequest ParseRollback(JsonElement root)
    {
        var p = Exact(root, ["operationId", "snapshotId", "previewFingerprint", "reason", "checks", "credential"]);
        JsonElement F(string n) => p.Single(x => x.Name == n).Value;
        var id = F("operationId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty) throw new SnapshotInputException("operationId");
        var snapshot = F("snapshotId");
        if (snapshot.ValueKind != JsonValueKind.String || snapshot.GetString() is not { } sid || !LowerHex(sid, 32)) throw new SnapshotInputException("snapshotId");
        var fingerprint = F("previewFingerprint");
        if (fingerprint.ValueKind != JsonValueKind.String || fingerprint.GetString() is not { } fp || !LowerHex(fp, 64)) throw new SnapshotInputException("previewFingerprint");
        var r = F("reason");
        if (r.ValueKind != JsonValueKind.String) throw new SnapshotInputException("reason");
        string reason;
        try { reason = r.GetString()!; }
        catch (InvalidOperationException) { throw new SnapshotInputException("body"); }
        if (!SiteSettingsEditRules.Clean(reason)) throw new SnapshotInputException("reason");
        reason = reason.Trim();
        var points = reason.EnumerateRunes().Count();
        if (points < 1 || points > ReasonMax) throw new SnapshotInputException("reason");
        var list = F("checks");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > ChecksMax) throw new SnapshotInputException("checks");
        var checks = new List<RollbackCheck>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new SnapshotInputException("checks");
            var props = item.EnumerateObject().ToArray();
            if (props.Length != 2 || props.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 2 || !props.Any(x => x.Name == "key") || !props.Any(x => x.Name == "changeHash")) throw new SnapshotInputException("checks");
            var key = props.Single(x => x.Name == "key").Value; var hash = props.Single(x => x.Name == "changeHash").Value;
            string? k, h;
            try { k = key.ValueKind == JsonValueKind.String ? key.GetString() : null; h = hash.ValueKind == JsonValueKind.String ? hash.GetString() : null; }
            catch (InvalidOperationException) { throw new SnapshotInputException("checks"); }
            if (k is null || h is null || !LowerHex(k, 32) || !LowerHex(h, 64) || !seen.Add(k)) throw new SnapshotInputException("checks");
            checks.Add(new(k, h));
        }
        var cred = F("credential");
        if (cred.ValueKind != JsonValueKind.String) throw new SnapshotInputException("credential");
        string credential;
        try { credential = cred.GetString()!; }
        catch (InvalidOperationException) { throw new SnapshotInputException("body"); }
        if (credential.Length < 1 || credential.Length > CredentialMax) throw new SnapshotInputException("credential");
        return new(guid.ToString("D"), sid, fp, reason, checks, credential);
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
/// ロールバックの実行（T57 PR③c。<see cref="RollbackAsync"/>）は検証順を設計 4.2 のとおりに行う：権限→冪等の事前照合→受付の有無（Q30）→失敗ロック→再認証の消費→スナップショット→
/// <see cref="EventRollbackRunner"/>（ロック・検証・事前照合・退避・1トランザクションの置き換え）。
/// </summary>
public sealed class EventSnapshotService(ApplicationDbContext db, TimeProvider clock, IServiceProvider services)
{
    public const string TakenAction = "EventSnapshotTaken";
    public const string RolledBackAction = "EventRolledBack";
    const string Jst = "M'月'd'日' HH:mm";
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

    SnapshotItem ToItem(EventSnapshotEntry e, IReadOnlyDictionary<string, string> names) =>
        new(e.SnapshotId, e.Kind, e.At, EventRollbackPreview.ShapeMatches(e, LiveDb()),
            e.Kind is "manual" or "prerb" ? SafeReason(e.Reason) : null,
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
            var names = await NamesAsync(l.Items.Select(i => i.ActorId), ct);
            var state = await Task.Run(() => OperatingSystem.IsLinux() && EventSnapshotStore.IsBusy(settings.Directory), ct) ? "busy" : "idle";
            return new(SnapshotStatus.Ok, new(state, l.Items.Select(i => ToItem(i, names)).ToArray(), l.Truncated));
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

    static string Sha(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    static string SnapshotLabel(string kind, long at) =>
        DateTimeOffset.FromUnixTimeSeconds(at).ToOffset(TimeSpan.FromHours(9)).ToString(Jst, System.Globalization.CultureInfo.InvariantCulture)
        + "（" + (kind switch { "auto" => "自動", "manual" => "手動", _ => "直前の退避" }) + "）";

    /// <summary>
    /// ロールバックの実行（設計 EVENT-ROLLBACK-EXECUTE-DESIGN 4.2）。検証順：権限→冪等の事前照合（再送は再認証を消費しない）→受付（チェックイン）の記録の有無（Q30=C。1件でもあれば拒否）→失敗ロック→
    /// 再認証の消費（束縛はURLと本文から作り直す）→スナップショット→<see cref="EventRollbackRunner"/>。再認証に失敗したら失敗ロック（<see cref="EventRollbackReauthLock"/>）に数える。
    /// 再認証を終えてから後は、要求の中断を無視して最後まで行う（半端に止めない）。
    /// </summary>
    public async Task<SnapshotRollbackResult> RollbackAsync(AccountPasskeySession s, string eventId, RollbackExecuteRequest req, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is not { } settings || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Disabled);
        try
        {
            var key = "erb:" + Sha(JsonSerializer.Serialize(new[] { s.UserId, eventId, req.OperationId }));
            var requestHash = Sha(JsonSerializer.Serialize(new object[] { req.SnapshotId, req.PreviewFingerprint, req.Reason, req.Checks.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new[] { x.Key, x.ChangeHash }).ToArray() }));
            // 7：冪等の事前照合（同じ内容の再送は保存済みの結果。再認証は求めない・消費しない）。
            var existing = await db.EventRollbackOperations.AsNoTracking().Where(x => x.Id == key).SingleOrDefaultAsync(ct);
            if (existing is not null)
            {
                if (existing.ActorId != s.UserId || existing.RequestHash != requestHash) return new(SnapshotStatus.OperationConflict, "operationId");
                // M2：実行は成功したが知らせを積めなかった（Unconnected）操作は、同じ operationId の再送で、保存済みの影響者一覧から知らせを積み直す（再認証・影響の再計算なし。Unconnected 以外では何もしない）。
                if (existing.NotificationState == EventRollbackRunner.NotificationUnconnected && existing.EventId == eventId && OperatingSystem.IsLinux())
                {
                    var hook0 = services.GetService<EventRollbackStageHook>()?.OnStage;
                    var requeued = await Task.Run(() => new EventRollbackRunner(clock, hook0, notifier: (c, tx, r, token) => EventRollbackNotice.NotifyAsync(services, c, tx, r, token)).RequeueNoticeAsync(LiveDb(), existing.Id, eventId, s.UserId), CancellationToken.None);
                    if (requeued is not null) existing.NotificationState = requeued;
                }
                var replay = EventRollbackRunner.DoneFromRow(existing.Id, existing.AcceptedAt, existing.SnapshotId, existing.SnapshotKind, existing.SnapshotAt, existing.PreRollbackSnapshotId, existing.PreRollbackAt, existing.AffectedUsers, existing.NotificationState, existing.ResultJson);
                return new(SnapshotStatus.Ok, Done: replay, Replayed: true);
            }
            // Q30=C：受付（チェックイン）の記録が1件でもあれば、再認証を消費する前に拒否する。
            if (await db.EventReceptions.AsNoTracking().AnyAsync(r => r.EventId == eventId, ct)) return new(SnapshotStatus.ReceptionExists, "reception-exists");
            // 公開済みのイベントを非表示へ戻す状態へは戻さない（再認証を消費する前に拒否する）。
            if (Settings is { } hs && OperatingSystem.IsLinux() && await Task.Run(() => EventSnapshotStore.Find(hs.Directory, eventId, req.SnapshotId), ct) is { } pe && await WouldHidePublishedAsync(pe, eventId, ct)) return new(SnapshotStatus.PublishedHidden, "published-hidden");
            // 8：失敗ロック。9：再認証の消費・検証（成功してから先へ進む。失敗は理由を区別せず数える）。
            var gate = services.GetRequiredService<EventRollbackReauthLock>();
            var now = clock.GetUtcNow();
            if (gate.IsLocked(s.UserId, now)) return new(SnapshotStatus.Throttled, "reauth-locked");
            var consumed = await services.GetRequiredService<BoundActionReauthentication>().ConsumeAsync(s, BoundActionReauthentication.EventRollbackPurpose,
                RollbackBinding(eventId, req.SnapshotId, req.PreviewFingerprint, req.OperationId), req.Credential, ct);
            if (!consumed) { gate.RecordFailure(s.UserId, clock.GetUtcNow()); return new(SnapshotStatus.ReauthFailed, "reauthentication"); }

            // ここから先は中断しない。
            var entry = await Task.Run(() => OperatingSystem.IsLinux() ? EventSnapshotStore.Find(settings.Directory, eventId, req.SnapshotId) : null, CancellationToken.None);
            if (entry is null) return new(SnapshotStatus.NotFound);
            var input = new RollbackExecuteInput(key, requestHash, eventId, new RollbackActor(s.UserId, s.Stamp, s.SessionHash), req.Reason, req.PreviewFingerprint, req.Checks, SnapshotLabel(entry.Kind, entry.At));
            var hook = services.GetService<EventRollbackStageHook>()?.OnStage;
            var live = LiveDb();
            var run = await Task.Run(() => OperatingSystem.IsLinux() ? new EventRollbackRunner(clock, hook, notifier: (c, tx, req, token) => EventRollbackNotice.NotifyAsync(services, c, tx, req, token)).RunAsync(settings.Directory, live, entry, input, BackupRetention.DefaultRemnantLimit, BackupRetention.DefaultManualRetentionDays)
                : Task.FromResult(new RollbackRunResult("failed")), CancellationToken.None);
            return run.Status switch
            {
                "ok" => new(SnapshotStatus.Ok, Done: run.Done, Replayed: run.Replayed),
                "busy" => new(SnapshotStatus.Busy),
                "unavailable" => new(SnapshotStatus.Unavailable),
                "notfound" => new(SnapshotStatus.NotFound),
                "incompatible" => new(SnapshotStatus.Incompatible),
                "changed" => new(SnapshotStatus.Changed, "changed"),
                "checks" => new(SnapshotStatus.ChecksInvalid, "checks"),
                "too-many-users" => new(SnapshotStatus.TooManyUsers, "too-many-users"),
                "reception-exists" => new(SnapshotStatus.ReceptionExists, "reception-exists"),
                "operationId" => new(SnapshotStatus.OperationConflict, "operationId"),
                "conflict" => new(SnapshotStatus.Conflict, "conflict"),
                var other => new(SnapshotStatus.Failed, other is "verify" or "space" or "copy" or "mark" or "remnant-limit" ? other : "failed"),
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 想定外（UnauthorizedAccessException など）も固定語の失敗に丸める。例外本文・パスはログへ出さない（段階だけを標準エラーへ）。
            Console.Error.WriteLine("SEM_EVENT_ROLLBACK_FAILED stage=service");
            return new(SnapshotStatus.Failed, "failed");
        }
    }


    /// <summary>
    /// 公開済みのイベントを、ロールバックで非表示へ戻さない（QNT40補足・QTT13）。いまの有効フェーズが非表示でなく、スナップショットの状態（フェーズ・手動上書き・開催日時）を
    /// いまの時刻で判定すると非表示になるなら拒否する。すでに非表示のイベントは対象外。判定できない（行がない・読めない）ときは、ここでは拒否せず実行側の検査に任せる。
    /// </summary>
    async Task<bool> WouldHidePublishedAsync(EventSnapshotEntry entry, string eventId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var live = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).SingleOrDefaultAsync(e => e.Id == eventId, ct);
        if (live is null || EventListReader.Effective(live, now) is not { } liveEffective || liveEffective.Kind == "Hidden") return false;
        var restored = await Task.Run(() => ReadSnapshotEvent(entry.FilePath, eventId), ct);
        return restored is not null && EventListReader.Effective(restored, now) is { Kind: "Hidden" };
    }
    static SessionEvent? ReadSnapshotEvent(string file, string eventId)
    {
        try
        {
            if (new FileInfo(file).LinkTarget is not null) return null;
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(file).AbsoluteUri, Mode = SqliteOpenMode.ReadOnly, ForeignKeys = false }.ToString());
            c.Open();
            SessionEvent? e = null;
            var hasView = false;
            using (var pr = c.CreateCommand()) { pr.CommandText = "SELECT COUNT(*) FROM pragma_table_info('SessionEvents') WHERE name = 'ViewAfterRecruitment'"; hasView = Convert.ToInt64(pr.ExecuteScalar()) > 0; }
            using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT \"Id\", \"ScheduledDate\", \"PlannedEndAt\", \"ManualPhaseOverride\"" + (hasView ? ", \"ViewAfterRecruitment\"" : "") + " FROM \"SessionEvents\" WHERE \"Id\" = $e";
                q.Parameters.AddWithValue("$e", eventId);
                using var r = q.ExecuteReader();
                if (r.Read()) e = new SessionEvent { Id = r.GetString(0), ScheduledDate = r.GetString(1), PlannedEndAt = r.IsDBNull(2) ? null : r.GetString(2), ManualPhaseOverride = r.GetInt64(3) != 0, ViewAfterRecruitment = hasView && r.GetInt64(4) != 0 };
            }
            if (e is null) return null;
            using var q2 = c.CreateCommand();
            q2.CommandText = "SELECT \"Id\", \"EventId\", \"Kind\", \"Name\", \"MaxPicks\", \"ActivateAt\", \"DeactivateAt\", \"IsActive\", \"SortOrder\", \"DeletedAt\" FROM \"Phases\" WHERE \"EventId\" = $e";
            q2.Parameters.AddWithValue("$e", eventId);
            using var r2 = q2.ExecuteReader();
            while (r2.Read())
                e.Phases.Add(new EventPhase { Id = r2.GetString(0), EventId = r2.GetString(1), Kind = r2.GetString(2), Name = r2.GetString(3), MaxPicks = (int)r2.GetInt64(4),
                    ActivateAt = r2.IsDBNull(5) ? null : r2.GetString(5), DeactivateAt = r2.IsDBNull(6) ? null : r2.GetString(6), IsActive = r2.GetInt64(7) != 0, SortOrder = (int)r2.GetInt64(8), DeletedAt = r2.IsDBNull(9) ? null : r2.GetString(9) });
            return e;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException or UriFormatException) { return null; }
    }

    /// <summary>ロールバックの影響プレビュー。何も保存しない（ファイル・DB・監査を書かない）。別イベントの snapshotId・存在しないIDは <c>NotFound</c>。</summary>
    public async Task<SnapshotPreviewResult> PreviewAsync(AccountPasskeySession s, string eventId, string snapshotId, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, eventId, ct);
        if (auth != SnapshotStatus.Ok) return new(auth);
        if (Settings is not { } settings || !OperatingSystem.IsLinux()) return new(SnapshotStatus.Disabled);
        try
        {
            // Q30=C：受付（チェックイン）の記録が1件でもあるイベントはロールバックできない。実行より前（プレビューの時点）で示す。
            if (await db.EventReceptions.AsNoTracking().AnyAsync(r => r.EventId == eventId, ct)) return new(SnapshotStatus.ReceptionExists);
            var entry = await Task.Run(() => OperatingSystem.IsLinux() ? EventSnapshotStore.Find(settings.Directory, eventId, snapshotId) : null, ct);
            if (entry is null) return new(SnapshotStatus.NotFound);
            if (await WouldHidePublishedAsync(entry, eventId, ct)) return new(SnapshotStatus.PublishedHidden);
            var live = LiveDb();
            var result = await Task.Run(() => OperatingSystem.IsLinux() && EventSnapshotStore.VerifyFile(entry) ? EventRollbackPreview.Compute(entry, live, eventId) : new RollbackPreviewResult("failed"), ct);
            if (result.Status == "incompatible") return new(SnapshotStatus.Incompatible);
            if (result.Status != "ok") return new(SnapshotStatus.Failed);
            var names = await NamesAsync(new[] { entry.ActorId }, ct);
            return new(SnapshotStatus.Ok, ToItem(entry, names), result);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or IOException) { return new(SnapshotStatus.Failed); }
    }
}
