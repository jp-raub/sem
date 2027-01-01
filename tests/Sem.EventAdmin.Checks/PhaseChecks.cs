#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者（または全体管理者）によるフェーズ管理API（GET .../phases/editor・POST .../phases。WP10 PR①）の検査。実HTTP経路・合成DB・偽の時計。</summary>
static class PhaseChecks
{
    const string Sentinel = "SENTINEL-PHASE-SAVE-7d2e";
    const string StoredStart = "2031-01-02T13:00:30.123+09:00";
    static readonly string Zero = new('0', 64);

    static string Path(string id) => $"/api/ui/events/{id}/phases";
    static string EditorPath(string id) => $"/api/ui/events/{id}/phases/editor";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    // フェーズ保存が触れてはならない行（概要・版・配色・担当・画像・観覧者・進行設定）の指紋。フェーズ行と手動上書き・可視性のキャッシュ・参加登録の履歴は含めない。
    static async Task<string> Other(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[]
        {
            e.Title, e.ScheduledDate, e.OpensAt, e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, e.RowVersion,
            e.ImportHistoryKnown, e.CreatedAt, e.DefaultPrepSeconds, e.RoundStarts, e.ClockFormat, e.DurationFormat, e.SongIcon, e.PlannedEndAt,
            await d.EventThemePreferences.AsNoTracking().Where(t => t.EventId == id).Select(t => new { t.ThemeId, t.Mode, t.RowVersion }).ToListAsync(),
            await d.EventAdmins.AsNoTracking().Where(a => a.EventId == id).OrderBy(a => a.UserId).Select(a => new { a.UserId, a.GrantedAt }).ToListAsync(),
            await d.EventHeaderImages.AsNoTracking().Where(i => i.EventId == id).Select(i => new { Len = i.Data.Length, i.Width, i.Height }).ToListAsync(),
            await d.EventSpectators.AsNoTracking().Where(s => s.EventId == id).OrderBy(s => s.UserId).Select(s => new { s.UserId, s.RegisteredAt, s.RegisteredBy }).ToListAsync(),
        });
    });
    // フェーズ行すべてと、保存時にだけ書き直すキャッシュ列。
    static async Task<string> PhaseFp(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[] { e.ManualPhaseOverride, e.PhaseKind, e.HasEverRegistrationPhase,
            e.Phases.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.Name, p.MaxPicks, p.ActivateAt, p.DeactivateAt, p.IsActive, p.SortOrder, p.DeletedAt }) });
    });

    static async Task SeedEvent(Harness h, string id, string start, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成のフェーズ " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = start, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases =
            [
                new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }
            ],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static Dictionary<string, object?> Cu(string? id, string? key, string name, int picks, string? activate, string? deactivate)
    {
        var d = new Dictionary<string, object?>();
        if (id is not null) d["id"] = id;
        if (key is not null) d["key"] = key;
        d["name"] = name; d["maxPicks"] = picks; d["activateAt"] = activate; d["deactivateAt"] = deactivate;
        return d;
    }
    static Dictionary<string, object?> Req(string version, string mode = "auto", string? activeId = null, string? activeKey = null, IEnumerable<object>? custom = null, IEnumerable<string>? deleted = null, string? op = null) => new()
    {
        ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = version, ["mode"] = mode, ["activePhaseId"] = activeId, ["activePhaseKey"] = activeKey,
        ["custom"] = (custom ?? []).ToArray(), ["deleted"] = (deleted ?? []).ToArray()
    };

    // 一度公開すると保存では非表示へ戻せないため、以降の検査の前提（非表示・自動判定）へ、保存を通さず直接戻す（検査用の合成DBだけ）。
    static async Task Unpublish(Harness h, string id) => await h.Db(async d =>
    {
        await d.SessionEvents.Where(x => x.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ManualPhaseOverride, false).SetProperty(x => x.PhaseKind, "Hidden"));
        await d.Phases.Where(x => x.EventId == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
        await d.Phases.Where(x => x.Id == id + ":hidden").ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, true));
    });

    static async Task<JsonElement> Ed(Client c, string id)
    {
        var r = await c.Get(EditorPath(id));
        if (r.Code != 200) throw new Exception("検査失敗: フェーズの編集用読取 " + r.Code + " " + r.Body);
        return r.Json();
    }
    static string Ver(JsonElement ed) => ed.GetProperty("phaseVersion").GetString()!;
    static string? Eff(JsonElement ed) => ed.GetProperty("effectiveId").GetString();
    static string IdOf(JsonElement ed, string name) => ed.GetProperty("phases").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    // 編集用読取の既存カスタムを、そのまま全件一覧の形へ戻す（既存は id で指す）。
    static List<object> Existing(JsonElement ed) => ed.GetProperty("phases").EnumerateArray().Where(p => p.GetProperty("kind").GetString() == "Custom")
        .Select(p => (object)Cu(p.GetProperty("id").GetString(), null, p.GetProperty("name").GetString()!, p.GetProperty("maxPicks").GetInt32(), p.GetProperty("activateAt").GetString(), p.GetProperty("deactivateAt").GetString())).ToList();

    // DB上の不変条件：削除されていない有効行はちょうど1つ・削除済みの行は有効でない。自動判定のときは、有効行が保存時点の判定結果と一致し、PhaseKindが Hidden／View。
    static async Task Invariant(Harness h, string id, string label) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
        var active = e.Phases.Where(p => p.IsActive).ToArray();
        Check(active.Length == 1 && active[0].DeletedAt is null, $"有効行はちょうど1つ・削除済みは無効（{label}）");
        var effective = EventListReader.Effective(e, h.Clock.Now);
        Check(effective is not null && e.PhaseKind == (effective.Kind == "Hidden" ? "Hidden" : "View") && active[0].Id == effective.Id, $"有効行・PhaseKindは保存時点の判定結果（{label}）");
    });

    public static async Task RunAsync(Harness h)
    {
        var baseNow = h.Clock.Now;
        var admin = await h.SeedUser("ph-admin", admin: true);
        var manager = await h.SeedUser("ph-manager");
        var other = await h.SeedUser("ph-other");
        var general = await h.SeedUser("ph-general");
        const string E1 = "ph-e1", E2 = "ph-e2", E3 = "ph-e3-broken", EB = "ph-boundary";
        await SeedEvent(h, E1, StoredStart, manager); await SeedEvent(h, E2, StoredStart, other); await SeedEvent(h, E3, StoredStart, manager);
        await h.Db(async d => { d.Phases.RemoveRange(d.Phases.Where(p => p.EventId == E3 && p.Kind == "Hidden")); await d.SaveChangesAsync(); }); // 有効なフェーズが無い（読取側が判定できない不整合）
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);

        // 時計を動かすとセッションの有効期間も動くため、動かすたびに全体管理者を同じ時刻でログインし直す（セッションは時計に従う）。
        async Task SetNow(DateTimeOffset t) { h.Clock.Now = t; (a, _) = await h.Login(admin); }

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var fp0 = await PhaseFp(h, E1);
        Check((await anon.Post(Path(E1), Req(Zero))).Code == 401 && (await anon.Get(EditorPath(E1))).Code == 401, "未認証の保存・編集用読取は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path(E1), Req(Zero))).Code == 403 && (await limited.Get(EditorPath(E1))).Code == 403, "限定Cookie(" + kind + ")の保存・読取は403（担当管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("ph-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath(E1))).Code == 200, "（前提）通常セッションの全体管理者は読める");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path(E1), Req(Zero))).Code == 401 && (await rv.Get(EditorPath(E1))).Code == 401, "失効後は保存・読取とも401");
        var stamp = await h.SeedUser("ph-stamp", admin: true); var (stampClient, _) = await h.Login(stamp);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamp.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampClient.Post(Path(E1), Req(Zero))).Code == 401, "SecurityStamp変更後は401");
        var suspended = await h.SeedUser("ph-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath(E1))).Code == 200, "（前提）担当管理者は読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspended.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Post(Path(E1), Req(Zero))).Code == 401 && (await sc.Get(EditorPath(E1))).Code == 401, "停止中の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        // 非担当（他イベントの管理者・一般利用者・権限の外れた全体管理者）と不明IDは区別せず同じ404。入力検査（400）の結果も返さない。
        var demoted = await h.SeedUser("ph-demoted", admin: true); var (dc, _) = await h.Login(demoted);
        Check((await dc.Get(EditorPath(E1))).Code == 200, "（前提）全体管理者は担当なしでも読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var bad = Req("x"); bad["mode"] = "neon";
        var notFound = new[] { await o.Post(Path(E1), Req(Zero)), await g.Post(Path(E1), Req(Zero)), await m.Post(Path("missing-event"), Req(Zero)), await dc.Post(Path(E1), Req(Zero)),
            await o.Post(Path(E1), bad), await g.Post(Path(E1), new { }), await o.Get(EditorPath(E1)), await g.Get(EditorPath(E1)), await m.Get(EditorPath("missing-event")), await dc.Get(EditorPath(E1)) };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1, "他イベントの管理者・一般利用者・権限の外れた管理者・不明IDは同じ404（本文も同一）。検査結果の400も返さない");
        Check((await m.Post(Path(E3), Req(Zero))).Code == 422 && (await m.Get(EditorPath(E3))).Code == 422, "有効なフェーズが無い（読取側が判定できない）イベントは保存・読取とも422");
        Check(Diff(before, await Counts(h)) == "" && fp0 == await PhaseFp(h, E1), "拒否された要求では何も書かない");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = other.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), bad)).Code == 400, "担当に加わると検査結果（400）を返す");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == other.Id && x.EventId == E1)); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), Req(Zero))).Code == 404 && (await o.Get(EditorPath(E1))).Code == 404, "担当を外すと（古いセッションでも）即時に404");

        // ---- 編集用読取 ---------------------------------------------------------------------------------
        var ed = await Ed(m, E1);
        Check(ed.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["activeId", "canUnpublish", "effectiveId", "mode", "phaseVersion", "phases", "viewAfterRecruitment"]), "編集用読取の項目 " + string.Join(",", ed.EnumerateObject().Select(p => p.Name)));
        Check(ed.GetProperty("phases").EnumerateArray().All(p => p.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["activateAt", "deactivateAt", "id", "kind", "maxPicks", "name", "sortOrder"])), "フェーズの項目（IsActive・DeletedAtを出さない）");
        Check(ed.GetProperty("phases").GetArrayLength() == 2 && ed.GetProperty("mode").GetString() == "auto" && ed.GetProperty("activeId").ValueKind == JsonValueKind.Null && Eff(ed) == E1 + ":hidden" &&
              System.Text.RegularExpressions.Regex.IsMatch(Ver(ed), "^[0-9a-f]{64}$"), "初期は固定2件・自動・有効は非表示・版は64桁hex");
        Check((await m.Http.GetAsync(EditorPath(E1))).Headers.CacheControl?.NoStore == true, "編集用読取はno-store");
        Check((await m.Get(EditorPath(E1) + "?x=1")).Code == 400 && (await m.Send(HttpMethod.Get, EditorPath(E1), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取はクエリ・本文を400で拒否");
        Check((await m.Send(HttpMethod.Post, EditorPath(E1), "{}")).Code is 404 or 405, "編集用読取へのPOSTは通らない");

        // ---- 正常系：カスタムの作成（担当管理者・自動判定のまま） -----------------------------------------------------
        var v = Ver(ed); var c0 = await Counts(h); var o0 = await Other(h, E1);
        var create = await m.Post(Path(E1), Req(v, custom: [Cu(null, "k1", "  第1次募集  ", 3, "2032-01-01T00:00:00+09:00", "2032-02-01T00:00:00Z")]));
        Check(create.Code == 200, "作成は200 " + create.Body);
        var cj = create.Json(); var aId = IdOf(cj, "第1次募集");
        Check(cj.GetProperty("phases").GetArrayLength() == 3 && aId.StartsWith(E1 + ":") && aId != E1 + ":hidden" && cj.GetProperty("mode").GetString() == "auto" && Eff(cj) == E1 + ":hidden", "新フェーズのIDはサーバー生成（クライアントのkeyを使わない）・名前はtrim・有効は変わらない");
        Check(cj.GetProperty("phases").EnumerateArray().Single(p => p.GetProperty("id").GetString() == aId).GetProperty("sortOrder").GetInt32() == 2, "新カスタムは末尾（SortOrder最大＋1）");
        Check(Diff(c0, await Counts(h)) == "Audits:+1,Phases:+1" && o0 == await Other(h, E1), "増えた表は Audits・Phases だけ。概要・版・配色・担当・画像・観覧者は不変（RowVersionも不変）");
        await h.Db(async d =>
        {
            var p = await d.Phases.AsNoTracking().SingleAsync(x => x.Id == aId);
            Check(p.Kind == "Custom" && p.Name == "第1次募集" && p.MaxPicks == 3 && p.ActivateAt == "2031-12-31T15:00:00.000Z" && p.DeactivateAt == "2032-02-01T00:00:00.000Z" && !p.IsActive && p.DeletedAt is null, "保存は固定幅のUTC・無効");
            var audit = await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "PhaseEdited" && x.EntityId == aId);
            Check(audit.ActorId == manager.Id && audit.At == h.Clock.Now.ToUnixTimeSeconds() && audit.Id.StartsWith("evp:") && !string.Join("|", audit.Id, audit.Action, audit.EntityId, audit.ActorId, audit.At).Contains("第1次"), "監査の Id・Action・EntityId・操作者・時刻に名前を書かない");
            Check(audit.Detail == "カスタム追加：第1次募集", "Detail は日本語の要約だけ（日時・上限・IDを含まない）：" + audit.Detail);
            Check(audit.BeforeState is null && AuditState.Parse(audit.AfterState)?.Any(k => k.Key == "名称" && k.Value == "第1次募集") == true, "フェーズ追加の状態データは操作後だけ（名称を含む）");
            Check((await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)) is { ManualPhaseOverride: false, PhaseKind: "Hidden", HasEverRegistrationPhase: false, RowVersion: 1 }, "自動のまま・非表示・参加登録の履歴なし・RowVersionは1");
        });
        await Invariant(h, E1, "作成後");
        Check(Ver(create.Json()) != v && Ver(await Ed(m, E1)) == Ver(create.Json()), "版が変わり、成功応答は編集用読取と同じ状態");

        // 期間なし（null）・無制限（-1）の新規と、読取どおりの値を返すだけの保存（何も変えない）。
        v = Ver(create.Json());
        var two = await m.Post(Path(E1), Req(v, custom: [.. Existing(create.Json()), Cu(null, "k2", "無制限・期間なし", -1, null, null), Cu(null, "k3", "ゼロ", 0, "2032-03-01T00:00:00Z", null)]));
        Check(two.Code == 200 && two.Json().GetProperty("phases").GetArrayLength() == 5, "期間なし・無制限・MaxPicks=0の新規も保存できる");
        var bId = IdOf(two.Json(), "無制限・期間なし"); var zId = IdOf(two.Json(), "ゼロ");
        Check(two.Json().GetProperty("phases").EnumerateArray().Where(p => p.GetProperty("kind").GetString() == "Custom").Select(p => p.GetProperty("sortOrder").GetInt32()).Order().SequenceEqual([2, 3, 4]), "複数の新規は配列順に末尾へ");
        v = Ver(two.Json()); c0 = await Counts(h); var pf = await PhaseFp(h, E1);
        var echo = await m.Post(Path(E1), Req(v, custom: Existing(two.Json())));
        Check(echo.Code == 200 && Ver(echo.Json()) == v && Diff(c0, await Counts(h)) == "" && pf == await PhaseFp(h, E1), "編集用読取の値をそのまま返す保存は何も書かない（版・Auditsとも不変）");

        // ---- 手動切替・自動判定へ戻す ---------------------------------------------------------------------------
        c0 = await Counts(h);
        var man = await m.Post(Path(E1), Req(v, "manual", activeId: aId, custom: Existing(two.Json())));
        Check(man.Code == 200 && man.Json().GetProperty("mode").GetString() == "manual" && man.Json().GetProperty("activeId").GetString() == aId && Eff(man.Json()) == aId, "手動切替：有効はその行・mode=manual");
        await h.Db(async d =>
        {
            var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == E1);
            Check(e.ManualPhaseOverride && e.PhaseKind == "View" && e.HasEverRegistrationPhase && e.Phases.Count(p => p.IsActive) == 1 && e.Phases.Single(p => p.IsActive).Id == aId, "手動：ManualPhaseOverride・有効は1行・PhaseKind=View・参加登録の履歴=true（MaxPicks≠0のカスタム）");
            Check(await d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseActivated" && x.EntityId == aId) == 1, "手動切替の監査 PhaseActivated（EntityId＝フェーズID）");
            Check((await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).RowVersion == 1, "手動切替でも概要の版は動かない");
        });
        await Invariant(h, E1, "手動切替後"); Check(Diff(c0, await Counts(h)) == "Audits:+1", "手動切替で増えるのはAudits1行");
        // 時刻に依らず手動が優先される（有効期間の外でも）。
        Check(Eff(await Ed(a, E1)) == aId, "手動のあいだは時刻に依らず選んだ行が有効");
        v = Ver(man.Json());
        // 手動のまま同じ行＋名前の編集：PhaseActivated は書かない。
        c0 = await Counts(h);
        var renamed = await m.Post(Path(E1), Req(v, "manual", activeId: aId, custom: Existing(man.Json()).Select(x => { var dct = (Dictionary<string, object?>)x; if ((string)dct["id"]! == aId) dct["name"] = "第1次（改）"; return (object)dct; })));
        Check(renamed.Code == 200 && Diff(c0, await Counts(h)) == "Audits:+1" && await h.Db(d => d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseActivated")) == 1, "同じ行を手動のまま編集しても PhaseActivated は増えない（PhaseEditedのみ）");
        v = Ver(renamed.Json());
        // 固定フェーズへの手動切替（非表示→PhaseKind=Hidden。参加登録の履歴は戻さない）。
        var toHidden = await m.Post(Path(E1), Req(v, "manual", activeId: E1 + ":hidden", custom: Existing(renamed.Json())));
        Check(toHidden.Code == 409 && Code(toHidden) == "published", "一度公開（有効なフェーズが非表示以外）したイベントは、手動でも非表示へ戻せない（409 published）");
        await h.Db(async d => Check((await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)) is { PhaseKind: "View", ManualPhaseOverride: true, HasEverRegistrationPhase: true }, "拒否では何も書かない：PhaseKind=View・手動・履歴はtrueのまま"));
        await Invariant(h, E1, "手動・非表示を拒否した後");
        var toView = await m.Post(Path(E1), Req(v, "manual", activeId: E1 + ":view", custom: Existing(renamed.Json())));
        await h.Db(async d => Check((await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).PhaseKind == "View", "手動の閲覧：PhaseKind=View"));
        Check(toView.Code == 200, "手動で閲覧へ"); v = Ver(toView.Json());
        // 新規フェーズをkeyで指して同時に有効化。
        var byKey = await m.Post(Path(E1), Req(v, "manual", activeKey: "nk", custom: [.. Existing(toView.Json()), Cu(null, "nk", "新規を有効化", 5, null, null)]));
        var nkId = IdOf(byKey.Json(), "新規を有効化");
        Check(byKey.Code == 200 && byKey.Json().GetProperty("activeId").GetString() == nkId, "新規フェーズをkeyで指して有効化できる");
        await h.Db(async d => Check(await d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseActivated" && x.EntityId == nkId) == 1 && await d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseEdited" && x.EntityId == nkId) == 1, "有効化と作成は別行で監査（Actionごと）"));
        await Invariant(h, E1, "keyで有効化"); v = Ver(byKey.Json());

        // 有効中の削除は409（手動の有効行・同時に別の行へ切り替える削除も不可）。削除済みにならない。
        pf = await PhaseFp(h, E1); c0 = await Counts(h);
        var delActive = await m.Post(Path(E1), Req(v, "manual", activeId: nkId, custom: Existing(byKey.Json()).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != nkId), deleted: [nkId]));
        Check(delActive.Code == 409 && Code(delActive) == "active-phase", "手動で有効な行を削除しようとすると409（active-phase）");
        var delSwitch = await m.Post(Path(E1), Req(v, "manual", activeId: E1 + ":view", custom: Existing(byKey.Json()).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != nkId), deleted: [nkId]));
        Check(delSwitch.Code == 409 && Code(delSwitch) == "active-phase", "有効な行の削除と別の行への切替を同時にする要求も409（保存済みで有効な行は削除しない）");
        var delFuture = await m.Post(Path(E1), Req(v, "manual", activeId: aId, custom: Existing(byKey.Json()).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != aId), deleted: [aId]));
        Check(delFuture.Code == 409 && Code(delFuture) == "active-phase" && !delActive.Body.Contains(nkId), "保存後に有効になる行（手動の選択先）の削除も409。応答にIDを出さない");
        Check(pf == await PhaseFp(h, E1) && Diff(c0, await Counts(h)) == "", "409では何も書かない");

        // 有効でない行は論理削除できる：DeletedAt・IsActive=0・行は残る・編集用読取から消える。
        // 公開中（手動で有効なカスタムがある）イベントを自動判定へ戻すと、開始前は非表示になる結果なので拒否する（一度公開したら非表示へ戻さない）。
        var toAutoRejected = await m.Post(Path(E1), Req(v, "auto", custom: Existing(byKey.Json())));
        Check(toAutoRejected.Code == 409 && Code(toAutoRejected) == "published", "公開中のイベントを自動判定へ戻すと、開始前は非表示になるため409（published）");
        var toAuto = byKey;
        await h.Db(async d =>
        {
            var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == E1);
            Check(e.ManualPhaseOverride && e.PhaseKind == "View" && e.HasEverRegistrationPhase && e.Phases.Count(p => p.IsActive) == 1, "拒否では何も書かない：手動のまま・有効は1行・履歴はtrueのまま");
            Check(await d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseAutoEvaluated" && x.EntityId == E1) == 0, "拒否では監査 PhaseAutoEvaluated を書かない");
        });
        await Invariant(h, E1, "自動を拒否した後"); v = Ver(toAuto.Json());

        // 既存の割当・登録操作の参照を持つフェーズも論理削除できて、参照は残る。
        await h.Db(async d =>
        {
            var def = new EventPartDefinition { Id = "ph-def", EventId = E1, Name = "合成パート", NormalizedName = "合成パート", Category = "Play", SortOrder = 0 };
            d.EventPartDefinitions.Add(def); d.Songs.Add(new Song { Id = "ph-song", EventId = E1, Title = "合成曲", Artist = "合成", SortOrder = 0 });
            await d.SaveChangesAsync();
            d.SongParts.Add(new SongPart { Id = "ph-sp", EventId = E1, SongId = "ph-song", PartDefinitionId = "ph-def", AssignedUserId = general.Id, PhaseId = bId, RowVersion = 1 });
            d.RegistrationOperations.Add(new RegistrationOperation { Id = "ph-op", EventId = E1, ActorId = general.Id, SubjectId = general.Id, PhaseId = bId, Kind = "Register", Reason = "", At = "2026-10-26T00:00:00.000Z", RequestHash = "h", ResultJson = "{}" });
            await d.SaveChangesAsync();
        });
        c0 = await Counts(h);
        await Unpublish(h, E1);
        v = Ver(await Ed(m, E1));
        var del = await m.Post(Path(E1), Req(v, custom: Existing(toAuto.Json()).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != bId), deleted: [bId]));
        Check(del.Code == 200 && del.Json().GetProperty("phases").EnumerateArray().All(p => p.GetProperty("id").GetString() != bId) && Diff(c0, await Counts(h)) == "Audits:+1", "有効でない行は削除できる（行数は減らない）・編集用読取から消える");
        await h.Db(async d =>
        {
            var p = await d.Phases.AsNoTracking().SingleAsync(x => x.Id == bId);
            Check(p.DeletedAt == h.Clock.Now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") && !p.IsActive, "論理削除：DeletedAt（固定幅UTC）・IsActive=0。物理削除しない");
            Check(await d.SongParts.AsNoTracking().AnyAsync(x => x.Id == "ph-sp" && x.PhaseId == bId && x.AssignedUserId == general.Id) && await d.RegistrationOperations.AsNoTracking().AnyAsync(x => x.Id == "ph-op" && x.PhaseId == bId), "既存の割当・登録操作の参照は保たれる");
            Check(await d.Audits.AsNoTracking().CountAsync(x => x.Action == "PhaseDeleted" && x.EntityId == bId) == 1, "監査 PhaseDeleted（EntityId＝フェーズID）");
        });
        await Invariant(h, E1, "削除後"); v = Ver(del.Json());
        var reuse = await m.Post(Path(E1), Req(v, custom: Existing(del.Json()), deleted: [bId]));
        Check(reuse.Code == 400 && Code(reuse) == "deleted", "削除済みのIDを再び削除対象にすると400（不明と同じ扱い）");

        // ---- 固定フェーズ・全件一覧の不一致（400）。何も書かない -----------------------------------------------------
        pf = await PhaseFp(h, E1); c0 = await Counts(h); var ex = Existing(del.Json());
        async Task Bad(string code, string label, Dictionary<string, object?> body, string? expectCode = null)
        {
            var r = await m.Post(Path(E1), body);
            Check(r.Code == 400 && Code(r) == (expectCode ?? code) && !r.Body.Contains(Sentinel), $"400（{code}）{label}");
        }
        await Bad("custom", "固定フェーズ（非表示）の変更", Req(v, custom: [.. ex, Cu(E1 + ":hidden", null, "改名", 0, null, null)]));
        await Bad("custom", "固定フェーズ（閲覧）の変更", Req(v, custom: [.. ex, Cu(E1 + ":view", null, "改名", 0, null, null)]));
        await Bad("deleted", "固定フェーズ（非表示）の削除", Req(v, custom: ex, deleted: [E1 + ":hidden"]));
        await Bad("deleted", "固定フェーズ（閲覧）の削除", Req(v, custom: ex, deleted: [E1 + ":view"]));
        await Bad("custom", "一覧の漏れ（既存カスタムを含めない）", Req(v));
        await Bad("custom", "不明なID", Req(v, custom: [.. ex, Cu("no-such-phase", null, "不明", 1, null, null)]));
        await Bad("custom", "他イベントのフェーズID", Req(v, custom: [.. ex, Cu(E2 + ":hidden", null, "他", 1, null, null)]));
        await Bad("deleted", "不明な削除ID", Req(v, custom: ex, deleted: ["no-such-phase"]));
        await Bad("custom", "同じIDを一覧と削除の両方に含める", Req(v, custom: ex, deleted: [aId]));
        await Bad("custom", "同じIDの重複", Req(v, custom: [.. ex, .. ex]));
        await Bad("custom", "keyの重複", Req(v, custom: [.. ex, Cu(null, "dup", "a", 1, null, null), Cu(null, "dup", "b", 1, null, null)]));
        await Bad("custom", "idとkeyの両方", Req(v, custom: [.. ex, new Dictionary<string, object?> { ["id"] = "x", ["key"] = "y", ["name"] = "n", ["maxPicks"] = 1, ["activateAt"] = null, ["deactivateAt"] = null }]));
        await Bad("custom", "idもkeyも無い", Req(v, custom: [.. ex, new Dictionary<string, object?> { ["name"] = "n", ["maxPicks"] = 1, ["activateAt"] = null, ["deactivateAt"] = null }]));
        await Bad("custom", "カスタムの余分な項目", Req(v, custom: [.. ex, new Dictionary<string, object?> { ["key"] = "y", ["name"] = "n", ["maxPicks"] = 1, ["activateAt"] = null, ["deactivateAt"] = null, ["isActive"] = true }]));
        await Bad("custom", "カスタムの欠落項目", Req(v, custom: [.. ex, new Dictionary<string, object?> { ["key"] = "y", ["name"] = "n", ["maxPicks"] = 1, ["activateAt"] = null }]));
        await Bad("activePhaseId", "手動で有効フェーズの指定なし", Req(v, "manual", custom: ex));
        await Bad("activePhaseId", "手動でidとkeyの両方", Req(v, "manual", activeId: aId, activeKey: "k", custom: ex));
        await Bad("activePhaseId", "自動でidを指定", Req(v, "auto", activeId: aId, custom: ex));
        await Bad("activePhaseId", "手動で不明なid", Req(v, "manual", activeId: "no-such-phase", custom: ex));
        await Bad("activePhaseId", "手動で削除済みのid", Req(v, "manual", activeId: bId, custom: ex));
        await Bad("activePhaseKey", "手動で一覧に無いkey", Req(v, "manual", activeKey: "ghost", custom: ex));
        Check(pf == await PhaseFp(h, E1) && Diff(c0, await Counts(h)) == "", "固定フェーズ・一覧の不一致で拒否された要求では何も書かない");

        // ---- 検証（400）：各項目・境界値 ------------------------------------------------------------------------
        async Task Item(string code, string label, Action<Dictionary<string, object?>> change)
        {
            var item = Cu(null, "nx", "検査", 1, null, null); change(item);
            var r = await m.Post(Path(E1), Req(v, custom: [.. ex, item]));
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"400（{code}）{label}");
        }
        async Task Good(string label, Action<Dictionary<string, object?>> change)
        {
            var item = Cu(null, "nx", "検査", 1, null, null); change(item);
            var r = await m.Post(Path(E1), Req(v, custom: [.. ex, item]));
            Check(r.Code == 200, "200 " + label + " " + r.Body);
            // 後始末：追加したフェーズを削除して元へ戻す（有効でない行）。
            var exIds = ex.Select(x => (string)((Dictionary<string, object?>)x)["id"]!).ToHashSet();
            var id = r.Json().GetProperty("phases").EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "Custom" && !exIds.Contains(p.GetProperty("id").GetString()!)).GetProperty("id").GetString()!;
            var back = await m.Post(Path(E1), Req(Ver(r.Json()), custom: ex, deleted: [id]));
            Check(back.Code == 200, "（後始末）" + label); v = Ver(back.Json());
        }
        await Item("customName", "空の名前", i => i["name"] = "   ");
        await Item("customName", "101字の名前", i => i["name"] = new string('名', 101));
        await Item("customName", "改行を含む名前", i => i["name"] = "a\nb");
        await Item("customName", "制御文字を含む名前", i => i["name"] = "a\u0001b");
        await Item("customName", "文字列でない名前", i => i["name"] = 1);
        await Item("customMaxPicks", "-2", i => i["maxPicks"] = -2);
        await Item("customMaxPicks", "1000", i => i["maxPicks"] = 1000);
        await Item("customMaxPicks", "小数", i => i["maxPicks"] = 1.5);
        await Item("customMaxPicks", "文字列", i => i["maxPicks"] = "3");
        await Item("customMaxPicks", "null", i => i["maxPicks"] = null);
        await Item("customActivateAt", "offsetの無い日時", i => i["activateAt"] = "2032-01-01T00:00:00");
        await Item("customActivateAt", "1999年", i => i["activateAt"] = "1999-12-31T23:59:59Z");
        await Item("customActivateAt", "存在しない日", i => i["activateAt"] = "2032-02-30T00:00:00Z");
        await Item("customDeactivateAt", "2101年", i => i["deactivateAt"] = "2101-01-01T00:00:00Z");
        await Item("customDeactivateAt", "文字列でない無効化日時", i => i["deactivateAt"] = 5);
        await Item("customPeriod", "無効化＝有効化", i => { i["activateAt"] = "2032-01-01T00:00:00Z"; i["deactivateAt"] = "2032-01-01T09:00:00+09:00"; });
        await Item("customPeriod", "無効化＜有効化", i => { i["activateAt"] = "2032-01-01T00:00:00Z"; i["deactivateAt"] = "2031-12-31T23:59:59.999Z"; });
        await Item("customPeriod", "ミリ秒未満だけの差（保存すると同時刻になる）", i => { i["activateAt"] = "2032-01-01T00:00:00.0001Z"; i["deactivateAt"] = "2032-01-01T00:00:00.0009Z"; });
        await Item("customKey", "不正なkey", i => { i.Remove("key"); i["key"] = "a b"; });
        await Item("customId", "空のid", i => { i.Remove("key"); i["id"] = ""; });
        Check((await m.Post(Path(E1), Req(v, custom: [.. ex, .. Enumerable.Range(0, 51).Select(n => (object)Cu(null, "n" + n, "n" + n, 1, null, null))]))).Code == 400, "カスタム51件は400");
        async Task Top(string code, string label, Action<Dictionary<string, object?>> change)
        {
            var body = Req(v, custom: ex); change(body);
            var r = await m.Post(Path(E1), body);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"400（{code}）{label}");
        }
        await Top("operationId", "UUIDでない", b => b["operationId"] = "abc");
        await Top("operationId", "ゼロのUUID", b => b["operationId"] = Guid.Empty.ToString());
        await Top("expectedVersion", "hexでない版", b => b["expectedVersion"] = "ZZ" + new string('0', 62));
        await Top("expectedVersion", "数値の版", b => b["expectedVersion"] = 1);
        await Top("mode", "未知のmode", b => b["mode"] = "neon");
        await Top("body", "項目の欠落", b => b.Remove("deleted"));
        await Top("body", "余分な項目", b => b["extra"] = 1);
        await Top("body", "イベントIDの指定", b => b["eventId"] = E2);
        await Top("custom", "customが配列でない", b => b["custom"] = "x");
        await Top("deleted", "deletedが配列でない", b => b["deleted"] = "x");
        await Top("deleted", "deletedの重複", b => b["deleted"] = new[] { "a", "a" });
        var dup = await m.Send(HttpMethod.Post, Path(E1), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":\"" + v + "\",\"mode\":\"auto\",\"activePhaseId\":null,\"activePhaseKey\":null,\"custom\":[],\"deleted\":[]}");
        Check(dup.Code == 400 && Code(dup) == "body", "重複した項目は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), "[]")).Code == 400 && (await m.Send(HttpMethod.Post, Path(E1), "{")).Code == 400, "オブジェクトでない・壊れたJSONは400");
        var surrogate = await m.Send(HttpMethod.Post, Path(E1), JsonSerializer.Serialize(Req(v, custom: [Cu(null, "s", "SURROGATE", 1, null, null)])).Replace("SURROGATE", "a\\ud800"));
        Check(surrogate.Code == 400 && !surrogate.Body.Contains("ud800"), "孤立サロゲートは400");
        var sentinelBad = await m.Post(Path(E1), Req(v, custom: [.. ex, Cu(null, "n", Sentinel, 1000, Sentinel, null)]));
        Check(sentinelBad.Code == 400 && !sentinelBad.Body.Contains(Sentinel), "拒否の応答に入力値を出さない");
        Check(pf == await PhaseFp(h, E1) && Diff(c0, await Counts(h)) == "", "検証で拒否された要求では何も書かない");
        // 境界値（受理される）。
        await Good("名前100字・MaxPicks=999", i => { i["name"] = new string('名', 100); i["maxPicks"] = 999; });
        await Good("MaxPicks=-1・MaxPicks=0・期間なし", i => i["maxPicks"] = -1);
        await Good("有効化のみ・無効化なし", i => i["activateAt"] = "2032-01-01T00:00:00Z");
        await Good("無効化のみ・有効化なし", i => i["deactivateAt"] = "2032-01-01T00:00:00Z");
        await Good("1ミリ秒の期間", i => { i["activateAt"] = "2032-01-01T00:00:00.000Z"; i["deactivateAt"] = "2032-01-01T00:00:00.001Z"; });
        {
            var many = await m.Post(Path(E1), Req(v, custom: [.. ex, .. Enumerable.Range(0, 50 - ex.Count).Select(n => (object)Cu(null, "n" + n, "n" + n, 1, null, null))]));
            Check(many.Code == 200 && many.Json().GetProperty("phases").EnumerateArray().Count(p => p.GetProperty("kind").GetString() == "Custom") == 50, "カスタムは合計50件まで保存できる");
            var exIds = ex.Select(x => (string)((Dictionary<string, object?>)x)["id"]!).ToHashSet();
            var cleanup = await m.Post(Path(E1), Req(Ver(many.Json()), custom: ex, deleted: many.Json().GetProperty("phases").EnumerateArray().Where(p => p.GetProperty("kind").GetString() == "Custom").Select(p => p.GetProperty("id").GetString()!).Where(id => !exIds.Contains(id))));
            Check(cleanup.Code == 200, "（後始末）51件目の拒否の確認のため削除"); v = Ver(cleanup.Json());
            Check((await m.Post(Path(E1), Req(v, custom: [.. ex, .. Enumerable.Range(0, 51 - ex.Count).Select(n => (object)Cu(null, "n" + n, "n" + n, 1, null, null))]))).Code == 400, "合計51件は400");
        }
        Check(await Other(h, E1) == o0, "検証・境界の保存を通じて概要・版・配色・担当・画像・観覧者は不変");

        // ---- 版の競合・概要保存との非干渉 ------------------------------------------------------------------------
        var edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);
        var stale = await m.Post(Path(E1), Req(Zero, custom: ex));
        Check(stale.Code == 409 && stale.Json().GetProperty("currentVersion").GetString() == v && Code(stale) == "phaseVersion", "古い版は409（currentVersion）");
        var staleHex = await m.Post(Path(E1), Req(new string('f', 64), custom: [.. ex, Cu(null, "z", "古い版", 1, null, null)]));
        Check(staleHex.Code == 409 && v == Ver(await Ed(m, E1)), "合わない版は409で何も書かない");
        // 概要の保存（WP09）→ フェーズの保存：互いに干渉しない。
        var ovEd = await m.Get($"/api/ui/events/{E1}/overview/editor");
        long OvVer() => ovEd.Json().GetProperty("version").GetInt64();
        var ovBody = new Dictionary<string, object?>
        {
            ["expectedVersion"] = OvVer(), ["expectedThemeVersion"] = ovEd.Json().GetProperty("themeVersion").GetInt64(), ["title"] = "概要だけ変更", ["scheduledDate"] = ovEd.Json().GetProperty("scheduledDate").GetString(), ["opensAt"] = null,
            ["location"] = "会場", ["locationUrl"] = "", ["icon"] = "🎸", ["capacity"] = null, ["descriptionFormat"] = "text", ["description"] = "d", ["announcementMessage"] = "", ["themeId"] = null, ["mode"] = null, ["selfReleaseAllowed"] = ovEd.Json().GetProperty("selfReleaseAllowed").GetBoolean(), ["waitlistEnabled"] = ovEd.Json().GetProperty("waitlistEnabled").GetBoolean(), ["waitlistDeadline"] = null
        };
        var ovSave = await m.Post($"/api/ui/events/{E1}/overview", ovBody);
        Check(ovSave.Code == 200 && Ver(await Ed(m, E1)) == v, "概要を保存してもフェーズの版は変わらない");
        var phSave = await m.Post(Path(E1), Req(v, custom: [.. ex, Cu(null, "after-ov", "概要の後", 1, null, null)]));
        Check(phSave.Code == 200, "概要の保存の後も、古いフェーズの版で保存できる");
        var ovRow = await h.Db(d => d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1));
        Check(ovRow.RowVersion == OvVer() + 1 && ovRow.Title == "概要だけ変更", "フェーズ保存は概要の版（RowVersion）を進めない（概要保存の+1だけ）");
        ovBody["title"] = "古い概要版での別内容";
        var ovAfter = await m.Post($"/api/ui/events/{E1}/overview", ovBody); // 古い概要版での保存はフェーズ保存と無関係に409（概要側の競合判定のまま）
        Check(ovAfter.Code == 409, "概要側の版の競合判定は従来どおり（概要が古ければ409）");
        var ovEd2 = await m.Get($"/api/ui/events/{E1}/overview/editor");
        ovBody["expectedVersion"] = ovEd2.Json().GetProperty("version").GetInt64(); ovBody["title"] = "概要だけ変更・2";
        Check((await m.Post($"/api/ui/events/{E1}/overview", ovBody)).Code == 200, "フェーズ保存の後も、最新の概要の版で概要を保存できる");
        edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);

        // ---- 冪等（再送・内容違い） ---------------------------------------------------------------------------
        var op = Guid.NewGuid().ToString();
        var firstReq = Req(v, custom: [.. ex, Cu(null, "idem", "冪等", 2, null, null)], op: op);
        var first = await m.Post(Path(E1), firstReq);
        Check(first.Code == 200, "（前提）保存"); var afterFirst = await PhaseFp(h, E1); var cAfter = await Counts(h);
        var retry = await m.Post(Path(E1), firstReq);
        Check(retry.Code == 200 && retry.Body == first.Body && afterFirst == await PhaseFp(h, E1) && Diff(cAfter, await Counts(h)) == "", "同一要求の再送は同じ状態の200で、何も書かない");
        var diffName = await m.Post(Path(E1), Req(v, custom: [.. ex, Cu(null, "idem", "冪等・別名", 2, null, null)], op: op));
        var diffMode = await m.Post(Path(E1), Req(v, "manual", activeId: E1 + ":view", custom: ex, op: op));
        Check(diffName.Code == 409 && Code(diffName) == "operationId" && diffMode.Code == 409 && Code(diffMode) == "operationId" && afterFirst == await PhaseFp(h, E1), "同じoperationIdで内容違いは409（operationId）");
        var otherUser = await a.Post(Path(E1), firstReq);
        Check(otherUser.Code == 409 && Code(otherUser) == "phaseVersion", "別の操作者の同じoperationIdは別の操作（版が古ければ409）");
        // 複数操作（作成・編集・削除・有効化）を含む1回の保存は、Actionごとに複数行（Idは接尾辞で一意）。
        edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);
        var idemId = IdOf(edNow, "冪等");
        var multiOp = Guid.NewGuid().ToString(); c0 = await Counts(h);
        var multi = Req(v, "manual", activeId: aId, custom: [.. ex.Where(x => (string)((Dictionary<string, object?>)x)["id"]! != idemId).Select(x => { var dct = (Dictionary<string, object?>)x; if ((string)dct["id"]! == aId) dct["maxPicks"] = 7; return x; }), Cu(null, "mnew", "複数操作の新規", 1, null, null)], deleted: [idemId], op: multiOp);
        var multiRes = await m.Post(Path(E1), multi);
        Check(multiRes.Code == 200 && Diff(c0, await Counts(h)) == "Audits:+4,Phases:+1", "複数操作の1回の保存：作成1・編集1・削除1・有効化1＝Audits4行");
        var allAudits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evp:")).ToListAsync());
        var pfx = allAudits.Single(x => x.Action == "PhaseDeleted" && x.EntityId == idemId).Id[..37]; // "evp:" + 32桁 + ":"
        var lastFour = allAudits.Where(x => x.Id.StartsWith(pfx, StringComparison.Ordinal)).ToList();
        Check(lastFour.Count == 4 && lastFour.Select(x => x.Id).Distinct().Count() == 4 && lastFour.Count(x => x.Id.Contains('#')) == 3 && lastFour.Select(x => x.Action).Order().SequenceEqual(["PhaseActivated", "PhaseDeleted", "PhaseEdited", "PhaseEdited"]) &&
              lastFour.Any(x => x.Action == "PhaseActivated" && x.EntityId == aId), "Audits.Idは接尾辞で一意・Actionと対象が揃う");
        var detailBefore = lastFour.OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Action + "|" + x.Detail).ToList();
        var activatedDetail = lastFour.Single(x => x.Action == "PhaseActivated").Detail ?? "";
        Check(lastFour.Single(x => x.Action == "PhaseDeleted").Detail == "カスタム削除：冪等" && lastFour.Single(x => x.Action == "PhaseEdited" && x.EntityId == aId).Detail == "カスタム編集：第1次（改）" &&
              lastFour.Single(x => x.Action == "PhaseEdited" && x.EntityId != aId).Detail == "カスタム追加：複数操作の新規" &&
              activatedDetail.StartsWith("モード：自動判定 → 手動；有効フェーズ：", StringComparison.Ordinal) && activatedDetail.EndsWith(" → 第1次（改）", StringComparison.Ordinal) && !activatedDetail.Contains(aId), "複数操作の各行に Detail（追加・編集・削除・モードと有効フェーズの旧→新。内部IDなし）：" + activatedDetail);
        var multiRetry = await m.Post(Path(E1), multi);
        Check(multiRetry.Code == 200 && multiRetry.Body == multiRes.Body && (await Counts(h))["Audits"] == c0["Audits"] + 4, "複数行の保存も再送は200で、何も書かない");
        var afterRetry = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith(pfx)).OrderBy(x => x.Id).ToListAsync());
        Check(afterRetry.Select(x => x.Action + "|" + x.Detail).Order(StringComparer.Ordinal).SequenceEqual(detailBefore.Order(StringComparer.Ordinal)), "冪等再送で Detail は重複・再書込みされない");
        await Invariant(h, E1, "複数操作後");
        // 概要・配色などは不変のまま。
        var ovFinal = await Other(h, E1);

        // ---- 同時保存（複数ラウンド）：同じ版から同時に出した要求は1件だけ成功し、有効行は常に1つ ---------------------------------
        for (var round = 0; round < 4; round++)
        {
            edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow); var cr = await Counts(h);
            var reqs = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? m : a).Post(Path(E1), i % 3 == 0
                ? Req(v, "manual", activeId: E1 + (i % 2 == 0 ? ":view" : ":hidden"), custom: ex)
                : Req(v, custom: ex.Select((x, n) => n == 0 ? (object)new Dictionary<string, object?>((Dictionary<string, object?>)x) { ["name"] = $"同時{round}-{i}" } : x))));
            var results = await Task.WhenAll(reqs);
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5, $"同時保存（{round + 1}回目）は成功1件・競合5件（最後の保存が黙って勝たない）");
            Check(Diff(cr, await Counts(h)) is "Audits:+1" or "Audits:+2", "同時保存の監査は成功した1件分だけ");
            await Invariant(h, E1, $"同時保存{round + 1}");
            var winner = results.Single(r => r.Code == 200);
            Check(Ver(winner.Json()) == Ver(await Ed(m, E1)), "成功応答は保存後の状態");
            // 次のラウンドのため、手動なら自動へ戻す。
            var cur = await Ed(m, E1);
            if (cur.GetProperty("mode").GetString() == "manual") await Unpublish(h, E1); // 公開済みは保存で非表示へ戻せないため、直接戻す
        }

        // ---- 途中失敗の巻き戻し（トリガー注入）。先に書いた更新も全体を巻き戻す -----------------------------------------------
        edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);
        var rbBody = () => Req(v, "manual", activeId: aId, custom: [.. ex.Select(x => { var dct = new Dictionary<string, object?>((Dictionary<string, object?>)x); dct["name"] = Sentinel; return (object)dct; }), Cu(null, "rb", Sentinel + "-new", 2, null, null)]);
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "ph_fail_audit"), ("SessionEvents", "UPDATE", "ph_fail_event"), ("Phases", "INSERT", "ph_fail_ins"), ("Phases", "UPDATE", "ph_fail_upd") })
        {
            var rb = await Counts(h); var fp = await PhaseFp(h, E1); var other0 = await Other(h, E1);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await m.Post(Path(E1), rbBody());
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && fp == await PhaseFp(h, E1) && other0 == await Other(h, E1), $"{table}の{kind}の失敗は500でフェーズ・キャッシュ・監査とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        await Invariant(h, E1, "失敗の後");
        var okAfterFail = await m.Post(Path(E1), Req(v, "manual", activeId: aId, custom: ex));
        Check(okAfterFail.Code == 200, "失敗は記録を残さず、同じ版から保存し直せる"); await Invariant(h, E1, "保存し直した後");
        {
            await Unpublish(h, E1); // 公開済みは保存で非表示へ戻せないため、直接戻す
        }

        // ---- 境界時刻（要件F04）：開始・有効化・無効化の境界、同時刻、開場は無関係・終了予定後は既定で閲覧 ---------------------------------------
        await SeedEvent(h, EB, "2030-01-01T00:00:00Z");
        var ebEd = await Ed(a, EB);
        var seedBoundary = await a.Post(Path(EB), Req(Ver(ebEd), custom:
        [
            Cu(null, "a", "A", 2, "2030-06-01T09:00:00+09:00", "2030-07-01T00:00:00Z"),   // 有効化＝UTC 2030-06-01T00:00（offsetは絶対時刻で比較）
            Cu(null, "b", "B", 0, "2030-06-15T00:00:00Z", "2030-08-01T00:00:00Z"),        // Aより有効化が新しい
            Cu(null, "c", "C", 1, "2030-09-01T00:00:00Z", "2030-10-01T00:00:00Z"),        // C・Dは同時刻
            Cu(null, "d", "D", 1, "2030-09-01T00:00:00Z", "2030-10-01T00:00:00Z")
        ]));
        Check(seedBoundary.Code == 200, "（前提）境界用のカスタム4件 " + seedBoundary.Body);
        var sb = seedBoundary.Json(); string A = IdOf(sb, "A"), B = IdOf(sb, "B"), C = IdOf(sb, "C"), D = IdOf(sb, "D"); string hid = EB + ":hidden", vw = EB + ":view";
        // 開場は判定に使わない。終了予定は、すべてのカスタムより後に置き、後で個別に検査する。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SessionEvents SET OpensAt = '2029-12-31T00:00:00.000Z', PlannedEndAt = '2031-01-01T00:00:00.000Z' WHERE Id = 'ph-boundary'"));
        async Task At(string time, string expected, string label)
        {
            await SetNow(DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal));
            var e = await Ed(a, EB);
            Check(Eff(e) == expected, $"境界 {label}（{time}）→ {(expected == hid ? "非表示" : expected == vw ? "閲覧" : "カスタム")}");
        }
        await At("2029-12-31T12:00:00.000Z", hid, "開場後でも開始前は非表示（OpensAtは判定に使わない）");
        await At("2029-12-31T23:59:59.999Z", hid, "開始の1ミリ秒前");
        await At("2030-01-01T00:00:00.000Z", vw, "開始日時ちょうどは閲覧");
        await At("2030-01-01T12:00:00.000Z", vw, "終了予定の前は閲覧のまま");
        await At("2030-05-31T23:59:59.999Z", vw, "有効化の1ミリ秒前");
        await At("2030-06-01T00:00:00.000Z", A, "有効化日時ちょうどは有効（+09:00表記と同じ絶対時刻）");
        await At("2030-06-14T23:59:59.999Z", A, "Bの有効化の1ミリ秒前");
        await At("2030-06-15T00:00:00.000Z", B, "有効化が新しいカスタムが選ばれる");
        // 終了予定を過ぎた自動判定は、カスタムの期間中でも既定で閲覧にする（手動上書きは対象外）。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SessionEvents SET PlannedEndAt = '2030-06-20T00:00:00.000Z' WHERE Id = 'ph-boundary'"));
        await At("2030-06-19T23:59:59.999Z", B, "終了予定の1ミリ秒前はカスタムのまま");
        await At("2030-06-20T00:00:00.000Z", vw, "終了予定ちょうどから既定で閲覧（カスタムの期間中でも）");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SessionEvents SET PlannedEndAt = '2031-01-01T00:00:00.000Z' WHERE Id = 'ph-boundary'"));
        await At("2030-06-30T23:59:59.999Z", B, "Aの無効化の1ミリ秒前");
        await At("2030-07-01T00:00:00.000Z", B, "Aの無効化日時ちょうどでAは無効（Bが続く）");
        await At("2030-07-31T23:59:59.999Z", B, "Bの無効化の1ミリ秒前");
        await At("2030-08-01T00:00:00.000Z", vw, "無効化日時ちょうどは無効（候補なし→閲覧）");
        await At("2030-08-31T23:59:59.999Z", vw, "C・Dの有効化の1ミリ秒前");
        await At("2030-09-01T00:00:00.000Z", C, "同時刻の有効化は SortOrder の小さい方（作成順）");
        await At("2030-09-30T23:59:59.999Z", C, "C・Dの無効化の1ミリ秒前");
        await At("2030-10-01T00:00:00.000Z", vw, "C・Dの無効化日時ちょうど");
        // SortOrderも同じなら ID の小さい方。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE Phases SET SortOrder = 99 WHERE Id IN ({0},{1})", C, D));
        await At("2030-09-01T00:00:00.000Z", string.CompareOrdinal(C, D) < 0 ? C : D, "SortOrderも同じなら ID の小さい方");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE Phases SET SortOrder = {0} WHERE Id = {1}", 4, C));
        // 時刻経過だけで有効になったカスタムはDBへ記録されない（読取時に判定する）。保存すると、その時点の判定をキャッシュへ書く。
        await SetNow(DateTimeOffset.Parse("2030-06-20T00:00:00Z"));
        await h.Db(async d => Check((await d.Phases.AsNoTracking().SingleAsync(x => x.Id == hid)).IsActive && !(await d.Phases.AsNoTracking().SingleAsync(x => x.Id == B)).IsActive && (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == EB)).PhaseKind == "Hidden", "時刻経過だけで有効になったカスタムは、保存するまでDBに記録されない（IsActive・PhaseKindは前回の保存時点）"));
        Check((await Ed(a, EB)).GetProperty("effectiveId").GetString() == B && (await a.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Single(x => x.GetProperty("id").GetString() == EB).GetProperty("phaseName").GetString() == "B", "それでも既存の編集用読取・一覧は判定結果（B）を返す");
        var ebCur = await Ed(a, EB);
        var ebSave = await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur).Select(x => { var dct = new Dictionary<string, object?>((Dictionary<string, object?>)x); if ((string)dct["id"]! == A) dct["name"] = "A改"; return (object)dct; })));
        Check(ebSave.Code == 200 && Eff(ebSave.Json()) == B, "境界のイベントでも保存できる");
        await h.Db(async d => Check((await d.Phases.AsNoTracking().SingleAsync(x => x.Id == B)).IsActive && (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == EB)) is { PhaseKind: "View", HasEverRegistrationPhase: false }, "保存時点の判定（B）をキャッシュ。BはMaxPicks=0なので参加登録の履歴はfalseのまま"));
        await Invariant(h, EB, "境界・自動の保存");
        // 開始日時ちょうどの保存でも（自動）有効は閲覧、開始前は非表示。
        await SetNow(DateTimeOffset.Parse("2030-01-01T00:00:00Z"));
        ebCur = await Ed(a, EB);
        Check((await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur)))).Code == 200, "開始日時ちょうどに保存"); await Invariant(h, EB, "開始日時ちょうど");
        await SetNow(DateTimeOffset.Parse("2029-12-31T23:59:59.999Z"));
        ebCur = await Ed(a, EB);
        Check((await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur)))).Code == 200, "開始の1ミリ秒前に保存"); await Invariant(h, EB, "開始の1ミリ秒前");
        // 手動のあいだは時刻に依らない。
        await SetNow(DateTimeOffset.Parse("2030-06-20T00:00:00Z"));
        ebCur = await Ed(a, EB);
        var ebMan = await a.Post(Path(EB), Req(Ver(ebCur), "manual", activeId: hid, custom: Existing(ebCur)));
        Check(ebMan.Code == 409 && Code(ebMan) == "published" && Eff(await Ed(a, EB)) == B, "Bの有効期間（公開中）に手動で非表示にしようとしても409（published）で、有効なままBのまま");
        await SetNow(DateTimeOffset.Parse("2030-12-01T00:00:00Z"));
        Check(Eff(await Ed(a, EB)) != hid, "公開中は時刻が進んでも、非表示へ戻らない");
        // 保存済みの有効行の削除は、時刻経過で有効になった行（自動）にも効く。
        await SetNow(DateTimeOffset.Parse("2030-06-20T00:00:00Z"));
        ebCur = await Ed(a, EB);
        var ebAuto = await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur)));
        ebCur = ebAuto.Json();
        var delEff = await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != B), deleted: [B]));
        Check(delEff.Code == 409 && Code(delEff) == "active-phase", "自動判定で今有効なカスタム（時刻による）も削除できない（409）");
        var delOther = await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur).Where(x => (string)((Dictionary<string, object?>)x)["id"]! != A), deleted: [A]));
        Check(delOther.Code == 200 && Eff(delOther.Json()) == B, "有効でないカスタム（期間が過ぎたA）は削除できる");
        await Invariant(h, EB, "境界・削除後");
        // 編集で有効期間を動かして今の時刻を含め、同時に削除はできない／期間外へ動かせば削除できる。
        ebCur = delOther.Json();
        var moveOut = await a.Post(Path(EB), Req(Ver(ebCur), custom: Existing(ebCur).Select(x => { var dct = new Dictionary<string, object?>((Dictionary<string, object?>)x); if ((string)dct["id"]! == B) { dct["activateAt"] = "2030-12-01T00:00:00Z"; dct["deactivateAt"] = null; } return (object)dct; })));
        Check(moveOut.Code == 200 && Eff(moveOut.Json()) == vw, "有効期間を動かして今の時刻から外すと、閲覧が有効になる");
        await Invariant(h, EB, "境界・期間を動かした後");
        await SetNow(baseNow);

        // ---- 保存後の既存読取（一覧・詳細）への反映 ----------------------------------------------------------------
        await SetNow(DateTimeOffset.Parse("2030-09-01T00:00:00Z"));
        ebCur = await Ed(a, EB);
        var ebSet = await a.Post(Path(EB), Req(Ver(ebCur), "manual", activeId: IdOf(ebCur, "C"), custom: Existing(ebCur)));
        var listed = (await a.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Single(x => x.GetProperty("id").GetString() == EB);
        Check(ebSet.Code == 200 && listed.GetProperty("phaseName").GetString() == "C" && listed.GetProperty("maxPicks").GetInt32() == 1 && listed.GetProperty("phaseKind").GetString() == "Custom", "保存後の既存の一覧読取に反映（手動で有効にしたカスタムの名前・上限）");
        Check((await a.Get($"/api/ui/events/{EB}")).Code == 200, "既存の詳細読取も422にならない");
        var ebBack = await a.Post(Path(EB), Req(Ver(ebSet.Json()), "manual", activeId: vw, custom: Existing(ebSet.Json())));
        listed = (await a.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Single(x => x.GetProperty("id").GetString() == EB);
        Check(ebBack.Code == 200 && listed.GetProperty("phaseName").GetString() == "閲覧のみ", "手動で閲覧へ切り替えると一覧に反映");
        // 非公開（Hidden）へ手動で切り替えた場合、担当でない一般利用者の一覧から消える（担当管理者・全体管理者には残る）。
        await SetNow(baseNow);
        var hideReq = await a.Post(Path(E2), Req(Ver(await Ed(a, E2)), "manual", activeId: E2 + ":view"));
        Check(hideReq.Code == 200 && (await g.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == E2), "手動で閲覧にすると一般利用者の一覧にも出る");
        var hide2 = await a.Post(Path(E2), Req(Ver(hideReq.Json()), "manual", activeId: E2 + ":hidden"));
        Check(hide2.Code == 409 && Code(hide2) == "published" && (await g.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == E2), "公開中のイベントを手動で非表示へ戻そうとしても409（published）で、一般利用者の一覧に残る");
        // 公開の取り消し（QTT11）：全体管理者が明示（unpublish）したときだけ非表示へ戻せる。担当管理者は不可。監査に記録する。
        var edO = await Ed(o, E2); var edA = await Ed(a, E2);
        Check(!edO.GetProperty("canUnpublish").GetBoolean() && edA.GetProperty("canUnpublish").GetBoolean(), "公開の取り消しの可否を編集用読取に出す（全体管理者だけtrue）");
        var oBody = Req(Ver(hideReq.Json()), "manual", activeId: E2 + ":hidden"); oBody["unpublish"] = true;
        var oTry = await o.Post(Path(E2), oBody);
        Check(oTry.Code == 409 && Code(oTry) == "publishedAdminOnly" && (await Ed(a, E2)).GetProperty("effectiveId").GetString() == E2 + ":view", "担当管理者は unpublish を付けても取り消せない（409 publishedAdminOnly）");
        var aBody = Req(Ver(hideReq.Json()), "manual", activeId: E2 + ":hidden"); aBody["unpublish"] = true;
        var aUn = await a.Post(Path(E2), aBody);
        var unDetail = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "PhaseActivated" && x.EntityId == E2 + ":hidden").Select(x => x.Detail).SingleOrDefaultAsync());
        Check(aUn.Code == 200 && aUn.Json().GetProperty("effectiveId").GetString() == E2 + ":hidden" && unDetail is not null && unDetail.Contains("公開の取り消し"), "全体管理者は unpublish 付きで非表示へ戻せる（監査に「公開の取り消し」）");
        Check(!(await g.Get("/api/ui/events")).Json().GetProperty("events").EnumerateArray().Any(x => x.GetProperty("id").GetString() == E2), "取り消すと一般利用者の一覧から消える");
        // 時間の経過だけでは非表示へ戻らない（QTT12）：募集期間が終わって開催日時の前なら、直前のフェーズを開催日時まで維持する。
        {
            var t0 = DateTimeOffset.Parse("2026-11-10T00:00:00Z");
            SessionEvent Ev(string start) => new() { Id = "q12", ScheduledDate = start, Phases = [new() { Id = "q12:h", EventId = "q12", Kind = "Hidden", Name = "非表示", IsActive = true }, new() { Id = "q12:v", EventId = "q12", Kind = "View", Name = "閲覧" },
                new() { Id = "q12:c", EventId = "q12", Kind = "Custom", Name = "募集", MaxPicks = 1, ActivateAt = "2026-11-01T00:00:00.000Z", DeactivateAt = "2026-11-05T00:00:00.000Z", SortOrder = 2 }] };
            Check(Sem.Web.Runtime.EventListReader.Effective(Ev("2026-11-20T00:00:00.000Z"), t0)?.Id == "q12:c", "募集の期間が終わって開催日時の前は、直前のフェーズを維持する");
            Check(Sem.Web.Runtime.EventListReader.Effective(Ev("2026-11-09T00:00:00.000Z"), t0)?.Id == "q12:v", "開催日時を過ぎたら閲覧");
            Check(Sem.Web.Runtime.EventListReader.Effective(Ev("2026-11-20T00:00:00.000Z"), DateTimeOffset.Parse("2026-10-20T00:00:00Z"))?.Id == "q12:h", "募集がまだ一度も始まっていなければ非表示");
            // 「閲覧のみに切り替える」を選んだイベントは、募集の期間が終わったら開催日時を待たずに閲覧へ切り替わる（QTT12=B）。募集中・未開始の判定は変わらない。
            SessionEvent View(string start) { var e = Ev(start); e.ViewAfterRecruitment = true; return e; }
            Check(Sem.Web.Runtime.EventListReader.Effective(View("2026-11-20T00:00:00.000Z"), t0)?.Id == "q12:v", "「閲覧のみ」を選ぶと、募集の期間が終わったあと開催日時の前も閲覧");
            Check(Sem.Web.Runtime.EventListReader.Effective(View("2026-11-20T00:00:00.000Z"), DateTimeOffset.Parse("2026-11-03T00:00:00Z"))?.Id == "q12:c", "「閲覧のみ」でも、募集の期間中はそのカスタムフェーズ");
            Check(Sem.Web.Runtime.EventListReader.Effective(View("2026-11-20T00:00:00.000Z"), DateTimeOffset.Parse("2026-10-20T00:00:00Z"))?.Id == "q12:h", "「閲覧のみ」でも、募集がまだ一度も始まっていなければ非表示");
        }
        // 募集終了後の表示の保存（QTT12=B）：イベント管理者以上が、フェーズの保存で選べる。版が変わり、監査に残り、古い版は409。
        {
            var vEd = await Ed(a, E2); var vBefore = Ver(vEd);
            Check(!vEd.GetProperty("viewAfterRecruitment").GetBoolean(), "既定は「直前のフェーズを維持」（viewAfterRecruitment=false）");
            var vReq = Req(vBefore, vEd.GetProperty("mode").GetString()!, activeId: vEd.GetProperty("activeId").GetString(), custom: Existing(vEd)); vReq["viewAfterRecruitment"] = true;
            var vSave = await a.Post(Path(E2), vReq);
            var vAfter = vSave.Code == 200 ? vSave.Json() : default;
            Check(vSave.Code == 200 && vAfter.GetProperty("viewAfterRecruitment").GetBoolean() && vAfter.GetProperty("phaseVersion").GetString() != vBefore, "「閲覧のみ」を保存でき、フェーズの版が変わる。実際：" + vSave.Code + " " + vSave.Body);
            var vDetail = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.EntityId == E2 && x.Detail != null && x.Detail.Contains("募集終了後の表示")).Select(x => x.Detail).ToListAsync());
            Check(vDetail.Count == 1 && vDetail[0]!.Contains("直前のフェーズを維持 → 閲覧のみへ切り替える"), "監査に「募集終了後の表示：旧 → 新」だけを残す");
            var vStaleReq = Req(vBefore, vEd.GetProperty("mode").GetString()!, activeId: vEd.GetProperty("activeId").GetString(), custom: Existing(vEd)); vStaleReq["viewAfterRecruitment"] = true;
            var vStale = await a.Post(Path(E2), vStaleReq);
            Check(vStale.Code == 409 && Code(vStale) == "phaseVersion", "古い版からの保存は409（黙って上書きしない）");
            var vBad = Req(Ver(vAfter), vAfter.GetProperty("mode").GetString()!, activeId: vAfter.GetProperty("activeId").GetString(), custom: Existing(vAfter)); vBad["viewAfterRecruitment"] = "yes";
            Check((await a.Post(Path(E2), vBad)).Code == 400, "viewAfterRecruitment は真偽値だけ（400）");
            var vBack = Req(Ver(vAfter), vAfter.GetProperty("mode").GetString()!, activeId: vAfter.GetProperty("activeId").GetString(), custom: Existing(vAfter)); vBack["viewAfterRecruitment"] = false;
            Check((await a.Post(Path(E2), vBack)).Code == 200 && !(await Ed(a, E2)).GetProperty("viewAfterRecruitment").GetBoolean(), "「維持」へ戻せる");
        }

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------
        edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);
        var cb = await Counts(h); var rb0 = await PhaseFp(h, E1);
        string Json() => JsonSerializer.Serialize(Req(v, custom: ex));
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventPhaseEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（64KB）超は413");
        Check((await m.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code == 405 && (await m.Send(HttpMethod.Put, Path(E1), Json())).Code == 405, "POST以外は405");
        Check(Diff(cb, await Counts(h)) == "" && rb0 == await PhaseFp(h, E1), "境界で拒否された要求は何も書かない");
        Check((await m.Http.PostAsync(Path(E1), null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // 手動→自動へ戻す・固定フェーズへの切替の Detail、名称変更の旧→新。
        {
            var knownIds = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
            async Task<List<string?>> NewDetails(string action) => await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Action == action).ToListAsync()).Where(x => !knownIds.Contains(x.Id)).Select(x => x.Detail).ToList());
            var e2 = await Ed(m, E1);
            var toViewD = await m.Post(Path(E1), Req(Ver(e2), "manual", activeId: E1 + ":view", custom: Existing(e2)));
            Check(toViewD.Code == 200, "（前提）固定フェーズへ手動切替");
            var viewDetail = (await NewDetails("PhaseActivated")).SingleOrDefault();
            Check(viewDetail == "モード：自動判定 → 手動；有効フェーズ：非表示 → 閲覧", "自動→手動の Detail：" + viewDetail);
            knownIds = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
            var e2b = await Ed(m, E1);
            var toHiddenD = await m.Post(Path(E1), Req(Ver(e2b), "manual", activeId: E1 + ":hidden", custom: Existing(e2b)));
            Check(toHiddenD.Code == 409 && Code(toHiddenD) == "published" && (await NewDetails("PhaseActivated")).Count == 0, "公開中に非表示へ戻す保存は拒否され、監査も書かない");
            knownIds = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
            var e3 = await Ed(m, E1);
            var back = await m.Post(Path(E1), Req(Ver(e3), "auto", custom: Existing(e3)));
            Check(back.Code == 409 && Code(back) == "published" && (await NewDetails("PhaseAutoEvaluated")).Count == 0, "公開中に自動判定へ戻す結果が非表示なら拒否し、監査も書かない");
            // 長大な名称（100字）は40字＋「…」に切り詰める。名称変更は旧→新。
            await Unpublish(h, E1);
            var e4 = await Ed(m, E1); var longName = new string('あ', 100);
            knownIds = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
            var addLong = await m.Post(Path(E1), Req(Ver(e4), custom: [.. Existing(e4), Cu(null, "lg", longName, 1, null, null)]));
            var longDetail = (await NewDetails("PhaseEdited")).SingleOrDefault();
            Check(addLong.Code == 200 && longDetail == "カスタム追加：" + new string('あ', 40) + "…" && longDetail!.Length <= 1000, "長大な名称は40字に切り詰める（上限内）");
            var e5 = await Ed(m, E1); var lgId = IdOf(e5, longName);
            var rename = await m.Post(Path(E1), Req(Ver(e5), custom: Existing(e5).Select(x => { var dct = (Dictionary<string, object?>)x; if ((string)dct["id"]! == lgId) dct["name"] = "撤収"; return (object)dct; })));
            var renameDetail = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.EntityId == lgId && x.Action == "PhaseEdited").OrderByDescending(x => x.At).ThenByDescending(x => x.Id).Select(x => x.Detail).ToListAsync());
            Check(rename.Code == 200 && renameDetail.Contains("カスタム名称変更：" + new string('あ', 40) + "… → 撤収"), "名称変更は旧→新（旧は40字で切り詰め）");
            // 監査閲覧API（GET .../audit）が detail を返す。メール・内部IDは出さない。
            var mgrEmail = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == manager.Id).Select(u => u.Email!).SingleAsync());
            var auditApi = await m.Get($"/api/ui/events/{E1}/audit");
            var rows = auditApi.Json().GetProperty("rows").EnumerateArray().ToArray();
            var details = rows.Select(r => r.GetProperty("detail").GetString()).Where(x => x is not null).ToList();
            // 閲覧は新しい順（同順位は後に書かれた行が先）の先頭100件。同一秒の行が多くても直近の行が必ず含まれる。
            var latest = "カスタム名称変更：" + new string('あ', 40) + "… → 撤収"; // 直前に書いた行（同一秒でも先頭に来る）
            Check(auditApi.Code == 200 && rows.Length > 0 && details.Count > 0 && details.FirstOrDefault() == latest && details.All(x => x!.Length is >= 1 and <= 1000) &&
                  !auditApi.Body.Contains(aId) && !auditApi.Body.Contains(mgrEmail),
                  $"監査閲覧APIが detail を返す（内部ID・メールなし）code={auditApi.Code} rows={rows.Length} details={details.Count} aId={auditApi.Body.Contains(aId)} mail={auditApi.Body.Contains(mgrEmail)}");
            Check((await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evp:") && x.Detail != null).Select(x => x.Detail!).ToListAsync())).All(t => t.Length >= 1 && t.Length <= 1000 && t.All(ch => !char.IsControl(ch))), "書かれた Detail は全て1〜1000字・制御文字なし");
        }

        // ---- ログ・応答・監査に入力値を出さない／最後まで不変の確認 ------------------------------------------------------------
        edNow = await Ed(m, E1); v = Ver(edNow); ex = Existing(edNow);
        var sentinelOk = await m.Post(Path(E1), Req(v, custom: [.. ex, Cu(null, "sn", Sentinel, 1, null, null)]));
        Check(sentinelOk.Code == 200, "（前提）成功");
        foreach (var needle in new[] { Sentinel, "第1次募集", "冪等" }) Check(!h.Logs.Text.Contains(needle), "ログへ入力値を出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel) || x.ActorId.Contains(Sentinel))), "監査へ入力値を書かない");
        Check(await h.Db(d => d.Audits.Where(x => x.Id.StartsWith("evp:")).AllAsync(x => x.Action == "PhaseEdited" || x.Action == "PhaseDeleted" || x.Action == "PhaseActivated" || x.Action == "PhaseAutoEvaluated")), "フェーズ保存の監査はこの4種のActionだけ");
        Check(await h.Db(async d => await d.EventAdmins.CountAsync(x => x.EventId == E1) == 1 && await d.EventHeaderImages.CountAsync(x => x.EventId == E1) == 0), "担当管理者・ヘッダー画像は増減しない");
        Check(await Other(h, E1) != "" && (await h.Db(d => d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1))).RowVersion == ovRow.RowVersion + 1, "最後までフェーズ保存は概要の版を進めない（概要保存の+1だけ）");
        await SetNow(baseNow);
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.PhaseSaveUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("ph-limit"); await SeedEvent(limited, "lim-e", StoredStart, mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path("lim-e"), Req(v))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath("lim-e"))).Code == 200, "保存の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(productReadLimit: true))
        {
            var mgr = await limited.SeedUser("ph-readlimit"); await SeedEvent(limited, "lim-e", StoredStart, mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 183; i++) codes.Add((await c.Get(EditorPath("lim-e"))).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "編集用読取は製品の読取用の流量制限（固定窓180/分。181回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("ph-iplimit"); await SeedEvent(limited, "lim-e", StoredStart, mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("lim-e"), Req(v))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
