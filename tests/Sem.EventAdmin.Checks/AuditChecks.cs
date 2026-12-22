using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>イベント監査ログの閲覧API（GET .../audit。WP14 PR③）の検査。実HTTP経路・合成DB。読取専用（何も書かない）。重い検査は置かない（シードは直接投入）。</summary>
static class AuditChecks
{
    const string Sentinel = "SENTINEL-AUDIT-VIEW-5b1c";
    static string Path(string id) => $"/api/ui/events/{id}/audit";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
#pragma warning disable EF1002 // 表名は検査用の固定値（利用者入力を含まない）
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
#pragma warning restore EF1002
    });

    static async Task SeedEvent(Harness h, string id, string title, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = title, Location = "合成会場", Icon = "🎵", Description = Sentinel, DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static async Task Audit(Harness h, string id, string actor, string action, string entity, long at) => await h.Db(async d =>
    {
        d.Audits.Add(new Audit { Id = id, ActorId = actor, Action = action, EntityId = entity, At = at });
        await d.SaveChangesAsync();
    });

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("u-admin", "監査 全体管理", admin: true);
        var manager = await h.SeedUser("u-manager", "監査 担当");
        var other = await h.SeedUser("u-other", "監査 他担当");
        var general = await h.SeedUser("u-general", "監査 一般");
        var target = await h.SeedUser("u-target", "監査 追加先");
        const string E1 = "u-e1", E2 = "u-e2";
        await SeedEvent(h, E1, "監査の合成イベント", manager); await SeedEvent(h, E2, "別の合成イベント", other);
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager); var (a, _) = await h.Login(admin); var (o, _) = await h.Login(other); var (g, _) = await h.Login(general);

        // ---- 認証・権限・404統一 -----------------------------------------------------------------------------
        var before = await Counts(h);
        Check((await anon.Get(Path(E1))).Code == 401, "未認証の監査ログ閲覧は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Get(Path(E1))).Code == 403, "限定Cookie(" + kind + ")は監査ログを閲覧できない（403）");
        }
        var revoked = await h.SeedUser("u-revoked", admin: true); var (rv, rvSession) = await h.Login(revoked);
        Check((await rv.Get(Path(E1))).Code == 200, "（前提）通常セッションの全体管理者は閲覧できる");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = revoked.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Get(Path(E1))).Code == 401, "失効したセッションは401");
        var stale = await h.SeedUser("u-stale", admin: true); var (sk, _) = await h.Login(stale);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == stale.Id)).SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
        Check((await sk.Get(Path(E1))).Code == 401, "SecurityStamp不一致は401");
        var suspended = await h.SeedUser("u-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(Path(E1))).Code == 200, "（前提）担当管理者は閲覧できる");
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == suspended.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Get(Path(E1))).Code == 401, "停止中の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        var denied = new[] { await o.Get(Path(E1)), await g.Get(Path(E1)), await m.Get(Path("missing-event")), await a.Get(Path("missing-event")), await m.Get(Path(E2)) };
        Check(denied.All(r => r.Code == 404) && denied.Select(r => r.Body).Distinct().Count() == 1 && denied.Select(r => r.Headers).Distinct().Count() == 1, "他イベントの担当・一般利用者・不明IDは同じ404（本文・ヘッダーも同一）");
        var qs = await m.Get(Path(E1) + "?x=1");
        Check(qs.Code == 400 && !qs.Body.Contains("監査の合成イベント"), "クエリ文字列は400");
        var afterDenied = await Counts(h);
        Check(afterDenied.Where(kv => kv.Key is not ("AspNetUsers" or "RevokedAuthSessions")).All(kv => before[kv.Key] == kv.Value), "拒否・閲覧では何も書かない（検査用の利用者・失効の準備行を除く）");

        // ---- 空の状態・形 -------------------------------------------------------------------------------------
        var empty = await m.Get(Path(E1));
        Check(empty.Code == 200 && empty.Headers.Contains("no-store") && Keys(empty.Json()).SequenceEqual(["actors", "next", "rows", "truncated"]) && empty.Json().GetProperty("next").ValueKind == JsonValueKind.Null && empty.Json().GetProperty("rows").GetArrayLength() == 0 && !empty.Json().GetProperty("truncated").GetBoolean(), "0件は rows=[]・truncated=false（no-store）");

        // ---- シード：このイベントの各種ID（論理削除済みを含む）と他イベントの行 ------------------------------------
        await h.Db(async d =>
        {
            d.TimeParts.Add(new TimePart { Id = "u-tp1", EventId = E1, Name = "現在のパート名", DurationSeconds = 60 });
            d.TimeParts.Add(new TimePart { Id = "u-tp-del", EventId = E1, Name = "削除パートの旧名", DurationSeconds = 60, DeletedAt = "2026-02-01T00:00:00.000Z" });
            d.TimeParts.Add(new TimePart { Id = "u-tp-song", EventId = E1, Kind = "Song", SongId = "u-song1", Name = "", DurationSeconds = 0 }); // 曲のタイムパート（Name は空。曲名で補う）
            d.Songs.Add(new Song { Id = "u-song1", EventId = E1, Title = "現在の曲名", Artist = "合成" });
            d.EventQuestions.Add(new EventQuestion { Id = "u-q1", EventId = E1, Text = "現在の設問文" });
            d.EventQuestions.Add(new EventQuestion { Id = "u-q-del", EventId = E1, Text = "削除設問の旧文", DeletedAt = "2026-02-01T00:00:00.000Z" });
            d.Phases.Add(new EventPhase { Id = "u-ph-del", EventId = E1, Kind = "Custom", Name = "削除フェーズの旧名", MaxPicks = 0, IsActive = false, SortOrder = 1, DeletedAt = "2026-02-01T00:00:00.000Z" });
            d.TimeParts.Add(new TimePart { Id = "u-tp-e2", EventId = E2, Name = "他イベントのパート", DurationSeconds = 60 });
            await d.SaveChangesAsync();
        });
        long t = 1_800_000_000;
        await Audit(h, "a1", manager.Id, "EventCreated", E1, t + 1);
        await Audit(h, "a2", manager.Id, "EventOverviewSaved", E1, t + 2);
        await Audit(h, "a3", admin.Id, "TimePartEdited", "u-tp1", t + 3);
        await Audit(h, "a4", admin.Id, "TimePartDeleted", "u-tp-del", t + 4);
        await Audit(h, "a5", manager.Id, "SongPartsChanged", "u-tp1", t + 5);
        await Audit(h, "a6", manager.Id, "EventQuestionUpdated", "u-q1", t + 6);
        await Audit(h, "a7", manager.Id, "EventQuestionDeleted", "u-q-del", t + 7);
        await Audit(h, "a8", manager.Id, "PhaseDeleted", "u-ph-del", t + 8);
        await Audit(h, "a9", manager.Id, "EventAdminGranted", E1 + "/" + target.Id, t + 9);
        await Audit(h, "a10", manager.Id, "SomethingElseNew", E1, t + 10);
        await Audit(h, "a11", "ghost-user-id", "PhaseEdited", E1 + ":hidden", t + 11);
        await Audit(h, "a12", manager.Id, "TimePartEdited", "u-song1", t + 12); // 曲のID（曲の種別になる）
        // 混ざってはならない行：他イベント・イベントと無関係・IDの接頭辞だけが近い行
        await Audit(h, "x1", other.Id, "EventCreated", E2, t + 20);
        await Audit(h, "a40", manager.Id, "TimePartEdited", "u-tp-song", t - 100); // 最古（末尾）
        await Audit(h, "x2", other.Id, "TimePartEdited", "u-tp-e2", t + 21);
        await Audit(h, "x3", other.Id, "EventAdminGranted", E2 + "/" + target.Id, t + 22);
        await Audit(h, "x4", manager.Id, "ProfileQRLinkIssued", manager.Id, t + 23); // 利用者ID（イベントのIDではない）
        await Audit(h, "x5", manager.Id, "EventCreated", E1 + "0", t + 24); // 接頭辞の次の文字
        await Audit(h, "x6", manager.Id, "EventCreated", E1 + "x", t + 25);
        await Audit(h, "x7", manager.Id, "EventCreated", "U-E1", t + 26); // 大文字小文字違い
        await Audit(h, "x8", manager.Id, "EventAdminGranted", "U-E1/" + target.Id, t + 27);

        var r1 = await m.Get(Path(E1)); var j = r1.Json(); var rows = j.GetProperty("rows").EnumerateArray().ToArray();
        Check(r1.Code == 200 && rows.Length == 13 && !j.GetProperty("truncated").GetBoolean(), "このイベントの13行だけが返る（他イベント・接頭辞違い・大文字小文字違いは混ざらない）");
        Check(rows.All(x => Keys(x).SequenceEqual(["action", "actorDisplayName", "at", "category", "detail", "entityKind", "entityLabel"])), "各行の項目は at・actorDisplayName・entityKind・entityLabel・action・detail・category だけ");
        Check(rows.All(x => x.GetProperty("detail").ValueKind == JsonValueKind.Null), "Detailを書いていない行（既存形）の detail は null");
        var times = rows.Select(x => DateTimeOffset.Parse(x.GetProperty("at").GetString()!)).ToArray();
        Check(times.SequenceEqual(times.OrderByDescending(x => x)) && times[0] == DateTimeOffset.FromUnixTimeSeconds(t + 12), "新しい順（先頭は最新）");
        Check((await a.Get(Path(E1))).Json().GetProperty("rows").GetArrayLength() == 13, "全体管理者も同じ行を閲覧できる（担当でなくても）");
        Check((await o.Get(Path(E2))).Json().GetProperty("rows").GetArrayLength() == 3, "他イベントの担当管理者は自分のイベントの行だけ（3行）");

        string Row(int i, string name) => rows[i].GetProperty(name).GetString()!;
        // 並びは新しい順：a12,a11,a10,a9,...,a1
        Check(Row(0, "entityKind") == "曲" && Row(0, "entityLabel") == "現在の曲名" && Row(0, "action") == "タイムパート編集" && Row(0, "actorDisplayName") == "監査 担当", "曲のIDは種別「曲」・現在の曲名");
        Check(Row(1, "actorDisplayName") == "不明なユーザー" && Row(1, "entityKind") == "フェーズ" && Row(1, "entityLabel") == "非表示" && Row(1, "action") == "フェーズ編集", "存在しない操作者は「不明なユーザー」・フェーズは現在の名称");
        Check(Row(2, "action") == "その他の操作" && Row(2, "entityKind") == "イベント" && Row(2, "entityLabel") == "監査の合成イベント", "未知の操作は「その他の操作」・イベントは現在のイベント名");
        Check(Row(3, "entityKind") == "担当管理者" && Row(3, "entityLabel") == "監査 追加先" && Row(3, "action") == "イベント管理者追加", "<eventId>/… は種別「担当管理者」・対象の現在の表示名");
        Check(Row(4, "entityKind") == "フェーズ" && Row(4, "entityLabel") == "削除済みのフェーズ" && Row(4, "action") == "フェーズ削除", "論理削除済みのフェーズは固定文言");
        Check(Row(5, "entityKind") == "設問" && Row(5, "entityLabel") == "削除済みの設問" && Row(5, "action") == "イベント設問削除", "論理削除済みの設問は固定文言（旧文を出さない）");
        Check(Row(6, "entityLabel") == "現在の設問文" && Row(6, "action") == "イベント設問変更", "設問は現在の文面");
        Check(Row(7, "entityKind") == "タイムパート" && Row(7, "entityLabel") == "現在のパート名" && Row(7, "action") == "曲の演奏パート変更", "SongPartsChanged はタイムパートのID・曲の演奏パート変更");
        Check(Row(12, "entityKind") == "タイムパート" && Row(12, "entityLabel") == "現在の曲名", "名称が空の曲のタイムパートは曲名で表す（「タイムパート：」の空表示にしない）");
        Check(Row(8, "entityLabel") == "削除済みのタイムパート" && Row(8, "action") == "タイムパート削除" && Row(8, "actorDisplayName") == "監査 全体管理", "論理削除済みのタイムパートは固定文言");
        Check(Row(11, "action") == "イベント作成" && Row(10, "action") == "イベント概要変更", "既知の操作は日本語ラベル（EventCreated・EventOverviewSaved）");
        Check(Row(11, "category") == "設定の変更" && Row(10, "category") == "設定の変更" && Row(2, "category") == "その他" && rows.All(x => EventAuditReader.Categories.Contains(x.GetProperty("category").GetString()!)), "各行に絞り込み用の分類（固定語7つのどれか）が付く。未知の操作は「その他」");
        Check(EventAuditReader.ActionCategory("EventRolledBack") == "バックアップ・ロールバック" && EventAuditReader.ActionCategory("ManualNotificationSent") == "通知" && EventAuditReader.ActionCategory("SongPartReleased") == "参加登録・回答" && EventAuditReader.ActionCategory("ProgressRecorded") == "受付・当日進行" && EventAuditReader.ActionCategory("EventAnswersViewed") == "閲覧" && EventAuditReader.ActionCategory("ProxySubjectViewed") == "閲覧", "代表的な操作の分類（ロールバック・通知・解除・進行・閲覧）");

        // ---- 現在の名称・表示名の反映、論理削除済みフェーズ ---------------------------------------------------------
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == manager.Id)).DisplayName = "監査 担当（改名）";
            (await d.TimeParts.SingleAsync(p => p.Id == "u-tp1")).Name = "改名後のパート";
            (await d.SessionEvents.SingleAsync(x => x.Id == E1)).Title = "改名後のイベント";
            await d.SaveChangesAsync();
        });
        var renamed = (await m.Get(Path(E1))).Json().GetProperty("rows").EnumerateArray().ToArray();
        Check(renamed[0].GetProperty("actorDisplayName").GetString() == "監査 担当（改名）" && renamed.Any(x => x.GetProperty("entityLabel").GetString() == "改名後のパート") && renamed.Any(x => x.GetProperty("entityLabel").GetString() == "改名後のイベント"), "操作者の表示名・名称は現在の値（保存時の値ではない）");

        // ---- メール・内容・内部IDを返さない ---------------------------------------------------------------------------
        var body = (await m.Get(Path(E1))).Body;
        foreach (var needle in new[] { "example.invalid", "@", Sentinel, manager.Id, admin.Id, target.Id, "u-tp1", "u-q1", "u-song1", "ghost-user-id", "u-e1" })
            Check(!body.Contains(needle, StringComparison.Ordinal), "応答に出さない値：" + (needle.Length > 12 ? needle[..12] : needle));
        Check(!body.Contains("他イベントのパート") && !body.Contains("別の合成イベント"), "他イベントの名称を出さない");

        // ---- 変更内容（Detail。N04の第1段階）：書込みは後続PR。ここでは直接投入した合成の値が、そのまま・防御つきで読めること -------------
        const string DetailText = "SENTINEL-DETAIL 名称を「旧」から「新」へ <b>&\"'";
        await h.Db(async d =>
        {
            (await d.Audits.SingleAsync(x => x.Id == "a1")).Detail = DetailText;
            (await d.Audits.SingleAsync(x => x.Id == "a2")).Detail = "前\u0000半\r\n後\u202E反転\u200B\u2028終";
            (await d.Audits.SingleAsync(x => x.Id == "a3")).Detail = new string('あ', 1000);
            await d.SaveChangesAsync();
        });
        var dj = (await m.Get(Path(E1))).Json().GetProperty("rows").EnumerateArray().ToArray();
        string? Det(string action) => dj.Single(x => x.GetProperty("action").GetString() == action).GetProperty("detail").GetString();
        Check(Det("イベント作成") == DetailText, "Detailがある行は detail に文字列そのまま（HTML特殊文字も加工しない。表示側が textContent）");
        Check(Det("イベント概要変更") == "前半後反転終", "制御文字・改行・双方向制御・ゼロ幅・行区切りは読取時に除く");
        Check(dj.Count(x => x.GetProperty("detail").ValueKind == JsonValueKind.Null) == 10 && dj.Count(x => x.GetProperty("detail").ValueKind == JsonValueKind.String) == 3, "Detailのある3行だけ文字列・他10行はnull");
        Check(dj.Where(x => x.GetProperty("detail").ValueKind == JsonValueKind.String).All(x => x.GetProperty("detail").GetString()!.Length is >= 1 and <= 1000), "detail は1〜1000字");
        // 読取時の防御（保存側のCHECKを通らない値も、読取では無害化する）
        Check(EventAuditReader.CleanDetail(null) is null && EventAuditReader.CleanDetail("") is null && EventAuditReader.CleanDetail("  \t\n ") is null && EventAuditReader.CleanDetail("\u0000\u200B") is null, "空・空白・制御だけのDetailはnull");
        Check(EventAuditReader.CleanDetail(new string('a', 5000))!.Length == 1000 && EventAuditReader.CleanDetail("  " + new string('a', 5000))!.Length == 1000, "1000字を超えるDetailは1000字へ切り詰める");
        var emoji = EventAuditReader.CleanDetail(new string('a', 999) + "😀" + "zzz")!;
        Check(emoji.Length == 999 && emoji.All(c => !char.IsSurrogate(c)), "切り詰めでサロゲート対を割らない");
        Check(EventAuditReader.CleanDetail("😀名\ud800") == "😀名", "対になっていないサロゲートは除く（対は保つ）");
        await h.Db(async d => { var x = await d.Audits.SingleAsync(a => a.Id == "a1"); x.Detail = null; (await d.Audits.SingleAsync(a => a.Id == "a2")).Detail = null; (await d.Audits.SingleAsync(a => a.Id == "a3")).Detail = null; await d.SaveChangesAsync(); });
        Check((await m.Get(Path(E1))).Json().GetProperty("rows").EnumerateArray().All(x => x.GetProperty("detail").ValueKind == JsonValueKind.Null), "（後始末）Detailを戻すと全行 detail=null");

        // ---- 実際の書込み経路（担当管理者の割当）の行が、期待どおり読める -------------------------------------------------
        var ed = (await m.Get($"/api/ui/events/{E1}/admins/editor")).Json();
        var save = await m.Post($"/api/ui/events/{E1}/admins", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = ed.GetProperty("adminVersion").GetString(), ["userIds"] = new[] { manager.Id, target.Id }
        });
        Check(save.Code == 200, "（前提）担当管理者の割当を保存");
        var live = (await m.Get(Path(E1))).Json().GetProperty("rows").EnumerateArray().Single(x => DateTimeOffset.Parse(x.GetProperty("at").GetString()!) == h.Clock.Now); // 偽の時計の時刻の行（シードより過去）
        Check(live.GetProperty("action").GetString() == "イベント管理者追加" && live.GetProperty("entityKind").GetString() == "担当管理者" && live.GetProperty("entityLabel").GetString() == "監査 追加先" && live.GetProperty("actorDisplayName").GetString() == "監査 担当（改名）", "実際の割当の監査行（eventId/userId）が読める");

        // ---- LIKEワイルドカード・大文字小文字・接頭辞の誤一致が無い ----------------------------------------------------
        var w1 = await h.SeedUser("u-w1"); // _ と % を含むIDのイベントと、ワイルドカードで誤一致し得るID
        await SeedEvent(h, "w_1", "ワイルド1", w1); await SeedEvent(h, "wX1", "ワイルド2", w1); await SeedEvent(h, "w%", "ワイルド3", w1); await SeedEvent(h, "wzzz", "ワイルド4", w1);
        await Audit(h, "w1", w1.Id, "EventCreated", "w_1", t + 30); await Audit(h, "w2", w1.Id, "EventAdminGranted", "w_1/" + target.Id, t + 31);
        await Audit(h, "w3", w1.Id, "EventCreated", "wX1", t + 32); await Audit(h, "w4", w1.Id, "EventAdminGranted", "wX1/" + target.Id, t + 33);
        await Audit(h, "w5", w1.Id, "EventCreated", "w%", t + 34); await Audit(h, "w6", w1.Id, "EventAdminGranted", "w%/" + target.Id, t + 35);
        await Audit(h, "w7", w1.Id, "EventCreated", "wzzz", t + 36); await Audit(h, "w8", w1.Id, "EventAdminGranted", "wzzz/" + target.Id, t + 37);
        var (wc, _) = await h.Login(w1);
        async Task<string[]> Actions(string id) => (await wc.Get(Path(id))).Json().GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("entityKind").GetString()!).ToArray();
        Check((await Actions("w_1")).Length == 2 && (await Actions("wX1")).Length == 2, "ID中の _ は任意の1文字として扱われない（w_1 と wX1 が混ざらない）");
        Check((await Actions("w%")).Length == 2 && (await Actions("wzzz")).Length == 2, "ID中の % は任意の列として扱われない（w% と wzzz が混ざらない）");

        // ---- 書込みなし・ログにメール等を出さない ----------------------------------------------------------------------
        var snap = await Counts(h); await m.Get(Path(E1)); await a.Get(Path(E1)); await o.Get(Path(E1));
        Check((await Counts(h)).All(kv => snap[kv.Key] == kv.Value), "閲覧は何も書かない（全表の行数が不変）");
        foreach (var needle in new[] { "example.invalid", "監査 担当", Sentinel, "SENTINEL-DETAIL" }) Check(!h.Logs.Text.Contains(needle), "ログへメール・表示名・内容・変更内容を出さない");
    }

    /// <summary>上限（100件）・truncated・同時刻の並び。別のイベントを使い、投入は1回のSaveChanges。</summary>
    public static async Task RunLimitAsync(Harness h)
    {
        var mgr = await h.SeedUser("ul-mgr", "上限 担当");
        await SeedEvent(h, "ul-e1", "上限イベント", mgr); await SeedEvent(h, "ul-e2", "上限の別イベント", mgr); await SeedEvent(h, "ul-e3", "同時刻のイベント", mgr); await SeedEvent(h, "ul-e4", "同一秒の多数行", mgr);
        long t = 1_900_000_000;
        await h.Db(async d =>
        {
            for (var i = 0; i < 130; i++) d.Audits.Add(new Audit { Id = $"ul-{i:000}", ActorId = mgr.Id, Action = "EventOverviewSaved", EntityId = "ul-e1", At = t + i });
            for (var i = 0; i < 100; i++) d.Audits.Add(new Audit { Id = $"um-{i:000}", ActorId = mgr.Id, Action = "EventOverviewSaved", EntityId = "ul-e2", At = t + i });
            // 同時刻の101行：切り捨てられるのは最初に書いた1行（rowidの降順＝後に書いた行が先。Idの大小には依らない。Idはランダム）。
            // EFは1回のSaveChanges内の挿入をキー順に並べ替えるため、書いた順を作るには1行ずつ保存する（実運用の監査も操作ごとの別トランザクション）。
            for (var i = 0; i < 101; i++) { d.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = mgr.Id, Action = i == 0 ? "EventCreated" : "EventOverviewSaved", EntityId = "ul-e3", At = t }); await d.SaveChangesAsync(); }
            // 同一秒に150行（Idはランダム）。直近の10行だけ別Actionにし、先頭100件に必ず含まれ、書いた順の逆（新しい順）で並ぶことを確かめる。
            for (var i = 0; i < 150; i++) { d.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = mgr.Id, Action = i >= 140 ? "TimePartAdded" : "EventOverviewSaved", EntityId = "ul-e4", Detail = $"n{i:000}", At = t }); await d.SaveChangesAsync(); }
            await d.SaveChangesAsync();
        });
        var (c, _) = await h.Login(mgr);
        var r = (await c.Get("/api/ui/events/ul-e1/audit")).Json(); var rows = r.GetProperty("rows").EnumerateArray().ToArray();
        var ats = rows.Select(x => DateTimeOffset.Parse(x.GetProperty("at").GetString()!).ToUnixTimeSeconds()).ToArray();
        Check(rows.Length == 100 && r.GetProperty("truncated").GetBoolean() && ats[0] == t + 129 && ats[^1] == t + 30 && ats.SequenceEqual(ats.OrderByDescending(x => x)), "130行は新しい順に100件・truncated=true（最古30件は切り捨て）");
        var r2 = (await c.Get("/api/ui/events/ul-e2/audit")).Json();
        Check(r2.GetProperty("rows").GetArrayLength() == 100 && !r2.GetProperty("truncated").GetBoolean(), "ちょうど100行は100件・truncated=false");
        var r3 = (await c.Get("/api/ui/events/ul-e3/audit")).Json();
        Check(r3.GetProperty("rows").GetArrayLength() == 100 && r3.GetProperty("truncated").GetBoolean() && r3.GetProperty("rows").EnumerateArray().All(x => x.GetProperty("action").GetString() == "イベント概要変更"), "同時刻の101行は100件・truncated=true・最初に書いた行が切り捨てられる");
        // 同一秒に150行：先頭100件は書いた順の逆（n149 → n050）。何度読んでも同じ。
        var r4 = (await c.Get("/api/ui/events/ul-e4/audit")).Json(); var rows4 = r4.GetProperty("rows").EnumerateArray().ToArray();
        var details4 = rows4.Select(x => x.GetProperty("detail").GetString()).ToArray();
        Check(rows4.Length == 100 && r4.GetProperty("truncated").GetBoolean() && details4.SequenceEqual(Enumerable.Range(0, 100).Select(i => $"n{149 - i:000}")), "同一秒の150行は後に書いた行が先・先頭100件に直近の行が必ず入る（Idの大小に依らない）");
        var r4b = (await c.Get("/api/ui/events/ul-e4/audit")).Json().GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("detail").GetString()).ToArray();
        Check(r4b.SequenceEqual(details4), "同じ読取は何度でも同じ並び");

        // ---- ページ送り（T56 PR-3）：next を before に渡すと、重なりも抜けもなく古い方へ続く ----
        string Q(string e, string q) => "/api/ui/events/" + e + "/audit" + q;
        var nx = r4.GetProperty("next").GetString();
        Check(nx is not null && nx.Split('.').Length == 2, "truncated のときは next（秒.行番号）を返す");
        var p2 = (await c.Get(Q("ul-e4", "?before=" + nx))).Json(); var rows4b = p2.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("detail").GetString()).ToArray();
        Check(rows4b.SequenceEqual(Enumerable.Range(0, 50).Select(i => $"n{49 - i:000}")) && !p2.GetProperty("truncated").GetBoolean() && p2.GetProperty("next").ValueKind == JsonValueKind.Null, "続きは同一秒でも重ならず（n049→n000の50件）、最後は next=null");
        var q1 = (await c.Get(Q("ul-e1", ""))).Json(); var q2 = (await c.Get(Q("ul-e1", "?before=" + q1.GetProperty("next").GetString()))).Json();
        var q2ats = q2.GetProperty("rows").EnumerateArray().Select(x => DateTimeOffset.Parse(x.GetProperty("at").GetString()!).ToUnixTimeSeconds()).ToArray();
        Check(q2ats.Length == 30 && q2ats[0] == t + 29 && q2ats[^1] == t && !q2.GetProperty("truncated").GetBoolean(), "130行は2ページ目に残り30件（t+29→t）");

        // ---- 期間・操作者の絞り込み（日本時間の日付。t は 2030-03-18 02:46:40 JST） ----
        var d18 = (await c.Get(Q("ul-e1", "?from=2030-03-18&to=2030-03-18"))).Json();
        Check(d18.GetProperty("rows").GetArrayLength() == 100 && d18.GetProperty("truncated").GetBoolean(), "期間（その日を含む）：該当する130行から100件＋続き");
        Check((await c.Get(Q("ul-e1", "?to=2030-03-17"))).Json().GetProperty("rows").GetArrayLength() == 0 && (await c.Get(Q("ul-e1", "?from=2030-03-19"))).Json().GetProperty("rows").GetArrayLength() == 0, "範囲外の日付は0件");
        var actorKey = q1.GetProperty("actors")[0].GetProperty("key").GetString()!;
        Check(q1.GetProperty("actors").GetArrayLength() == 1 && q1.GetProperty("actors")[0].GetProperty("displayName").GetString() == "上限 担当" && Keys(q1.GetProperty("actors")[0]).SequenceEqual(["displayName", "key"]) && actorKey.Length == 16 && !actorKey.Contains("ul-mgr") && !q1.GetRawText().Contains(mgr.Id), "操作者の候補は表示名と不透明な鍵だけ（内部IDを返さない）");
        Check((await c.Get(Q("ul-e1", "?actor=" + actorKey))).Json().GetProperty("rows").GetArrayLength() == 100 && (await c.Get(Q("ul-e1", "?actor=0123456789abcdef"))).Json().GetProperty("rows").GetArrayLength() == 0, "操作者で絞る。知らない鍵は0件（存在の手掛かりにならない）");
        Check((await c.Get(Q("ul-e1", "?actor=" + actorKey + "&from=2030-03-19"))).Json().GetProperty("rows").GetArrayLength() == 0, "操作者と期間は同時に効く");
        foreach (var bad in new[] { "?x=1", "?before=1", "?before=a.b", "?before=1.2.3", "?from=2030-3-18", "?from=2030-02-30", "?from=2030-03-18&from=2030-03-18", "?from=2030-03-19&to=2030-03-18", "?actor=ABCDEF0123456789", "?actor=abc", "?before=" + new string('1', 40) + ".1" })
            Check((await c.Get(Q("ul-e1", bad))).Code == 400, "不正な絞り込み・ページ指定は400：" + bad);
    }
}
