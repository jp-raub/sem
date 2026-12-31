using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Hosting;
namespace Sem.Web.Runtime;

/// <summary>
/// イベント単位のスナップショットのAPI（T57 PR②。UIは未接続・ロールバックの実行は含めない）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/events/{id}/snapshots</c>＝{state（disabled／unavailable／idle／busy）, snapshots[{snapshotId, kind（auto／manual／prerb）, at, restorable, reason, takenBy, bytes}], truncated}。
/// <c>POST /api/ui/events/{id}/snapshots</c>（{operationId, reason}）＝手動取得。200 completed／409 busy・operationId／429 cooldown／503 disabled・unavailable／500 failed。
/// <c>POST /api/ui/events/{id}/rollback-previews</c>（{snapshotId}）＝影響ユーザー一覧と previewFingerprint（何も保存しない）。409 incompatible（保存モデルの版が違う）。
/// <c>POST /api/ui/events/{id}/rollback-reauth-options</c>（{operationId, snapshotId, previewFingerprint}）＝ロールバックの再認証のoptions（T57 PR③a）。200 {options, expiresAt}／429（流量・未使用の上限）・reauth-locked／503 disabled。
/// <c>POST /api/ui/events/{id}/rollbacks</c>（{operationId, snapshotId, previewFingerprint, reason, checks[{key, changeHash}], credential}）＝ロールバックの実行（T57 PR③c）。
/// 200 {state:"completed", replayed, rollback:{…, notification:{state:"queued"｜"not-required"｜"not-connected"}}}（通知＝PR⑤。queued は積んだだけで送信済みではない。not-connected は積めておらず送られていない）／400（入力・checks・reauthentication）／409 busy・operationId・changed・incompatible・conflict・too-many-users・
/// reception-exists（受付の記録が1件でもあるイベントは戻せない。Q30=C。プレビューでも同じ409）／429／500 failed・space・copy・verify・mark・remnant-limit。
/// <c>EventRollbackExecuteEnabled</c>（既定 false）が false の間は、入力検査の後に不明イベントと同じ404（再認証のoptionsと実行の両方）。
/// 権限は担当管理者（そのイベント）または全体管理者だけ。それ以外・不明イベント・別イベントの snapshotId は区別せず同じ本文の404。未認証は401。権限は入力検査（400）より先に確認する。
/// 応答へメールアドレス・パス・ディレクトリ名・内部の秘密値・入力値を出さない（利用者は表示名と公開プロフィールのID <c>profileId</c> だけ）。no-store。
/// </summary>
public static class EventSnapshotEndpoints
{
    public const int BodyLimit = 2 * 1024;
    /// <summary>実行API（checks 最大2000件＋credential 最大50,000字）の本文上限。</summary>
    public const int RollbackBodyLimit = 512 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、スナップショットを扱う権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "スナップショットを処理できませんでした。時間をおいて再度お試しください。";
    const string Busy = "別のバックアップを実行中です。終わってから再度お試しください。";
    const string Cooldown = "このイベントのスナップショットは1分に1件までです。";
    const string Disabled = "バックアップ先が設定されていません。";
    const string Unavailable = "バックアップ先を使用できません。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直してください。";
    const string PublishedHidden = "このスナップショットの時点では、イベントは非表示でした。一度公開したイベントは非表示へ戻せないため、ロールバックできません。";
    const string Incompatible = "このスナップショットは、取ったあとに保存の形が変わったため戻せません。";
    const string ReceptionExists = "このイベントには受付（チェックイン）の記録があるため、ロールバックできません。";
    const string Reauthentication = "パスキーの再認証を確認できませんでした。もう一度お試しください。";
    const string Changed = "プレビューの後にイベントの状態が変わりました。もう一度プレビューを確認してください。";
    const string Conflict = "現在のイベントの内容と衝突するため、ロールバックできませんでした。";
    const string TooManyUsers = "影響を受ける人が多すぎるため、ロールバックできません。";
    const string Rolled = "ロールバックできませんでした。時間をおいて再度お試しください。";

    public static void MapSemEventSnapshots(this WebApplication app)
    {
        app.MapGet("/api/ui/events/{id}/snapshots", async (HttpContext c, string id, EventSnapshotService service) =>
        {
            try { await List(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/snapshots", async (HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Take(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/events/{id}/rollback-previews", async (HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Preview(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        // ロールバックの再認証のoptions発行（T57 PR③a）。実行API（…/rollbacks）は別PR。EventRollbackExecuteEnabled が false の間は不明イベントと同じ404。
        app.MapPost("/api/ui/events/{id}/rollback-reauth-options", async (HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await ReauthOptions(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        // ロールバックの実行（T57 PR③c）。EventRollbackExecuteEnabled（既定 false）が false の間は不明イベントと同じ404。
        app.MapPost("/api/ui/events/{id}/rollbacks", async (HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Rollback(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>保存値（Unconnected／Queued／NotRequired）を応答の語彙へ。未知の値は送られていない側（not-connected）。</summary>
    static string NotificationWire(string stored) => stored switch { EventRollbackRunner.NotificationQueued => "queued", EventRollbackRunner.NotificationNotRequired => "not-required", _ => "not-connected" };

    static async Task Write(HttpContext c, int status, object body)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(body, c.RequestAborted);
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-snapshot-" + kind + ":" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    /// <summary>権限だけの拒否（401／404／500）。通れば false。</summary>
    static async Task<bool> Reject(HttpContext c, SnapshotStatus status)
    {
        switch (status)
        {
            case SnapshotStatus.Ok: return false;
            case SnapshotStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case SnapshotStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object ItemBody(SnapshotItem i) => new { snapshotId = i.SnapshotId, kind = i.Kind, at = i.At, restorable = i.Restorable, reason = i.Reason, takenBy = i.TakenBy, bytes = i.Bytes };

    static async Task List(HttpContext c, string id, EventSnapshotService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "read", o.EventSnapshotReadUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ListAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new { state = r.View!.State, snapshots = r.View.Items.Select(ItemBody).ToArray(), truncated = r.View.Truncated }, c.RequestAborted);
    }

    static async Task<JsonDocument?> ReadBody(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, int limit = BodyLimit)
    {
        try { return await JsonPostBoundary.ReadAsync(c, settings, antiforgery, limit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return null;
        }
    }

    static async Task Take(HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        using var document = await ReadBody(c, antiforgery, settings);
        if (document is null) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "manual", o.EventSnapshotManualUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
        SnapshotTakeInput input;
        try { input = EventSnapshotRules.ParseTake(document.RootElement); }
        catch (SnapshotInputException e) { await WriteInvalid(c, e.Code); return; }
        catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
        // 同じイベントでは1分に1件（新しく作る場合だけ数える。同じ操作の再送は数えない）。
        var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var limiter = c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>();
        var r = await service.TakeAsync(session, id, input, () => limiter.TryEnter("event-snapshot-event:" + id, now, 1, o.Window), c.RequestAborted);
        switch (r.Status)
        {
            case SnapshotStatus.Ok:
                await Write(c, StatusCodes.Status200OK, new { state = "completed", replayed = r.Replayed, snapshot = r.Item is null ? null : ItemBody(r.Item) });
                break;
            case SnapshotStatus.Unauthorized: case SnapshotStatus.NotFound: await Reject(c, r.Status); break;
            case SnapshotStatus.Busy: await Write(c, StatusCodes.Status409Conflict, new { error = Busy, code = "busy" }); break;
            case SnapshotStatus.OperationConflict: await Write(c, StatusCodes.Status409Conflict, new { error = OperationConflict, code = "operationId" }); break;
            case SnapshotStatus.Disabled: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Disabled, code = "disabled" }); break;
            case SnapshotStatus.Unavailable: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Unavailable, code = "unavailable" }); break;
            case SnapshotStatus.Failed when r.Code == "cooldown": await Write(c, StatusCodes.Status429TooManyRequests, new { error = Cooldown, code = "cooldown" }); break;
            // 失敗を成功として返さない。固定語（段階）だけ。
            default: await Write(c, StatusCodes.Status500InternalServerError, new { error = Failed, code = r.Code is "space" or "copy" or "verify" or "mark" or "remnant-limit" or "audit" ? r.Code : "failed", state = "failed" }); break;
        }
    }

    static async Task Preview(HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        using var document = await ReadBody(c, antiforgery, settings);
        if (document is null) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "preview", o.EventRollbackPreviewUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
        string snapshotId;
        try { snapshotId = EventSnapshotRules.ParsePreview(document.RootElement); }
        catch (SnapshotInputException e) { await WriteInvalid(c, e.Code); return; }
        catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
        var r = await service.PreviewAsync(session, id, snapshotId, c.RequestAborted);
        switch (r.Status)
        {
            case SnapshotStatus.Ok:
                var p = r.Preview!;
                await Write(c, StatusCodes.Status200OK, new
                {
                    snapshot = ItemBody(r.Snapshot!), previewFingerprint = p.PreviewFingerprint, keptTables = p.KeptTables ?? [],
                    users = p.Users!.Select(u => new
                    {
                        key = u.Key, profileId = u.UserId, displayName = AuditDetailText.Name(u.DisplayName, "") is { Length: > 0 } n ? n : null, status = u.Status, change = u.Change,
                        before = u.Before.Select(SlotBody).ToArray(), after = u.After.Select(SlotBody).ToArray(), changeHash = u.ChangeHash
                    }).OrderBy(u => u.displayName is null).ThenBy(u => u.displayName, StringComparer.Ordinal).ThenBy(u => u.profileId, StringComparer.Ordinal).ToArray(),
                    counts = new
                    {
                        users = p.Counts!.Users, answersChangedUsers = p.Counts.AnswersChangedUsers, commentsAdded = p.Counts.CommentsAdded, commentsRemoved = p.Counts.CommentsRemoved,
                        commentsChanged = p.Counts.CommentsChanged, songsAdded = p.Counts.SongsAdded, songsRemoved = p.Counts.SongsRemoved
                    }
                });
                break;
            case SnapshotStatus.Unauthorized: case SnapshotStatus.NotFound: await Reject(c, r.Status); break;
            case SnapshotStatus.Incompatible: await Write(c, StatusCodes.Status409Conflict, new { error = Incompatible, code = "incompatible" }); break;
            case SnapshotStatus.ReceptionExists: await Write(c, StatusCodes.Status409Conflict, new { error = ReceptionExists, code = "reception-exists" }); break; // Q30=C
            case SnapshotStatus.PublishedHidden: await Write(c, StatusCodes.Status409Conflict, new { error = PublishedHidden, code = "published-hidden" }); break;
            case SnapshotStatus.Disabled: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Disabled, code = "disabled" }); break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    static async Task Rollback(HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        using var document = await ReadBody(c, antiforgery, settings, RollbackBodyLimit);
        if (document is null) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "run", o.EventRollbackRunUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
        RollbackExecuteRequest input;
        try { input = EventSnapshotRules.ParseRollback(document.RootElement); }
        catch (SnapshotInputException e) { await WriteInvalid(c, e.Code); return; }
        catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
        // 通知が無い期間は実行系を無効にする（不明イベントと同じ404。存在を出さない）。
        if (!o.EventRollbackExecuteEnabled) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
        var r = await service.RollbackAsync(session, id, input, c.RequestAborted);
        switch (r.Status)
        {
            case SnapshotStatus.Ok:
                var d = r.Done!;
                await Write(c, StatusCodes.Status200OK, new
                {
                    state = "completed", replayed = r.Replayed,
                    rollback = new
                    {
                        operationId = input.OperationId, at = d.AcceptedAt,
                        snapshot = new { snapshotId = d.SnapshotId, kind = d.SnapshotKind, at = d.SnapshotAt },
                        preRollback = new { snapshotId = d.PreRollbackSnapshotId, at = d.PreRollbackAt },
                        affectedUsers = d.AffectedUsers,
                        counts = new
                        {
                            users = d.Counts.Users, answersChangedUsers = d.Counts.AnswersChangedUsers, commentsAdded = d.Counts.CommentsAdded, commentsRemoved = d.Counts.CommentsRemoved,
                            commentsChanged = d.Counts.CommentsChanged, songsAdded = d.Counts.SongsAdded, songsRemoved = d.Counts.SongsRemoved
                        },
                        // 通知（PR⑤）：queued＝知らせ（受信箱・強制Push・メール）を積んだ（送信済みではない）／not-required＝宛先なし／not-connected＝積めていない（送られていない）。
                        notification = new { state = NotificationWire(d.NotificationState) }
                    }
                });
                break;
            case SnapshotStatus.Unauthorized: case SnapshotStatus.NotFound: await Reject(c, r.Status); break;
            case SnapshotStatus.Disabled: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Disabled, code = "disabled" }); break;
            case SnapshotStatus.Unavailable: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Unavailable, code = "unavailable" }); break;
            case SnapshotStatus.Throttled: await Write(c, StatusCodes.Status429TooManyRequests, new { error = Throttled, code = "reauth-locked" }); break;
            case SnapshotStatus.ReauthFailed: await Write(c, StatusCodes.Status400BadRequest, new { error = Reauthentication, code = "reauthentication" }); break;
            case SnapshotStatus.ChecksInvalid: await WriteInvalid(c, "checks"); break;
            case SnapshotStatus.Busy: await Write(c, StatusCodes.Status409Conflict, new { error = Busy, code = "busy" }); break;
            case SnapshotStatus.OperationConflict: await Write(c, StatusCodes.Status409Conflict, new { error = OperationConflict, code = "operationId" }); break;
            case SnapshotStatus.Incompatible: await Write(c, StatusCodes.Status409Conflict, new { error = Incompatible, code = "incompatible" }); break;
            case SnapshotStatus.ReceptionExists: await Write(c, StatusCodes.Status409Conflict, new { error = ReceptionExists, code = "reception-exists" }); break;
            case SnapshotStatus.PublishedHidden: await Write(c, StatusCodes.Status409Conflict, new { error = PublishedHidden, code = "published-hidden" }); break;
            case SnapshotStatus.Changed: await Write(c, StatusCodes.Status409Conflict, new { error = Changed, code = "changed" }); break;
            case SnapshotStatus.Conflict: await Write(c, StatusCodes.Status409Conflict, new { error = Conflict, code = "conflict" }); break;
            case SnapshotStatus.TooManyUsers: await Write(c, StatusCodes.Status409Conflict, new { error = TooManyUsers, code = "too-many-users" }); break;
            // 失敗を成功として返さない。固定語（段階）だけ。
            default: await Write(c, StatusCodes.Status500InternalServerError, new { error = Rolled, code = r.Code is "space" or "copy" or "verify" or "mark" or "remnant-limit" ? r.Code : "failed", state = "failed" }); break;
        }
    }

    static async Task ReauthOptions(HttpContext c, string id, EventSnapshotService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        using var document = await ReadBody(c, antiforgery, settings);
        if (document is null) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "reauth", o.EventRollbackReauthUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
        RollbackReauthInput input;
        try { input = EventSnapshotRules.ParseRollbackReauth(document.RootElement); }
        catch (SnapshotInputException e) { await WriteInvalid(c, e.Code); return; }
        catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
        // 通知が無い期間は実行系を無効にする（不明イベントと同じ404。存在を出さない）。
        if (!o.EventRollbackExecuteEnabled) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
        var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var gate = c.RequestServices.GetRequiredService<EventRollbackReauthLock>();
        var r = await service.RollbackReauthOptionsAsync(session, id, input, () => gate.IsLocked(session.UserId, now), c.RequestAborted);
        switch (r.Status)
        {
            case SnapshotStatus.Ok:
                using (var parsed = JsonDocument.Parse(r.OptionsJson!))
                    await Write(c, StatusCodes.Status200OK, new { options = parsed.RootElement.Clone(), expiresAt = r.ExpiresAt });
                break;
            case SnapshotStatus.Unauthorized: case SnapshotStatus.NotFound: await Reject(c, r.Status); break;
            case SnapshotStatus.Disabled: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Disabled, code = "disabled" }); break;
            case SnapshotStatus.Throttled when r.Code == "reauth-locked": await Write(c, StatusCodes.Status429TooManyRequests, new { error = Throttled, code = "reauth-locked" }); break;
            case SnapshotStatus.Throttled: await Error(c, StatusCodes.Status429TooManyRequests, Throttled); break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    static object SlotBody(Sem.Hosting.RollbackSlot s) => new { kind = s.Kind, song = Text(s.Song), part = Text(s.Part), phase = Text(s.Phase) };
    static string? Text(string? v) => v is null ? null : AuditDetailText.Name(v, "");

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static Task WriteInvalid(HttpContext c, string code) => Write(c, StatusCodes.Status400BadRequest, new { error = JsonPostBoundary.InvalidInput, code });
}
