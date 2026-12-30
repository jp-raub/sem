using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人宛てのサービス通知（イベントに属さないもの）の種類の一覧。種類ごとに、本人がオフにできるもの（<see cref="Kind.Always"/>＝false）と、
/// 本人確認・安全に関わるため常に送るもの（true。オフの行があっても送る）に分ける。既定はすべてオン（行なし＝オン＝現在の動作）。
/// 送信側は、オフにできる種類だけ <see cref="IsOffAsync"/>／<see cref="OptedOut"/> を見る。
/// </summary>
public static class ServiceNoticeKinds
{
    public sealed record Kind(string Id, string Name, string Timing, bool Always);

    /// <summary>招待の依頼の結果（受信箱）。招待の判断通知の DecisionNotificationKind と同じ値。</summary>
    public const string InvitationDecided = "InvitationDecided";

    public static readonly IReadOnlyList<Kind> All =
    [
        new(InvitationDecided, "招待の依頼の結果", "あなたが依頼した招待リンクが、承認または否認されたとき（受信箱）", false),
        new("AuthSignup", "登録のメールアドレス確認・登録の試みの知らせ", "登録の途中、または登録済みのメールアドレスで登録が試みられたとき（メール）", true),
        new("AuthPasskey", "パスキーの追加の確認・追加と削除の知らせ", "パスキーを追加・削除するとき（メール）", true),
        new("AuthEmail", "メールアドレスの変更の確認・変更の知らせ", "メールアドレスを変更するとき（メール。旧アドレスにも送る）", true),
        new("AuthRecovery", "パスキーの復旧の案内・完了の知らせ", "パスキーの復旧を始めたとき・完了したとき（メール・受信箱）", true),
        new("AccountDeletion", "アカウント削除の申請の結果", "あなたが申請したアカウントの削除が、否認されたとき（受信箱）", true),
    ];

    public static Kind? Find(string id) => All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));

    /// <summary>オフにできる種類で、本人がオフにしているか。常に送る種類は、行があっても false（送る）。</summary>
    public static async Task<bool> IsOffAsync(ApplicationDbContext db, string userId, string kind, CancellationToken ct)
        => Find(kind) is { Always: false } && await db.UserServiceNoticeOptOuts.AsNoTracking().AnyAsync(o => o.UserId == userId && o.Kind == kind, ct);
}

/// <summary>
/// あなたへの通知の「サービスの通知」と「端末」。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録される。
/// <c>GET /api/ui/service-notices</c>＝{notices:[{id,name,timing,always,enabled}]}。<c>POST</c>＝{kind,enabled}（オフにできる種類だけ。常に送る種類・未知の種類は400）。
/// <c>GET /api/ui/devices</c>＝{devices:[{deviceClass,browser,os,firstSeenAt,lastSeenAt,current}]}（本人の行だけ。IPアドレス・生のUser-Agentは返さない・保存しない）。
/// 通常セッションの本人だけ。キーは常にセッションの利用者で、他人を指定する入力はない。
/// </summary>
public static class ServiceNoticeEndpoints
{
    public const string NoticesRoute = "/api/ui/service-notices", DevicesRoute = "/api/ui/devices";
    const int BodyLimit = 1024;
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";

    public static void MapSemServiceNotices(this WebApplication app)
    {
        app.MapGet(NoticesRoute, async (HttpContext c) => { try { await ReadNotices(c); } catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { } }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet(DevicesRoute, async (HttpContext c) => { try { await ReadDevices(c); } catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { } }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost(NoticesRoute, async (HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings) => { try { await SaveNotice(c, antiforgery, settings); } catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { } }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool Allowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("service-notices:" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.NotificationDefaultsUserPermitLimit, o.Window);
    }

    static async Task<AccountPasskeySession?> Gate(HttpContext c)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return null; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return null; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return null;
        return session; // 読取は読取用の制限（IP別）だけ。保存（POST）だけ利用者別の回数も制限する
    }

    static async Task WriteNotices(HttpContext c, string userId)
    {
        var db = c.RequestServices.GetRequiredService<ApplicationDbContext>();
        var off = (await db.UserServiceNoticeOptOuts.AsNoTracking().Where(o => o.UserId == userId).Select(o => o.Kind).ToListAsync(c.RequestAborted)).ToHashSet(StringComparer.Ordinal);
        await c.Response.WriteAsJsonAsync(new
        {
            notices = ServiceNoticeKinds.All.Select(k => new { id = k.Id, name = k.Name, timing = k.Timing, always = k.Always, enabled = k.Always || !off.Contains(k.Id) })
        }, c.RequestAborted);
    }

    static async Task ReadNotices(HttpContext c)
    {
        var session = await Gate(c);
        if (session is null) return;
        await WriteNotices(c, session.UserId);
    }

    static async Task ReadDevices(HttpContext c)
    {
        var session = await Gate(c);
        if (session is null) return;
        var db = c.RequestServices.GetRequiredService<ApplicationDbContext>();
        var now = DeviceClassifier.Classify(c.Request.Headers.UserAgent.ToString());
        var rows = await db.AccountDevices.AsNoTracking().Where(d => d.UserId == session.UserId).OrderByDescending(d => d.LastSeenAt).Take(50).ToListAsync(c.RequestAborted);
        // プッシュの状況：この端末は自分の購読（セッション）で確かめられるので 有効／無効。ほかの行は、紐付いた購読が無ければ「無効」で確実、
        // あっても同じ分類の別の端末かもしれず区別できないので「不明」（間違った状況は出さない）。
        var linked = await db.PushDevices.AsNoTracking().Where(p => p.UserId == session.UserId && p.AccountDeviceId != null && p.SecurityStamp == session.Stamp
            && !db.RevokedAuthSessions.Any(r => r.TokenHash == p.SessionHash)).Select(p => new { p.AccountDeviceId, p.SessionHash }).ToListAsync(c.RequestAborted);
        await c.Response.WriteAsJsonAsync(new
        {
            devices = rows.Select(d =>
            {
                var current = d.DeviceClass == now.DeviceClass && d.Browser == now.Browser && d.Os == now.Os;
                var mine = linked.Where(p => p.AccountDeviceId == d.Id).ToList();
                var push = mine.Count == 0 ? "off" : current && mine.Any(p => p.SessionHash == session.SessionHash) ? "on" : "unknown";
                return new
                {
                    deviceClass = d.DeviceClass, browser = d.Browser, os = d.Os, firstSeenAt = d.FirstSeenAt, lastSeenAt = d.LastSeenAt,
                    current, push
                };
            })
        }, c.RequestAborted);
    }

    static async Task SaveNotice(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput);
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!Allowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var root = document.RootElement;
            var props = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Select(p => p.Name).ToArray() : [];
            if (props.Length != 2 || !props.Contains("kind") || !props.Contains("enabled")
                || root.GetProperty("kind").ValueKind != JsonValueKind.String || root.GetProperty("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            var kind = ServiceNoticeKinds.Find(root.GetProperty("kind").GetString() ?? "");
            if (kind is null || kind.Always) { await Error(c, StatusCodes.Status400BadRequest, "この通知は設定を変更できません。"); return; }
            var enabled = root.GetProperty("enabled").GetBoolean();
            var db = c.RequestServices.GetRequiredService<ApplicationDbContext>();
            var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
            try
            {
                if (enabled) await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"UserServiceNoticeOptOuts\" WHERE \"UserId\" = {session.UserId} AND \"Kind\" = {kind.Id}", c.RequestAborted);
                else await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"UserServiceNoticeOptOuts\" (\"UserId\", \"Kind\", \"ChangedAt\") VALUES ({session.UserId}, {kind.Id}, {now}) ON CONFLICT (\"UserId\", \"Kind\") DO UPDATE SET \"ChangedAt\" = excluded.\"ChangedAt\"", c.RequestAborted);
            }
            catch (Exception e) when (e is not OperationCanceledException) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }
            await WriteNotices(c, session.UserId);
        }
    }
}
