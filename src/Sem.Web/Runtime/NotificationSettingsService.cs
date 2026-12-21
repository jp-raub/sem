using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>開催・曲準備・曲開始 × Push・メールの6つの設定値。</summary>
public readonly record struct NotificationFlags(bool PushOpening, bool PushPreparation, bool PushPartStart, bool MailOpening, bool MailPreparation, bool MailPartStart);

/// <summary>既定値の置き場（唯一）。表のDEFAULTにはしない（行なし＝この値。Q20=A：Push＝開催ON・準備ON・開始OFF／メール＝3種類ともOFF）。</summary>
public static class NotificationDefaults
{
    public static readonly NotificationFlags Value = new(PushOpening: true, PushPreparation: true, PushPartStart: false, MailOpening: false, MailPreparation: false, MailPartStart: false);
}

public enum NotificationSettingsStatus { Ok, Unauthorized, NotFound, Conflict, Failed }

/// <summary>保存後・読取後の設定。<c>Version</c> 0＝行なし（既定値をそのまま返している）。<c>CopiedFromDefaultAt</c> はイベント単位だけ（Unix秒）。</summary>
public sealed record NotificationSettingsView(NotificationFlags Flags, long Version, long? CopiedFromDefaultAt = null);
public sealed record NotificationSettingsResult(NotificationSettingsStatus Status, NotificationSettingsView? View = null, string? Code = null);
/// <summary>イベントごとの設定の読取結果。<c>Legacy</c>＝従来のイベント（行が1つもない）。<c>FromEvent</c>＝本人の行がある。行がなければ <c>Setting</c> は本人の現在の既定（Version 0）。<c>RuleOpening／RulePreparation</c>＝管理者のルールの ON／OFF。</summary>
public sealed record EventNotificationState(bool Legacy, NotificationSettingsView Setting, NotificationSettingsView Defaults, bool FromEvent, long? ChangedAt, bool RuleOpening, bool RulePreparation, string PartStartScope = PartStartScopes.PerSong);

/// <summary>曲の開始通知の範囲（T66）。PerSong＝曲ごとの指定がある曲だけ／All＝本人が担当する全曲（切替より後の実開始だけ）。</summary>
public static class PartStartScopes
{
    public const string PerSong = "PerSong", All = "All";
    public static bool Valid(string? v) => v is PerSong or All;
}
public sealed record EventNotificationResult(NotificationSettingsStatus Status, EventNotificationState? State = null);
public sealed record NotificationDefaultsInput(long ExpectedVersion, NotificationFlags Flags, string? PartStartScope = null);

public sealed class NotificationSettingsInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>入力検査。項目は expectedVersion と6つのbool（pushOpening・pushPreparation・pushPartStart・mailOpening・mailPreparation・mailPartStart）のちょうど7つ。過不足・重複・型違いは固定語で拒否し、入力値は返さない。</summary>
public static class NotificationSettingsRules
{
    static readonly string[] Fields = ["expectedVersion", "pushOpening", "pushPreparation", "pushPartStart", "mailOpening", "mailPreparation", "mailPartStart"];

    public static NotificationDefaultsInput Parse(JsonElement root) => Parse(root, allowScope: false);

    /// <summary>イベントごとの保存の本文：7項目に、任意で <c>partStartScope</c>（PerSong／All。省略なら今の範囲を変えない）を足せる（T66）。</summary>
    public static NotificationDefaultsInput ParseEvent(JsonElement root) => Parse(root, allowScope: true);

    static NotificationDefaultsInput Parse(JsonElement root, bool allowScope)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new NotificationSettingsInputException("body");
        var properties = root.EnumerateObject().ToArray();
        var hasScope = allowScope && properties.Any(p => p.Name == "partStartScope");
        var expectedCount = Fields.Length + (hasScope ? 1 : 0);
        if (properties.Length != expectedCount || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expectedCount ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new NotificationSettingsInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new NotificationSettingsInputException("expectedVersion");
        bool B(string name)
        {
            var kind = P(name).ValueKind;
            return kind is JsonValueKind.True or JsonValueKind.False ? kind == JsonValueKind.True : throw new NotificationSettingsInputException(name);
        }
        string? scope = null;
        if (hasScope)
        {
            var sv = P("partStartScope");
            scope = sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
            if (!PartStartScopes.Valid(scope)) throw new NotificationSettingsInputException("partStartScope");
        }
        return new(expected, new(B("pushOpening"), B("pushPreparation"), B("pushPartStart"), B("mailOpening"), B("mailPreparation"), B("mailPartStart")), scope);
    }
}

/// <summary>
/// 本人の通知の既定（<c>UserEventNotificationDefaults</c>）とイベントごとの設定（<c>EventNotificationSettings</c>）の読み書き（T64-1。画面は T62／T65）。通常セッションの本人だけ（毎回DBで確認）で、他人の行は読み書きしない（キーは常にセッションの利用者）。
/// 既定：行なし＝<see cref="NotificationDefaults.Value"/>・Version 0（行は作らない）。保存：BEGIN IMMEDIATE の1トランザクションで版を照合（期待版≠現在版は Conflict／version）し、行なしは INSERT（期待版0→Version 1）／行ありは <c>UPDATE ... WHERE Version = 期待版</c> の行数を確認（Version+1）。
/// イベント単位：<see cref="ReadEventAsync"/> は書かない（行がなければ本人の現在の既定を返す）。<see cref="SaveEventAsync"/> は新方式のイベントだけ版つきで保存する。<see cref="ResetEventSettingAsync"/>（デフォルトに戻す）は行を現在の既定で上書きする（版を照合）。
/// 見えないイベントと存在しないイベントは区別せず NotFound。監査行は作らない（本人の好みの変更で、管理者向けの履歴に載せない）。メール配信・イベント作成時のコピーはこのサービスの範囲外。
/// </summary>
public sealed class NotificationSettingsService(ApplicationDbContext db, TimeProvider clock)
{
    sealed class Abort(NotificationSettingsResult result) : Exception { public NotificationSettingsResult Result { get; } = result; }

    async Task<NotificationSettingsResult> InTransactionAsync(Func<Task<NotificationSettingsResult>> core, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の変更が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await core();
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct); // 失敗の詳細（SQL・値）は返さず記録もしない。
                return new(NotificationSettingsStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 通常セッションの再確認。無効・メール未確認・SecurityStamp不一致・失効済みは Unauthorized。
    async Task<bool> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct, Action<bool>? admin = null)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return false;
        admin?.Invoke(user.IsAdmin);
        return true;
    }

    internal static NotificationFlags Flags(UserEventNotificationDefault r) => new(r.PushOpening, r.PushPreparation, r.PushPartStart, r.MailOpening, r.MailPreparation, r.MailPartStart);
    static NotificationFlags Flags(EventNotificationSetting r) => new(r.PushOpening, r.PushPreparation, r.PushPartStart, r.MailOpening, r.MailPreparation, r.MailPartStart);

    async Task<NotificationFlags> CurrentDefaultAsync(string userId, CancellationToken ct)
    {
        var row = await db.Set<UserEventNotificationDefault>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == userId, ct);
        return row is null ? NotificationDefaults.Value : Flags(row);
    }

    // ---- 本人の既定 ----
    public async Task<NotificationSettingsResult> GetDefaultsAsync(AccountPasskeySession s, CancellationToken ct)
    {
        try
        {
            if (!await AuthorizeAsync(s, ct)) return new(NotificationSettingsStatus.Unauthorized);
            var row = await db.Set<UserEventNotificationDefault>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == s.UserId, ct);
            return new(NotificationSettingsStatus.Ok, row is null ? new(NotificationDefaults.Value, 0) : new(Flags(row), row.Version));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(NotificationSettingsStatus.Failed); }
        finally { db.ChangeTracker.Clear(); }
    }

    public Task<NotificationSettingsResult> SaveDefaultsAsync(AccountPasskeySession s, NotificationDefaultsInput input, CancellationToken ct) => InTransactionAsync(async () =>
    {
        if (!await AuthorizeAsync(s, ct)) throw new Abort(new(NotificationSettingsStatus.Unauthorized));
        var current = await db.Set<UserEventNotificationDefault>().AsNoTracking().Where(d => d.UserId == s.UserId).Select(d => new { d.Version }).SingleOrDefaultAsync(ct);
        var currentVersion = current?.Version ?? 0;
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version")); // 現在値は返さない（再読込を促す）
        var f = input.Flags; var now = clock.GetUtcNow().ToUnixTimeSeconds(); var next = currentVersion + 1; var userId = s.UserId;
        if (current is null)
            db.Set<UserEventNotificationDefault>().Add(new UserEventNotificationDefault { UserId = userId, PushOpening = f.PushOpening, PushPreparation = f.PushPreparation, PushPartStart = f.PushPartStart, MailOpening = f.MailOpening, MailPreparation = f.MailPreparation, MailPartStart = f.MailPartStart, Version = next, ChangedAt = now });
        else
        {
            var rows = await db.Set<UserEventNotificationDefault>().Where(d => d.UserId == userId && d.Version == currentVersion).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.PushOpening, f.PushOpening).SetProperty(d => d.PushPreparation, f.PushPreparation).SetProperty(d => d.PushPartStart, f.PushPartStart)
                .SetProperty(d => d.MailOpening, f.MailOpening).SetProperty(d => d.MailPreparation, f.MailPreparation).SetProperty(d => d.MailPartStart, f.MailPartStart)
                .SetProperty(d => d.Version, next).SetProperty(d => d.ChangedAt, now), ct);
            if (rows != 1) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version"));
        }
        if (await db.SaveChangesAsync(ct) != (current is null ? 1 : 0)) throw new Abort(new(NotificationSettingsStatus.Failed));
        db.ChangeTracker.Clear();
        return new(NotificationSettingsStatus.Ok, new(f, next));
    }, ct);

    // ---- イベントごとの設定 ----
    // イベントが本人に見えるか（見えない・存在しない・不整合は区別しない）。
    async Task<bool> VisibleAsync(string userId, bool isAdmin, string eventId, CancellationToken ct)
    {
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == eventId, ct);
        return ev is not null && NotificationReader.IsVisible(ev, userId, isAdmin, clock.GetUtcNow());
    }

    /// <summary>
    /// そのイベントの本人の設定の読取（書かない。T65 PR-3）。従来のイベント（行が1つもない）は <c>Legacy</c>＝true だけ。新方式で本人の行がなければ、本人の現在の既定をそのまま返す（<c>FromEvent</c>＝false・Version 0）。
    /// 管理者のルール（<c>EventPushRule</c>）の ON／OFF と、本人の現在の既定（「デフォルトに戻す」で何が変わるかの表示用）を添える。見えない／存在しないイベントは区別せず NotFound。
    /// </summary>
    public async Task<EventNotificationResult> ReadEventAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        try
        {
            var admin = false;
            if (!await AuthorizeAsync(s, ct, a => admin = a)) return new(NotificationSettingsStatus.Unauthorized);
            if (!await VisibleAsync(s.UserId, admin, eventId, ct)) return new(NotificationSettingsStatus.NotFound);
            var defaultRow = await db.Set<UserEventNotificationDefault>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == s.UserId, ct);
            var defaults = defaultRow is null ? new NotificationSettingsView(NotificationDefaults.Value, 0) : new(Flags(defaultRow), defaultRow.Version);
            var rules = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == eventId).ToDictionaryAsync(r => r.Kind, r => r.Enabled, ct);
            var ruleOpening = rules.GetValueOrDefault("OpeningReminder"); var rulePreparation = rules.GetValueOrDefault("SongPreparation");
            if (!await IsNewStyleAsync(eventId, ct)) return new(NotificationSettingsStatus.Ok, new(true, defaults, defaults, false, null, ruleOpening, rulePreparation));
            var row = await db.Set<EventNotificationSetting>().AsNoTracking().SingleOrDefaultAsync(r => r.EventId == eventId && r.UserId == s.UserId, ct);
            return new(NotificationSettingsStatus.Ok, row is null
                ? new(false, defaults, defaults, false, null, ruleOpening, rulePreparation)
                : new(false, new(Flags(row), row.Version, row.CopiedFromDefaultAt), defaults, true, row.ChangedAt, ruleOpening, rulePreparation, row.PartStartScope));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(NotificationSettingsStatus.Failed); }
        finally { db.ChangeTracker.Clear(); }
    }

    /// <summary>
    /// そのイベントの本人の設定の保存。新方式のイベントだけ（従来のイベントは Conflict／legacy）。版を照合し（不一致は Conflict／version。現在値は返さない）、行なしは期待版0のときだけ INSERT（Version 1・CopiedFromDefaultAt なし）、行ありは版つき UPDATE（CopiedFromDefaultAt は変えない）。
    /// </summary>
    public Task<NotificationSettingsResult> SaveEventAsync(AccountPasskeySession s, string eventId, NotificationDefaultsInput input, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var admin = false;
        if (!await AuthorizeAsync(s, ct, a => admin = a)) throw new Abort(new(NotificationSettingsStatus.Unauthorized));
        if (!await VisibleAsync(s.UserId, admin, eventId, ct)) throw new Abort(new(NotificationSettingsStatus.NotFound));
        if (!await IsNewStyleAsync(eventId, ct)) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "legacy"));
        var current = await db.Set<EventNotificationSetting>().AsNoTracking().Where(r => r.EventId == eventId && r.UserId == s.UserId).Select(r => new { r.Version, r.PartStartScope, r.PartStartScopeArmedAt, r.PartStartScopeArmedProgressVersion }).SingleOrDefaultAsync(ct);
        var currentVersion = current?.Version ?? 0;
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version"));
        var f = input.Flags; var now = clock.GetUtcNow().ToUnixTimeSeconds(); var next = currentVersion + 1; var userId = s.UserId;
        // 範囲：省略なら今のまま。All へ切り替えた時点を基準に記録し（遡及しない）、PerSong へ戻せば基準を消す。同じ範囲の再保存は基準を動かさない。
        var scope = input.PartStartScope ?? current?.PartStartScope ?? PartStartScopes.PerSong;
        var keep = current is not null && current.PartStartScope == scope;
        long? armedAt = keep ? current!.PartStartScopeArmedAt : scope == PartStartScopes.All ? now : null;
        long? armedProgress = keep ? current!.PartStartScopeArmedProgressVersion : scope == PartStartScopes.All ? await ProgressVersionAsync(eventId, ct) : null;
        if (current is null)
        {
            var created = New(eventId, userId, f, now); created.CopiedFromDefaultAt = null;
            created.PartStartScope = scope; created.PartStartScopeArmedAt = armedAt; created.PartStartScopeArmedProgressVersion = armedProgress;
            db.Set<EventNotificationSetting>().Add(created);
        }
        else
        {
            var rows = await db.Set<EventNotificationSetting>().Where(r => r.EventId == eventId && r.UserId == userId && r.Version == currentVersion).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.PushOpening, f.PushOpening).SetProperty(r => r.PushPreparation, f.PushPreparation).SetProperty(r => r.PushPartStart, f.PushPartStart)
                .SetProperty(r => r.MailOpening, f.MailOpening).SetProperty(r => r.MailPreparation, f.MailPreparation).SetProperty(r => r.MailPartStart, f.MailPartStart)
                .SetProperty(r => r.PartStartScope, scope).SetProperty(r => r.PartStartScopeArmedAt, armedAt).SetProperty(r => r.PartStartScopeArmedProgressVersion, armedProgress)
                .SetProperty(r => r.Version, next).SetProperty(r => r.ChangedAt, now), ct);
            if (rows != 1) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version"));
        }
        if (await db.SaveChangesAsync(ct) != (current is null ? 1 : 0)) throw new Abort(new(NotificationSettingsStatus.Failed));
        db.ChangeTracker.Clear();
        return new(NotificationSettingsStatus.Ok, new(f, next));
    }, ct);

    /// <summary>いまの進行の版（記録がなければ0）。「All」へ切り替えた時点の基準（その後の実開始だけを通知するため）。</summary>
    async Task<long> ProgressVersionAsync(string eventId, CancellationToken ct) =>
        await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct) ?? 0;

    /// <summary>新方式のイベントか。＝そのイベントの行が1つ以上ある（作成時のコピーが作る。T65）。従来のイベント（行が1つもない）には、遅延コピー・「デフォルトに戻す」でも行を作らない（作成済みのイベントは今の動作のまま）。</summary>
    async Task<bool> IsNewStyleAsync(string eventId, CancellationToken ct) => await db.Set<EventNotificationSetting>().AsNoTracking().AnyAsync(r => r.EventId == eventId, ct);

    /// <summary>イベントごとの行を、指定の値・時刻で作る（Version 1・CopiedFromDefaultAt＝時刻）。遅延コピーとイベント作成時のコピーが共有する。</summary>
    internal static EventNotificationSetting New(string eventId, string userId, NotificationFlags f, long now) => new()
    {
        EventId = eventId, UserId = userId, PushOpening = f.PushOpening, PushPreparation = f.PushPreparation, PushPartStart = f.PushPartStart,
        MailOpening = f.MailOpening, MailPreparation = f.MailPreparation, MailPartStart = f.MailPartStart, Version = 1, ChangedAt = now, CopiedFromDefaultAt = now
    };

    /// <summary>「デフォルトに戻す」：そのイベントの本人の行を、本人の現在の既定で上書きする。期待版が現在版と違えば Conflict（version）。行なしは期待版0のときだけ（遅延コピーと同じ結果）。</summary>
    public Task<NotificationSettingsResult> ResetEventSettingAsync(AccountPasskeySession s, string eventId, long expectedVersion, CancellationToken ct) => InTransactionAsync(async () =>
    {
        var admin = false;
        if (!await AuthorizeAsync(s, ct, a => admin = a)) throw new Abort(new(NotificationSettingsStatus.Unauthorized));
        if (!await VisibleAsync(s.UserId, admin, eventId, ct)) throw new Abort(new(NotificationSettingsStatus.NotFound));
        var current = await db.Set<EventNotificationSetting>().AsNoTracking().Where(r => r.EventId == eventId && r.UserId == s.UserId).Select(r => new { r.Version }).SingleOrDefaultAsync(ct);
        var currentVersion = current?.Version ?? 0;
        if (currentVersion != expectedVersion) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version"));
        if (current is null && !await IsNewStyleAsync(eventId, ct)) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "legacy"));
        var f = await CurrentDefaultAsync(s.UserId, ct); var now = clock.GetUtcNow().ToUnixTimeSeconds(); var userId = s.UserId; var next = currentVersion + 1;
        if (current is null) { db.Set<EventNotificationSetting>().Add(New(eventId, userId, f, now)); }
        else
        {
            var rows = await db.Set<EventNotificationSetting>().Where(r => r.EventId == eventId && r.UserId == userId && r.Version == currentVersion).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.PushOpening, f.PushOpening).SetProperty(r => r.PushPreparation, f.PushPreparation).SetProperty(r => r.PushPartStart, f.PushPartStart)
                .SetProperty(r => r.MailOpening, f.MailOpening).SetProperty(r => r.MailPreparation, f.MailPreparation).SetProperty(r => r.MailPartStart, f.MailPartStart)
                .SetProperty(r => r.PartStartScope, PartStartScopes.PerSong).SetProperty(r => r.PartStartScopeArmedAt, (long?)null).SetProperty(r => r.PartStartScopeArmedProgressVersion, (long?)null)
                .SetProperty(r => r.Version, next).SetProperty(r => r.ChangedAt, now).SetProperty(r => r.CopiedFromDefaultAt, (long?)now), ct);
            if (rows != 1) throw new Abort(new(NotificationSettingsStatus.Conflict, Code: "version"));
        }
        if (await db.SaveChangesAsync(ct) != (current is null ? 1 : 0)) throw new Abort(new(NotificationSettingsStatus.Failed));
        db.ChangeTracker.Clear();
        return new(NotificationSettingsStatus.Ok, new(f, next, now));
    }, ct);
}
