#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者（または全体管理者）によるイベント概要の保存API（POST /api/ui/events/{id}/overview。WP09 PR②）の検査。</summary>
static class OverviewChecks
{
    const string Sentinel = "SENTINEL-OVERVIEW-SAVE-5b1c";
    // 保存済みの原文（秒・ミリ秒・+09:00）。未変更の日時は、同じ時刻を表す別表記で送られても原文のまま残る。
    const string StoredStart = "2031-01-02T13:00:30.123+09:00", StoredOpens = "2031-01-02T12:00:00+09:00";
    const string SameStart = "2031-01-02T04:00:30.1230000+00:00", SameOpens = "2031-01-02T03:00:00.0000000+00:00";

    static string Path(string id) => $"/api/ui/events/{id}/overview";
    static string EditorPath(string id) => $"/api/ui/events/{id}/overview/editor";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    /// <summary>同時保存の失敗時の診断：状態コードごとの件数、200/409以外の応答本文（最大3件）、この同時保存の間に記録された例外の種類と件数（型と1行目のメッセージだけ。合成データだけ）。</summary>
    static string ConcurrencyDiagnose(IEnumerable<Resp> responses, CaptureLogs logs, int logsBefore)
    {
        var list = responses.ToArray();
        var byCode = string.Join(",", list.GroupBy(r => r.Code).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}"));
        var bodies = string.Join(" | ", list.Where(r => r.Code is not (200 or 409)).Select(r => r.Body.Length > 200 ? r.Body[..200] : r.Body).Take(3));
        // 例外の型と1行目のメッセージだけを拾う（例：Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 5: 'database is locked'.）。
        var errors = logs.Lines.Skip(logsBefore).Select(l => l.Split('\n').FirstOrDefault(x => x.Contains("Exception (0x", StringComparison.Ordinal) || x.Contains("Exception:", StringComparison.Ordinal)))
            .OfType<string>().Select(x => x.Trim()).ToArray();
        var kinds = string.Join(" | ", errors.GroupBy(x => x.Length > 200 ? x[..200] : x).Select(g => $"{g.Count()}件：{g.Key}").Take(3));
        return $"状態={byCode}" + (bodies.Length > 0 ? $"・失敗応答={bodies}" : "") + (errors.Length > 0 ? $"・例外ログ={kinds}" : "・例外ログなし");
    }

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    // 概要の保存が触れてはならない行（イベント全体・フェーズ・担当・画像・観覧者）の指紋。
    static async Task<string> Untouched(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).Where(x => x.Id == id).SingleAsync();
        return JsonSerializer.Serialize(new object?[]
        {
            e.PhaseKind, e.ManualPhaseOverride, e.ImportHistoryKnown, e.HasEverRegistrationPhase, e.CreatedAt, e.DefaultPrepSeconds, e.RoundStarts, e.ClockFormat, e.DurationFormat, e.SongIcon, e.PlannedEndAt,
            e.Phases.OrderBy(p => p.Id).Select(p => new object?[] { p.Id, p.Kind, p.Name, p.MaxPicks, p.ActivateAt, p.DeactivateAt, p.IsActive, p.SortOrder, p.DeletedAt }),
            await d.EventAdmins.AsNoTracking().Where(a => a.EventId == id).OrderBy(a => a.UserId).Select(a => new { a.UserId, a.GrantedAt }).ToListAsync(),
            await d.EventHeaderImages.AsNoTracking().Where(i => i.EventId == id).Select(i => new { Len = i.Data.Length, i.Width, i.Height }).ToListAsync(),
            await d.EventSpectators.AsNoTracking().Where(s => s.EventId == id).OrderBy(s => s.UserId).Select(s => new { s.UserId, s.RegisteredAt, s.RegisteredBy }).ToListAsync(),
        });
    });
    static async Task<string> RowOf(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == id);
        var t = await d.EventThemePreferences.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == id);
        return JsonSerializer.Serialize(new object?[] { e.Title, e.ScheduledDate, e.OpensAt, e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, e.RowVersion, t?.ThemeId, t?.Mode, t?.RowVersion });
    });

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の概要 " + id, Location = "合成会場", LocationUrl = "", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = StoredStart, OpensAt = StoredOpens, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases =
            [
                new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }
            ],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static Dictionary<string, object?> Body(long version, long themeVersion, Action<Dictionary<string, object?>>? change = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["expectedVersion"] = version, ["expectedThemeVersion"] = themeVersion, ["title"] = "保存後の題名", ["scheduledDate"] = SameStart, ["opensAt"] = SameOpens,
            ["location"] = "保存後の会場", ["locationUrl"] = "https://example.invalid/map", ["icon"] = "🎸", ["capacity"] = null, ["descriptionFormat"] = "markdown",
            ["description"] = "# 見出し\n\n本文\t(タブ)\r\n次行", ["announcementMessage"] = "保存後のお知らせ\n2行目", ["themeId"] = null, ["mode"] = null, ["selfReleaseAllowed"] = false, ["waitlistEnabled"] = false, ["waitlistDeadline"] = null
        };
        change?.Invoke(body);
        return body;
    }

    static async Task<(long Version, long ThemeVersion)> Ver(Client c, string id)
    {
        var r = await c.Get(EditorPath(id));
        if (r.Code != 200) throw new Exception("検査失敗: 編集用読取 " + r.Code);
        return (r.Json().GetProperty("version").GetInt64(), r.Json().GetProperty("themeVersion").GetInt64());
    }

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("ov-admin", admin: true);
        var manager = await h.SeedUser("ov-manager");
        var other = await h.SeedUser("ov-other");
        var general = await h.SeedUser("ov-general");
        var spec1 = await h.SeedUser("ov-spec1"); var spec2 = await h.SeedUser("ov-spec2");
        const string E1 = "ov-e1", E2 = "ov-e2", E3 = "ov-e3-broken";
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other); await SeedEvent(h, E3, manager);
        await h.Db(async d =>
        {
            d.EventHeaderImages.Add(new EventHeaderImage { EventId = E1, Data = [1, 2, 3, 4, 5, 6, 7, 8], Width = 1, Height = 1 });
            foreach (var s in new[] { spec1, spec2 }) d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = s.Id, RegisteredAt = "2026-01-01T00:00:00Z", RegisteredBy = s.Id });
            // E3は有効なフェーズが無い（読取側が表示できない不整合）。
            d.Phases.RemoveRange(d.Phases.Where(p => p.EventId == E3 && p.Kind == "Hidden")); await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (m, mSession) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var rowBefore = await RowOf(h, E1);
        Check((await anon.Post(Path(E1), Body(1, 0))).Code == 401, "未認証の保存は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path(E1), Body(1, 0))).Code == 403, "限定Cookie(" + kind + ")の保存は403（担当管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("ov-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath(E1))).Code == 200, "（前提）通常セッションの全体管理者は編集用読取できる");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path(E1), Body(1, 0))).Code == 401, "失効後の保存は401");
        var stamp = await h.SeedUser("ov-stamp", admin: true); var (stampClient, _) = await h.Login(stamp);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamp.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampClient.Post(Path(E1), Body(1, 0))).Code == 401, "SecurityStamp変更後は401");
        var suspended = await h.SeedUser("ov-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath(E1))).Code == 200, "（前提）担当管理者は編集用読取できる");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspended.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        var susp = await sc.Post(Path(E1), Body(1, 0));
        Check(susp.Code == 401, "停止中の担当管理者は401 " + susp.Code + susp.Body);
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        // 非担当（他イベントの管理者・一般利用者・権限の外れた全体管理者）と不明IDは区別せず同じ404。入力検査（400）の結果も返さない。
        var demoted = await h.SeedUser("ov-demoted", admin: true); var (dc, _) = await h.Login(demoted);
        Check((await dc.Get(EditorPath(E1))).Code == 200, "（前提）全体管理者は担当なしでも対象を読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var notFound = new[] { await o.Post(Path(E1), Body(1, 0)), await g.Post(Path(E1), Body(1, 0)), await m.Post(Path("missing-event"), Body(1, 0)), await dc.Post(Path(E1), Body(1, 0)),
            await o.Post(Path(E1), Body(1, 0, b => b["title"] = "")), await g.Post(Path(E1), new { }) };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1, "他イベントの管理者・一般利用者・権限の外れた管理者・不明IDは同じ404（本文も同一）。検査結果の400も返さない");
        var ownHidden = await m.Post(Path(E3), Body(1, 0));
        Check(ownHidden.Code == 422, "有効なフェーズが無い（読取側が表示できない）イベントは422");
        Check(Diff(before, await Counts(h)) == "" && rowBefore == await RowOf(h, E1), "拒否された要求では何も書かない");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = other.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), Body(1, 0, b => b["title"] = ""))).Code == 400, "担当に加わると検査結果（400）を返す");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == other.Id && x.EventId == E1)); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), Body(1, 0))).Code == 404, "担当を外すと（古いセッションでも）即時に404");

        // ---- 読取DTOの版（編集用だけ） ---------------------------------------------------------------------
        var ed = await m.Get(EditorPath(E1));
        Check(ed.Code == 200 && ed.Json().GetProperty("version").GetInt64() == 1 && ed.Json().GetProperty("themeVersion").GetInt64() == 0, "編集用読取は概要の版（1）と配色の版（行なし＝0）を返す");
        Check(ed.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["actorId", "announcementMessage", "capacity", "choices", "color", "description", "descriptionFormat", "descriptionHtml", "eventId", "hasHeader", "icon", "location", "locationUrl", "mode", "opensAt", "participantCount", "scheduledDate", "selfReleaseAllowed", "themeVersion", "title", "version", "waitlistDeadline", "waitlistEnabled"]), "編集用DTOのキー集合（version・themeVersionを含む）");
        Check(ed.Json().GetProperty("participantCount").GetInt32() == 2 && ed.Json().GetProperty("scheduledDate").GetString() == SameStart, "参加人数と開始日時（明示UTC）");
        var detail = await m.Get($"/api/ui/events/{E1}");
        Check(detail.Code == 200 && !detail.Json().EnumerateObject().Any(p => p.Name.Contains("ersion", StringComparison.OrdinalIgnoreCase)) && !(await m.Get("/api/ui/events")).Body.Contains("ersion"), "詳細・一覧のDTOには版を出さない");

        // ---- 正常系：担当管理者の保存 ---------------------------------------------------------------------
        var c0 = await Counts(h); var u0 = await Untouched(h, E1); var e2Before = await RowOf(h, E2);
        var ok = await m.Post(Path(E1), Body(1, 0));
        Check(ok.Code == 200 && ok.Json().GetProperty("version").GetInt64() == 2 && ok.Json().GetProperty("themeVersion").GetInt64() == 0, "保存は200で概要の版+1・配色は行なしのまま");
        Check(ok.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["announcementMessage", "capacity", "description", "descriptionFormat", "icon", "location", "locationUrl", "mode", "opensAt", "scheduledDate", "selfReleaseAllowed", "themeId", "themeVersion", "title", "version", "waitlistDeadline", "waitlistEnabled"]) &&
              ok.Json().GetProperty("title").GetString() == "保存後の題名" && ok.Json().GetProperty("scheduledDate").GetString() == SameStart, "成功応答は最新の版と保存後の値");
        Check(Diff(c0, await Counts(h)) == "Audits:+1,EventChangeNotices:+1", "増えた表は Audits と、会場が変わったことによる変更通知の送信待ち（EventChangeNotices）だけ（配色が継承のままなら行を作らない）");
        await h.Db(async d =>
        {
            var n = await d.EventChangeNotices.AsNoTracking().SingleAsync(x => x.EventId == E1);
            Check(n.BaseLocation == "合成会場" && n.BaseScheduledDate == StoredStart && n.BaseOpensAt == StoredOpens && n.LastChangedAt == h.Clock.Now.ToUnixTimeSeconds(), "変更通知の送信待ちは、保存前の会場・日時と保存した時刻を記録");
        });
        await h.Db(async d =>
        {
            var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1);
            Check(e.Title == "保存後の題名" && e.Location == "保存後の会場" && e.LocationUrl == "https://example.invalid/map" && e.Icon == "🎸" && e.Capacity is null && e.DescriptionFormat == "markdown", "概要の各列を保存");
            Check(e.Description == "# 見出し\n\n本文\t(タブ)\r\n次行" && e.AnnouncementMessage == "保存後のお知らせ\n2行目", "概要・お知らせは原文のまま（改行・タブを保つ）");
            Check(e.ScheduledDate == StoredStart && e.OpensAt == StoredOpens, "未変更の日時は保存済みの原文のまま（秒・ミリ秒・offset表記を失わない）");
            Check(e.RowVersion == 2, "概要の版は+1");
            var audit = await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "EventOverviewSaved");
            Check(audit.Action == "EventOverviewSaved" && audit.ActorId == manager.Id && audit.EntityId == E1 && audit.At == h.Clock.Now.ToUnixTimeSeconds(), "監査は保存者・保存の事実・イベントID・時刻");
            var sb = AuditState.Parse(audit.BeforeState)?.ToDictionary(x => x.Key, x => x.Value); var sa = AuditState.Parse(audit.AfterState)?.ToDictionary(x => x.Key, x => x.Value);
            Check(sb is not null && sa is not null && sa["タイトル"] == "保存後の題名" && sb["タイトル"] != sa["タイトル"] && sb.ContainsKey("概要本文") && sa.ContainsKey("開催日") && sa["配色"] == "（継承）", "監査に概要の操作前・操作後の状態データが残る（タイトルは変更前後、配色は継承）");
            Check(!(audit.BeforeState + audit.AfterState).Contains("メール", StringComparison.Ordinal), "状態データにメール関連の項目を入れない");
            var auditCols = JsonSerializer.Serialize(new { audit.Id, audit.ActorId, audit.Action, audit.EntityId, audit.At });
            Check(!auditCols.Contains("保存後") && !auditCols.Contains("見出し"), "Detail以外の列へ内容を書かない");
            Check(audit.Detail == "概要変更：タイトル・場所・場所URL・アイコン・概要の形式・概要本文・お知らせ；タイトル：合成の概要 ov-e1 → 保存後の題名" && !audit.Detail.Contains("見出し") && !audit.Detail.Contains("example.invalid") && !audit.Detail.Contains("お知らせ\n"),
                  "Detail は変更された項目名とタイトルの旧→新だけ（本文・URLは書かない）：" + audit.Detail);
            Check(await d.EventThemePreferences.CountAsync(t => t.EventId == E1) == 0, "配色が継承のままならテーマ行を作らない");
        });
        Check(u0 == await Untouched(h, E1) && e2Before == await RowOf(h, E2), "画像・担当・フェーズ・観覧者・手動切替・他イベントの行は不変");
        var after = await m.Get(EditorPath(E1));
        Check(after.Json().GetProperty("title").GetString() == "保存後の題名" && after.Json().GetProperty("version").GetInt64() == 2 && after.Json().GetProperty("description").GetString() == "# 見出し\n\n本文\t(タブ)\r\n次行" &&
              after.Json().GetProperty("scheduledDate").GetString() == SameStart && after.Json().GetProperty("hasHeader").GetBoolean(), "既存の編集用読取に反映（原文・日時・画像有無）");
        var d2 = await m.Get($"/api/ui/events/{E1}");
        Check(d2.Json().GetProperty("title").GetString() == "保存後の題名" && d2.Json().GetProperty("announcementMessage").GetString() == "保存後のお知らせ\n2行目" && d2.Json().GetProperty("location").GetString() == "保存後の会場" &&
              d2.Json().GetProperty("locationUrl").GetString() == "https://example.invalid/map" && d2.Json().GetProperty("descriptionHtml").GetString()!.Contains("<h2"), "既存の詳細読取に反映（共通の無害化を通した表示）");
        Check((await m.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == E1 && x.GetProperty("title").GetString() == "保存後の題名"), "既存の一覧読取に反映");

        // 日時を変えると固定幅のUTCで保存。全体管理者は担当でなくても保存できる。
        var dt = await a.Post(Path(E2), Body(1, 0, b => { b["scheduledDate"] = "2032-03-04T19:00:00+09:00"; b["opensAt"] = null; }));
        Check(dt.Code == 200, "全体管理者は担当でなくても保存できる");
        await h.Db(async d => { var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E2); Check(e.ScheduledDate == "2032-03-04T10:00:00.000Z" && e.OpensAt is null, "変更した日時は固定幅のUTCで保存・開場なし(null)"); });
        Check((await a.Post(Path(E1), Body(2, 0, b => b["title"] = "全体管理者による保存"))).Code == 200 && (await Ver(m, E1)).Version == 3, "全体管理者は全イベントを保存できる");
        await h.Db(async d =>
        {
            Check(await d.EventChangeNotices.AsNoTracking().CountAsync(x => x.EventId == E2) == 1, "日時を変えた保存で、そのイベントの変更通知の送信待ちができる");
            var n1 = await d.EventChangeNotices.AsNoTracking().SingleAsync(x => x.EventId == E1);
            Check(n1.BaseLocation == "合成会場" && n1.BaseScheduledDate == StoredStart, "日時・会場が変わらない保存では、送信待ちの変更前の値も行数も変えない");
        });

        // 公開済み（開催日時を過ぎて閲覧になっている）イベントは、開催日時を未来へ変えて非表示へ戻せない（QNT40補足・QTT11〜13）。
        await SeedEvent(h, "ov-e4", manager);
        var toPast = await m.Post(Path("ov-e4"), Body(1, 0, b => { b["scheduledDate"] = "2020-01-01T00:00:00+09:00"; b["opensAt"] = null; }));
        Check(toPast.Code == 200, "（前提）開催日時を過去へ変える保存は通り、イベントは閲覧（公開）になる");
        var backToFuture = await m.Post(Path("ov-e4"), Body(2, 0, b => { b["scheduledDate"] = "2032-03-04T19:00:00+09:00"; b["opensAt"] = null; }));
        Check(backToFuture.Code == 400 && Code(backToFuture) == "scheduledDatePublished" && !backToFuture.Body.Contains(Sentinel), "公開済みで、開催日時を未来へ変えると非表示に戻るため400 scheduledDatePublished");
        await h.Db(async d => Check((await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == "ov-e4")).ScheduledDate == "2019-12-31T15:00:00.000Z" && (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == "ov-e4")).RowVersion == 2, "拒否した保存は何も書かない（開催日時・版が変わらない）"));
        var titleOnly = await m.Post(Path("ov-e4"), Body(2, 0, b => { b["title"] = "題名だけの変更"; b["scheduledDate"] = "2020-01-01T00:00:00+09:00"; b["opensAt"] = null; }));
        Check(titleOnly.Code == 200, "開催日時を変えない保存（題名だけ）は公開済みでも通る");
        var laterPast = await m.Post(Path("ov-e4"), Body(3, 0, b => { b["scheduledDate"] = "2021-05-05T10:00:00+09:00"; b["opensAt"] = null; }));
        Check(laterPast.Code == 200, "開催日時を別の過去の日へ変える保存は（閲覧のままなので）通る");

        // ---- 配色：行の作成・変更・据え置き -------------------------------------------------------------------
        var (v, tv) = await Ver(m, E1);
        var withTheme = await m.Post(Path(E1), Body(v, tv, b => { b["themeId"] = "rose"; b["mode"] = "dark"; }));
        Check(withTheme.Code == 200 && withTheme.Json().GetProperty("version").GetInt64() == v + 1 && withTheme.Json().GetProperty("themeVersion").GetInt64() == 1 && withTheme.Json().GetProperty("themeId").GetString() == "rose" && withTheme.Json().GetProperty("mode").GetString() == "dark", "配色を指定するとテーマ行を作る（版1）");
        var ed2 = await m.Get(EditorPath(E1));
        Check(ed2.Json().GetProperty("color").GetString() == "rose" && ed2.Json().GetProperty("mode").GetString() == "dark" && ed2.Json().GetProperty("themeVersion").GetInt64() == 1, "編集用読取に配色・配色の版が反映");
        (v, tv) = await Ver(m, E1);
        var sameTheme = await m.Post(Path(E1), Body(v, tv, b => { b["themeId"] = "rose"; b["mode"] = "dark"; b["title"] = "配色は変えない"; }));
        Check(sameTheme.Code == 200 && sameTheme.Json().GetProperty("version").GetInt64() == v + 1 && sameTheme.Json().GetProperty("themeVersion").GetInt64() == 1, "配色を変えない保存では配色の版が動かない（概要の版は+1）");
        (v, tv) = await Ver(m, E1);
        var changeTheme = await m.Post(Path(E1), Body(v, tv, b => { b["themeId"] = "blue"; b["mode"] = null; }));
        Check(changeTheme.Code == 200 && changeTheme.Json().GetProperty("themeVersion").GetInt64() == 2, "配色を変えるとテーマ行の版+1");
        (v, tv) = await Ver(m, E1);
        var clearTheme = await m.Post(Path(E1), Body(v, tv));
        Check(clearTheme.Code == 200 && clearTheme.Json().GetProperty("themeVersion").GetInt64() == 3 && await h.Db(d => d.EventThemePreferences.AnyAsync(t => t.EventId == E1 && t.ThemeId == null && t.Mode == null && t.RowVersion == 3)), "継承へ戻すと行は残して両方null（版を戻さない）");
        Check(await h.Db(d => d.EventThemePreferences.CountAsync(t => t.EventId == E2)) == 0, "他イベントのテーマ行は作られない");

        // ---- 本人による登録の取り消しの許可（概要と一緒に保存。許可しない→許可する→許可しない） ----
        (v, tv) = await Ver(m, E1);
        var cs = await Counts(h);
        var allow = await m.Post(Path(E1), Body(v, tv, b => b["selfReleaseAllowed"] = true));
        Check(allow.Code == 200 && allow.Json().GetProperty("selfReleaseAllowed").GetBoolean() && allow.Json().GetProperty("version").GetInt64() == v + 1, "許可に変える保存は200・版+1で、許可が返る");
        Check((await m.Get(EditorPath(E1))).Json().GetProperty("selfReleaseAllowed").GetBoolean() && await h.Db(d => d.SessionEvents.AnyAsync(x => x.Id == E1 && x.SelfReleaseAllowed)), "編集用読取とDBに許可が反映");
        Check(Diff(cs, await Counts(h)) == "Audits:+2", "監査は概要の保存と許可の設定変更の2件");
        Check(await h.Db(d => d.Audits.AnyAsync(x => x.EntityId == E1 && x.Action == "EventSelfReleaseSettingChanged" && x.Detail == "本人による登録の取り消し：許可しない → 許可する")), "設定変更の監査（許可しない → 許可する）");
        (v, tv) = await Ver(m, E1);
        var keep = await m.Post(Path(E1), Body(v, tv, b => b["selfReleaseAllowed"] = true));
        Check(keep.Code == 200 && await h.Db(d => d.Audits.CountAsync(x => x.EntityId == E1 && x.Action == "EventSelfReleaseSettingChanged")) == 1, "許可を変えない保存では設定変更の監査を足さない");
        (v, tv) = await Ver(m, E1);
        var deny = await m.Post(Path(E1), Body(v, tv));
        Check(deny.Code == 200 && !deny.Json().GetProperty("selfReleaseAllowed").GetBoolean() && await h.Db(d => d.Audits.CountAsync(x => x.EntityId == E1 && x.Action == "EventSelfReleaseSettingChanged")) == 2, "許可しないへ戻せて、設定変更の監査が残る");

        // ---- 観覧のキャンセル待ち（概要と一緒に保存。受け入れない→受け入れる＋期限→受け入れない。待ちがいる間は止められない） ----
        (v, tv) = await Ver(m, E1);
        var cw = await Counts(h);
        var wlOn = await m.Post(Path(E1), Body(v, tv, b => { b["waitlistEnabled"] = true; b["waitlistDeadline"] = "2031-05-01T03:00:00Z"; }));
        Check(wlOn.Code == 200 && wlOn.Json().GetProperty("waitlistEnabled").GetBoolean() && wlOn.Json().GetProperty("waitlistDeadline").GetString() is { } wdl && DateTimeOffset.Parse(wdl) == DateTimeOffset.Parse("2031-05-01T03:00:00Z"), "キャンセル待ちを受け入れる・期限つきの保存は200で、値が返る");
        Check(await h.Db(d => d.SessionEvents.AnyAsync(x => x.Id == E1 && x.WaitlistEnabled && x.WaitlistDeadline != null)) && (await m.Get(EditorPath(E1))).Json().GetProperty("waitlistEnabled").GetBoolean(), "編集用読取とDBにキャンセル待ちの設定が反映");
        Check(Diff(cw, await Counts(h)) == "Audits:+2", "監査は概要の保存とキャンセル待ちの設定変更の2件");
        (v, tv) = await Ver(m, E1);
        var wlKeep = await m.Post(Path(E1), Body(v, tv, b => { b["waitlistEnabled"] = true; b["waitlistDeadline"] = "2031-05-01T03:00:00Z"; b["title"] = "キャンセル待ち保持"; }));
        Check(wlKeep.Code == 200 && await h.Db(d => d.Audits.CountAsync(x => x.EntityId == E1 && x.Action == "EventWaitlistSettingChanged")) == 1, "キャンセル待ちの設定を変えない保存では設定変更の監査を足さない");
        await h.Db(async d => { d.EventSpectatorWaits.Add(new EventSpectatorWait { EventId = E1, UserId = (await d.Users.Select(u => u.Id).FirstAsync()), Sequence = 1, RegisteredAt = "2031-01-01T00:00:00.000Z", RegisteredBy = (await d.Users.Select(u => u.Id).FirstAsync()) }); await d.SaveChangesAsync(); });
        (v, tv) = await Ver(m, E1);
        var wlBlock = await m.Post(Path(E1), Body(v, tv, b => b["title"] = "キャンセル待ち保持"));
        Check(wlBlock.Code == 400 && Code(wlBlock) == "waitlistExists" && await h.Db(d => d.SessionEvents.AnyAsync(x => x.Id == E1 && x.WaitlistEnabled)), "待ちの人がいる間は受け入れを止められない（400 waitlistExists）。設定は変わらない");
        await h.Db(async d => { await d.EventSpectatorWaits.Where(w => w.EventId == E1).ExecuteDeleteAsync(); });
        (v, tv) = await Ver(m, E1);
        var wlOff = await m.Post(Path(E1), Body(v, tv, b => b["title"] = "キャンセル待ち保持"));
        Check(wlOff.Code == 200 && !wlOff.Json().GetProperty("waitlistEnabled").GetBoolean() && wlOff.Json().GetProperty("waitlistDeadline").ValueKind == JsonValueKind.Null, "待ちがいなければ、受け入れない・期限なしへ戻せる");

        // ---- 検証（400）：各項目・境界値。拒否では何も書かない -------------------------------------------------
        (v, tv) = await Ver(m, E1);
        var cv = await Counts(h); var rv0 = await RowOf(h, E1);
        async Task Bad(string code, string label, Action<Dictionary<string, object?>> change)
        {
            var r = await m.Post(Path(E1), Body(v, tv, change));
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"400（{code}）{label}");
        }
        async Task Good(string label, Action<Dictionary<string, object?>> change)
        {
            var r = await m.Post(Path(E1), Body(v, tv, change));
            Check(r.Code == 200, "200 " + label + " " + r.Body.Take(80).Aggregate("", (s, c) => s + c));
            (v, tv) = await Ver(m, E1); cv = await Counts(h); rv0 = await RowOf(h, E1);
        }
        await Bad("title", "空の題名", b => b["title"] = "   ");
        await Bad("title", "201字の題名", b => b["title"] = new string('題', 201));
        await Bad("title", "改行を含む題名", b => b["title"] = "a\nb");
        await Bad("title", "文字列でない題名", b => b["title"] = 1);
        await Bad("scheduledDate", "offsetの無い日時", b => b["scheduledDate"] = "2031-01-02T13:00:00");
        await Bad("scheduledDate", "1999年", b => b["scheduledDate"] = "1999-12-31T23:59:59Z");
        await Bad("scheduledDate", "2101年", b => b["scheduledDate"] = "2101-01-01T00:00:00Z");
        await Bad("scheduledDate", "存在しない日", b => b["scheduledDate"] = "2031-02-30T00:00:00Z");
        await Bad("scheduledDate", "null", b => b["scheduledDate"] = null);
        await Bad("opensAt", "開始より後の開場", b => b["opensAt"] = "2031-01-02T04:00:30.2Z");
        await Bad("opensAt", "文字列でない開場", b => b["opensAt"] = 5);
        await Bad("location", "201字の場所", b => b["location"] = new string('場', 201));
        await Bad("location", "制御文字を含む場所", b => b["location"] = "a\u0001b");
        await Bad("locationUrl", "javascript:", b => b["locationUrl"] = "javascript:alert(1)");
        await Bad("locationUrl", "ftp:", b => b["locationUrl"] = "ftp://example.invalid/");
        await Bad("locationUrl", "空白を含むURL", b => b["locationUrl"] = "https://example.invalid/a b");
        await Bad("locationUrl", "ユーザー情報付きURL", b => b["locationUrl"] = "https://user:pw@example.invalid/");
        await Bad("locationUrl", "2049字のURL", b => b["locationUrl"] = "https://example.invalid/" + new string('a', 2030));
        await Bad("icon", "21字のアイコン", b => b["icon"] = new string('a', 21));
        await Bad("icon", "制御文字を含むアイコン", b => b["icon"] = "a\tb");
        await Bad("capacity", "負の上限", b => b["capacity"] = -1);
        await Bad("capacity", "小数の上限", b => b["capacity"] = 1.5);
        await Bad("capacity", "文字列の上限", b => b["capacity"] = "10");
        await Bad("capacity", "現在の参加人数（2）未満の上限", b => b["capacity"] = 1);
        await Bad("descriptionFormat", "未知の入力形式", b => b["descriptionFormat"] = "rtf");
        await Bad("description", "10万字超の概要", b => b["description"] = new string('あ', 100_001));
        await Bad("description", "制御文字を含む概要", b => b["description"] = "a\u0001");
        await Bad("announcementMessage", "2001字のお知らせ", b => b["announcementMessage"] = new string('あ', 2001));
        await Bad("themeId", "不正な形のテーマID", b => b["themeId"] = "Bad_Theme");
        await Bad("themeId", "カタログに無いテーマID", b => b["themeId"] = "no-such-theme");
        await Bad("mode", "未知のmode", b => b["mode"] = "neon");
        await Bad("expectedVersion", "負の版", b => b["expectedVersion"] = -1);
        await Bad("expectedThemeVersion", "文字列の配色の版", b => b["expectedThemeVersion"] = "0");
        await Bad("body", "項目の欠落", b => b.Remove("mode"));
        await Bad("body", "本人による取り消しの許可の欠落", b => b.Remove("selfReleaseAllowed"));
        await Bad("selfReleaseAllowed", "文字列の許可", b => b["selfReleaseAllowed"] = "true");
        await Bad("selfReleaseAllowed", "nullの許可", b => b["selfReleaseAllowed"] = null);
        await Bad("body", "キャンセル待ちの受け入れの欠落", b => b.Remove("waitlistEnabled"));
        await Bad("waitlistEnabled", "文字列の受け入れ", b => b["waitlistEnabled"] = "true");
        await Bad("body", "キャンセル待ちの期限の欠落", b => b.Remove("waitlistDeadline"));
        await Bad("waitlistDeadline", "数値の期限", b => b["waitlistDeadline"] = 1);
        await Bad("waitlistDeadline", "不正な期限", b => b["waitlistDeadline"] = "あした");
        await Bad("body", "余分な項目", b => b["extra"] = 1);
        await Bad("body", "イベントIDの指定", b => b["eventId"] = E2);
        var dup = await m.Send(HttpMethod.Post, Path(E1), "{\"expectedVersion\":" + v + ",\"expectedVersion\":" + v + ",\"expectedThemeVersion\":" + tv + ",\"title\":\"x\",\"scheduledDate\":\"" + SameStart + "\",\"opensAt\":null,\"location\":\"\",\"locationUrl\":\"\",\"icon\":\"\",\"capacity\":null,\"descriptionFormat\":\"text\",\"description\":\"\",\"announcementMessage\":\"\",\"themeId\":null,\"mode\":null,\"selfReleaseAllowed\":false}");
        Check(dup.Code == 400 && Code(dup) == "body", "重複した項目は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), "[]")).Code == 400 && (await m.Send(HttpMethod.Post, Path(E1), "{")).Code == 400, "オブジェクトでない・壊れたJSONは400");
        foreach (var field in new[] { "title", "location", "description", "announcementMessage", "icon" })
        {
            var raw = JsonSerializer.Serialize(Body(v, tv, b => b[field] = "SURROGATE")).Replace("SURROGATE", "a\\ud800");
            var surrogate = await m.Send(HttpMethod.Post, Path(E1), raw);
            Check(surrogate.Code == 400 && Code(surrogate) is "body" or "title" or "location" or "description" or "announcementMessage" or "icon" && !surrogate.Body.Contains("ud800"), $"孤立サロゲート（{field}）は400");
        }
        var sentinelBad = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = Sentinel; b["scheduledDate"] = Sentinel; }));
        Check(sentinelBad.Code == 400 && !sentinelBad.Body.Contains(Sentinel), "拒否の応答に入力値を出さない");
        Check(Diff(cv, await Counts(h)) == "" && rv0 == await RowOf(h, E1), "検証で拒否された要求では何も書かない");

        // 境界値（受理される）。
        await Good("題名200字・場所200字・アイコン20字・お知らせ2000字", b => { b["title"] = new string('題', 200); b["location"] = new string('場', 200); b["icon"] = new string('a', 20); b["announcementMessage"] = new string('あ', 2000); });
        await Good("概要10万字・text", b => { b["description"] = new string('あ', 100_000); b["descriptionFormat"] = "text"; });
        await Good("空の場所・空のURL・空のアイコン・空の概要", b => { b["location"] = ""; b["locationUrl"] = ""; b["icon"] = ""; b["description"] = ""; b["announcementMessage"] = ""; });
        await Good("上限＝参加人数（2）", b => b["capacity"] = 2);
        await Good("上限を外す（null）", b => b["capacity"] = null);
        await Good("開場＝開始", b => b["opensAt"] = SameStart);
        await Good("前後の空白は題名・場所からtrim", b => { b["title"] = "  題名  "; b["location"] = " 場所 "; });
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)) is { Title: "題名", Location: "場所" }), "題名・場所はtrimして保存");
        await Good("HTML形式", b => { b["descriptionFormat"] = "html"; b["description"] = "<p>本文</p><script>x</script>"; });
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).Description == "<p>本文</p><script>x</script>"), "原文はそのまま保存（無害化は読取側）");
        Check(!(await m.Get($"/api/ui/events/{E1}")).Body.Contains("<script"), "詳細の表示は共通の無害化を通る");

        // PlannedEndAt：新しい開始 ≤ PlannedEndAt が必須。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SessionEvents SET PlannedEndAt = '2031-01-02T06:00:00.000Z' WHERE Id = 'ov-e1'"));
        u0 = await Untouched(h, E1); // 検査自身が設定した PlannedEndAt を基準に取り直す（以降の保存で変わらないことを確認する）
        await Bad("scheduledDate", "予定終了より後の開始", b => b["scheduledDate"] = "2031-01-02T06:00:00.001Z");
        Check(Diff(cv, await Counts(h)) == "" && rv0 == await RowOf(h, E1), "PlannedEnd超過で何も書かない");
        await Good("開始＝予定終了", b => { b["scheduledDate"] = "2031-01-02T06:00:00Z"; b["opensAt"] = null; });
        Check((await m.Get($"/api/ui/events/{E1}")).Code == 200, "保存後も詳細読取は422にならない（PlannedEndの不整合を作らない）");

        // ---- 版の競合・再送 ---------------------------------------------------------------------------------
        (v, tv) = await Ver(m, E1);
        var stale = await m.Post(Path(E1), Body(v - 1, tv, b => b["title"] = "古い版"));
        Check(stale.Code == 409 && stale.Json().GetProperty("currentVersion").GetInt64() == v && stale.Json().GetProperty("currentThemeVersion").GetInt64() == tv && stale.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["currentThemeVersion", "currentVersion", "error"]), "古い概要の版は409（現在の版を返す）");
        var staleTheme = await m.Post(Path(E1), Body(v, tv + 1, b => b["title"] = "古い配色版"));
        Check(staleTheme.Code == 409 && staleTheme.Json().GetProperty("currentThemeVersion").GetInt64() == tv, "合わない配色の版は409");
        var ahead = await m.Post(Path(E1), Body(v + 5, tv, b => b["title"] = "未来の版"));
        Check(ahead.Code == 409 && rv0 == await RowOf(h, E1) && Diff(cv, await Counts(h)) == "", "未来の版も409で何も書かない");

        var base0 = await Counts(h);
        var first = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "再送の題名"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        Check(first.Code == 200, "（前提）保存");
        var afterFirst = await RowOf(h, E1); var cAfter = await Counts(h);
        var retry = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "再送の題名"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        Check(retry.Code == 200 && retry.Body == first.Body && afterFirst == await RowOf(h, E1) && Diff(cAfter, await Counts(h)) == "", "内容が一致し版が+1済みの再送は同じ結果の200で、何も書かず版も進めない");
        var retryDiffTheme = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "再送の題名"; b["themeId"] = "teal"; b["mode"] = "dark"; }));
        var retryDiffTitle = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "別の題名"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        Check(retryDiffTheme.Code == 409 && retryDiffTitle.Code == 409 && afterFirst == await RowOf(h, E1), "版が+1でも内容（配色・題名）が違えば409（別の保存に見える要求を成功にしない）");
        // 配色を変えない保存の再送（配色の版は据え置き）。
        (v, tv) = await Ver(m, E1);
        var f2 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "据え置きの再送"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        var r2 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "据え置きの再送"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        Check(f2.Code == 200 && r2.Code == 200 && r2.Body == f2.Body && f2.Json().GetProperty("themeVersion").GetInt64() == tv, "配色を変えない保存の再送も200（配色の版は据え置き）");
        // 他の保存が挟まった後の古い要求は、同じ内容でも409。
        (v, tv) = await Ver(m, E1);
        var seq1 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "挟まる保存"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        var late = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "挟まる保存"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        var seq2 = await m.Post(Path(E1), Body(v + 1, tv, b => { b["title"] = "さらに次"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        var lateAgain = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "挟まる保存"; b["themeId"] = "teal"; b["mode"] = "light"; }));
        Check(seq1.Code == 200 && late.Code == 200 && seq2.Code == 200 && lateAgain.Code == 409, "再送は直後だけ（次の保存が入った後の古い要求は409）");

        // 同時保存：同じ版からの同時要求は1件だけ成功する（複数ラウンド）。
        for (var round = 0; round < 4; round++)
        {
            (v, tv) = await Ver(m, E1);
            var cr = await Counts(h); var logsBefore = h.Logs.Lines.Count;
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? m : a).Post(Path(E1), Body(v, tv, b => b["title"] = $"同時{round}-{i}"))));
            // 間欠失敗の原因が分かるよう、失敗時は状態コードの内訳・200/409以外の本文・SQLiteの失敗ログを検査名へ出す（検査の条件は変えない）。
            var oneWinner = results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5;
            Check(oneWinner, $"同時保存（{round + 1}回目）は成功1件・競合5件（最後の保存が黙って勝たない）" + (oneWinner ? "" : $"（{ConcurrencyDiagnose(results, h.Logs, logsBefore)}）"));
            Check((await Ver(m, E1)).Version == v + 1 && Diff(cr, await Counts(h)) == "Audits:+1", "同時保存の版は+1・監査は1件");
            var winner = results.Single(r => r.Code == 200).Json().GetProperty("title").GetString();
            Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).Title == winner), "保存された内容は成功した1件のもの");
        }

        // ---- 途中失敗の巻き戻し（トリガー注入） -------------------------------------------------------------
        (v, tv) = await Ver(m, E1);
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "ov_fail_audit"), ("SessionEvents", "UPDATE", "ov_fail_event"), ("EventThemePreferences", "UPDATE", "ov_fail_theme") })
        {
            var rb = await Counts(h); var row = await RowOf(h, E1);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = Sentinel; b["themeId"] = "navy"; b["mode"] = "light"; }));
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && row == await RowOf(h, E1), $"{table}への書込み失敗は500で概要・配色・監査とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DELETE FROM EventThemePreferences WHERE EventId = 'ov-e1'"));
        (v, tv) = await Ver(m, E1);
        Check(tv == 0, "（前提）テーマ行なしへ戻した");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER ov_fail_theme_ins BEFORE INSERT ON EventThemePreferences BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        var rbi = await Counts(h); var rowi = await RowOf(h, E1);
        var failedInsert = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "テーマ追加で失敗"; b["themeId"] = "navy"; }));
        Check(failedInsert.Code == 500 && Diff(rbi, await Counts(h)) == "" && rowi == await RowOf(h, E1), "テーマ行の追加失敗は500で、先に更新した概要も巻き戻す");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER ov_fail_theme_ins"));
        Check((await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "テーマ追加で失敗"; b["themeId"] = "navy"; }))).Code == 200, "失敗は記録を残さず、同じ要求で保存し直せる");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------
        (v, tv) = await Ver(m, E1);
        var cb = await Counts(h); var rb0 = await RowOf(h, E1);
        string Json() => JsonSerializer.Serialize(Body(v, tv));
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventOverviewEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限超は413");
        Check((await m.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code == 405 && (await m.Send(HttpMethod.Put, Path(E1), Json())).Code == 405, "POST以外は405");
        Check(Diff(cb, await Counts(h)) == "" && rb0 == await RowOf(h, E1), "境界で拒否された要求は何も書かない");
        Check((await m.Http.PostAsync(Path(E1), null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");
        var maxBody = await m.Post(Path(E1), Body(v, tv, b => { b["description"] = new string('\u00e9', 100_000); b["announcementMessage"] = new string('\n', 2000); }));
        Check(maxBody.Code == 200, "上限いっぱいの概要・お知らせも本文上限に収まる");

        // ---- ログ・応答・監査に入力値を出さない ------------------------------------------------------------------
        (v, tv) = await Ver(m, E1);
        var sentinelOk = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = Sentinel; b["description"] = Sentinel + "-d"; b["announcementMessage"] = Sentinel + "-a"; }));
        Check(sentinelOk.Code == 200, "（前提）成功");
        foreach (var needle in new[] { Sentinel, "保存後の題名", "再送の題名" }) Check(!h.Logs.Text.Contains(needle), "ログへ入力値を出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel) || x.ActorId.Contains(Sentinel))) &&
              await h.Db(d => d.Audits.Where(x => x.EntityId.StartsWith("ov-e")).AllAsync(x => (x.Action == "EventOverviewSaved" || x.Action == "EventSelfReleaseSettingChanged" || x.Action == "EventWaitlistSettingChanged"))), "監査へ入力値を書かない（概要の保存と許可・キャンセル待ちの設定変更だけ）");
        // ---- N04第3段階：Audits.Detail（変更項目名の要約。本文・URL・メールは書かない） ------------------------------------------
        {
            var managerEmail = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == manager.Id).Select(u => u.Email!).SingleAsync());
            const string Secret = "秘密本文taro@example.invalid https://example.invalid/secret";
            async Task<List<(string Id, string? Detail)>> OvAudits() => await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.EntityId == E1 && x.Action == "EventOverviewSaved").OrderBy(x => x.At).ThenBy(x => x.Id).ToListAsync()).Select(x => (x.Id, x.Detail)).ToList());
            static void Rose(Dictionary<string, object?> b) { b["themeId"] = "rose"; b["mode"] = "dark"; }
            (v, tv) = await Ver(m, E1);
            Check((await m.Post(Path(E1), Body(v, tv, b => b["title"] = "旧題"))).Code == 200, "（前提）題名を旧題へ");
            (v, tv) = await Ver(m, E1);
            var known = (await OvAudits()).Select(x => x.Id).ToHashSet();
            async Task<List<string?>> Fresh() { var rows = (await OvAudits()).Where(x => known.Add(x.Id)).Select(x => x.Detail).ToList(); return rows; }
            var n_r1 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "新題"; b["description"] = Secret; b["locationUrl"] = "https://example.invalid/changed"; }));
            var nf1 = await Fresh();
            Check(n_r1.Code == 200 && nf1.Count == 1 && nf1[0] == "概要変更：タイトル・場所URL・概要本文；タイトル：旧題 → 新題", "概要の保存：変更項目名とタイトルの旧→新だけ：" + nf1.FirstOrDefault());
            (v, tv) = await Ver(m, E1);
            var n_r2 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "新題"; b["description"] = Secret; b["locationUrl"] = "https://example.invalid/changed"; Rose(b); }));
            var nf2 = await Fresh();
            Check(n_r2.Code == 200 && nf2.Count == 1 && nf2[0] == "配色変更", "配色だけの保存は「配色変更」：" + nf2.FirstOrDefault());
            var n_cD = await Counts(h);
            var n_r2b = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "新題"; b["description"] = Secret; b["locationUrl"] = "https://example.invalid/changed"; Rose(b); }));
            Check(n_r2b.Code == 200 && (await Fresh()).Count == 0 && Diff(n_cD, await Counts(h)) == "", "冪等な再送では監査行もDetailも増えない");
            (v, tv) = await Ver(m, E1);
            var n_r3 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = "新題"; b["description"] = Secret; b["locationUrl"] = "https://example.invalid/changed"; Rose(b); }));
            Check(n_r3.Code == 200 && (await Fresh()) is [null], "変更なしの保存では Detail を書かない（null）");
            (v, tv) = await Ver(m, E1);
            var longTitle = new string('あ', 100);
            var n_r4 = await m.Post(Path(E1), Body(v, tv, b => { b["title"] = longTitle; b["description"] = Secret; b["locationUrl"] = "https://example.invalid/changed"; Rose(b); }));
            var n_d4 = (await Fresh()).SingleOrDefault();
            Check(n_r4.Code == 200 && n_d4 == "概要変更：タイトル；タイトル：新題 → " + new string('あ', 40) + "…" && n_d4!.Length <= 1000, "長大なタイトルは40字で切り詰める：" + n_d4);
            var n_all = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.EntityId == E1 && x.Action == "EventOverviewSaved").ToListAsync());
            var allText = JsonSerializer.Serialize(n_all.Select(x => new { x.Id, x.ActorId, x.Action, x.EntityId, x.Detail, x.At }));
            var detailText = string.Concat(n_all.Select(x => x.Detail));
            Check(!allText.Contains("秘密本文") && !allText.Contains("taro@") && !allText.Contains("example.invalid") && !allText.Contains(managerEmail) && !detailText.Contains(manager.Id) && n_all.All(x => x.Detail is null || x.Detail.Length <= 1000),
                  "概要本文・URL・メール・内部IDが Audits の全列に出ない");
            var n_api = await m.Get($"/api/ui/events/{E1}/audit");
            var apiDetails = n_api.Json().GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("detail").GetString()).ToList();
            Check(n_api.Code == 200 && apiDetails.Contains("配色変更") && apiDetails.Any(x => x == "概要変更：タイトル・場所URL・概要本文；タイトル：旧題 → 新題") && !n_api.Body.Contains("秘密本文") && !n_api.Body.Contains(managerEmail),
                  "GET .../audit が detail を返す（本文・メールなし）");
        }
        Check(await Untouched(h, E1) == u0, "最後まで画像・担当・フェーズ・観覧者・手動切替は不変");
        Check(await h.Db(async d => await d.EventAdmins.CountAsync(x => x.EventId == E1) == 1 && await d.EventHeaderImages.CountAsync() == 1 && await d.Songs.CountAsync() == 0), "担当管理者・ヘッダー画像・曲は増減しない");
    }

    // ---- 流量制限（ユーザー別・IP別） ------------------------------------------------------------------------
    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.OverviewSaveUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("ov-limit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path("lim-e"), Body(1 + i, 0, b => b["title"] = "制限" + i))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath("lim-e"))).Code == 200, "保存の制限は編集用読取を巻き込まない");
            Check((await limited.Db(d => d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == "lim-e"))).RowVersion == 4, "429の要求は何も書かない（版は3回分だけ進む）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("ov-iplimit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("lim-e"), Body(1 + i, 0, b => b["title"] = "制限" + i))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
