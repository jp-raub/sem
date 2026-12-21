#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 本人の開始通知（パートごとON/OFF）の保存API（WP24 PR③）の検査。実HTTP経路・合成DB・偽の時計。実Pushの送信・外部通信はしない（Push購読が無くても保存できる）。
/// 保存結果は通知の読取（GET /api/ui/events/{id}/notifications）でも確認し、読取の既存の可視判定が共通化後も変わらないことを同時に確かめる。
/// </summary>
static class StartNotificationChecks
{
    static string Path(string eventId, string partId) => $"/api/ui/events/{eventId}/notifications/starts/{partId}";
    static object On => new { enabled = true };
    static object Off => new { enabled = false };
    static bool En(Resp r) => r.Json().GetProperty("enabled").GetBoolean();
    static long Ver(Resp r) => r.Json().GetProperty("version").GetInt64();

    static async Task<string> Fp(Harness h, string table, string where = "1=1") => await h.Db(async d =>
    {
        var connection = d.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" WHERE {where} ORDER BY rowid";
            await using var reader = await command.ExecuteReaderAsync();
            var text = new StringBuilder();
            while (await reader.ReadAsync())
            {
                for (var i = 0; i < reader.FieldCount; i++) text.Append(reader.GetName(i)).Append('=').Append(reader.IsDBNull(i) ? "<null>" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
                text.Append('\n');
            }
            return text.ToString();
        }
        finally { await connection.CloseAsync(); }
    });
    static async Task<Dictionary<string, string>> All(Harness h)
    {
        var names = await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").ToListAsync());
        var result = new Dictionary<string, string>();
        foreach (var n in names) result[n] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await Fp(h, n))));
        return result;
    }
    static string Changed(Dictionary<string, string> a, Dictionary<string, string> b) => string.Join(",", a.Keys.Where(k => a[k] != b[k]).OrderBy(k => k));

    static Task<List<PartStartPreference>> Prefs(Harness h, string? userId = null, string? eventId = null) =>
        h.Db(d => d.Set<PartStartPreference>().AsNoTracking().Where(p => (userId == null || p.UserId == userId) && (eventId == null || p.EventId == eventId)).OrderBy(p => p.PartId).ToListAsync());
    static async Task<PartStartPreference?> Pref(Harness h, string userId, string eventId, string partId) => (await Prefs(h, userId, eventId)).SingleOrDefault(p => p.PartId == partId);

    /// <summary>合成イベント。Hidden／Viewの2フェーズ。パートは曲1（s1）・転換（t1）・曲2（s2）。開始時刻で通常は Hidden→View が時計で決まる。</summary>
    static async Task SeedEvent(Harness h, string id, string scheduled, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の通知 " + id, Location = "合成会場", Icon = "🎵", ScheduledDate = scheduled, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true,
            CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1, DefaultPrepSeconds = 600, RoundStarts = false,
            Phases = [new() { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "hidden", SortOrder = 0 }, new() { Id = id + ":view", EventId = id, Kind = "View", Name = "view", SortOrder = 1 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
        d.Songs.AddRange(new Song { Id = id + ":s1", EventId = id, Title = "合成の曲1", PerformanceSeconds = 270, SortOrder = 1 }, new Song { Id = id + ":s2", EventId = id, Title = "合成の曲2", PerformanceSeconds = 200, SortOrder = 3 });
        await d.SaveChangesAsync();
        d.TimeParts.AddRange(new TimePart { Id = id + ":p1", EventId = id, Kind = "Song", SongId = id + ":s1", SortOrder = 1 }, new TimePart { Id = id + ":t1", EventId = id, Kind = "Transition", Name = "転換", DurationSeconds = 300, SortOrder = 2 },
            new TimePart { Id = id + ":p2", EventId = id, Kind = "Song", SongId = id + ":s2", SortOrder = 3 }, new TimePart { Id = id + ":px", EventId = id, Kind = "Transition", Name = "削除済み", DurationSeconds = 60, SortOrder = 4, DeletedAt = "2026-02-01T00:00:00.000Z" });
        await d.SaveChangesAsync();
    });

    static async Task<Resp> Notifications(Client c, string eventId) => await c.Get($"/api/ui/events/{eventId}/notifications");
    static bool ReadEnabled(Resp r, string partId) => r.Json().GetProperty("selected").GetProperty("parts").EnumerateArray().Single(p => p.GetProperty("id").GetString() == partId).GetProperty("enabled").GetBoolean();

    // フレームワークの要求トレース（リクエストパスを含む "Request starting/finished"・ルーティング・エンドポイント実行の行）を除いたうえで、秘密に準じる値を含むログ行。アプリのコードはログを書かない。
    static List<string> Leaks(Harness h, params string[] tokens) => h.Logs.Lines.Where(l => tokens.Any(l.Contains) &&
        !(l.StartsWith("Request ") || l.Contains("request path") || l.StartsWith("Executing endpoint") || l.StartsWith("Executed endpoint") || l.StartsWith("Executing "))).ToList();

    static readonly Action<EventAdminOptions> Wide = o => o.PushStartSaveUserPermitLimit = 100000;

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(Wide);
        var alice = await h.SeedUser("sn-alice"); var bob = await h.SeedUser("sn-bob"); var admin = await h.SeedUser("sn-admin", admin: true); var host = await h.SeedUser("sn-host"); var other = await h.SeedUser("sn-other");
        // 現在 2026-10-26T00:00Z。vis＝開始済み（View）、hid＝未来（Hidden。担当者・全体管理者だけに見える）、hid2＝別の担当者のHidden。
        await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z"); await SeedEvent(h, "hid", "2026-10-26T05:00:00.000Z", host); await SeedEvent(h, "hid2", "2026-10-26T06:00:00.000Z", other);
        var anon = h.NewClient(); var (ca, _) = await h.Login(alice); var (cb, _) = await h.Login(bob); var (cx, _) = await h.Login(admin); var (ch, _) = await h.Login(host);
        var baseline = await All(h);

        // ---- OFFが既定値：行なし＆OFFは何も作らない --------------------------------------------------------------------------------------------------
        var r0 = await ca.Post(Path("vis", "vis:p1"), Off);
        Check(r0.Code == 200 && !En(r0) && Ver(r0) == 0 && r0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["enabled", "version"]), "行なし＆OFF：200 {enabled:false, version:0}（他の項目なし）。実際：" + r0.Body);
        Check(Changed(baseline, await All(h)) == "" && r0.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "行なし＆OFFは何も書かず、no-store");

        // ---- ON：行作成。進行が無ければ ArmedProgressVersion は null ---------------------------------------------------------------------------------
        var before = await All(h);
        var r1 = await ca.Post(Path("vis", "vis:p1"), On);
        var row = await Pref(h, alice.Id, "vis", "vis:p1");
        var t0 = h.Clock.Now.ToUnixTimeSeconds();
        Check(r1.Code == 200 && En(r1) && Ver(r1) == 1 && row is { Enabled: true, Version: 1 } && row.ChangedAt == t0 && row.ArmedAt == t0 && row.ArmedProgressVersion is null, "行なし＆ON：Version=1・ArmedAt/ChangedAt＝現在・進行なしはArmedProgressVersion=null。実際：" + r1.Body);
        Check(Changed(before, await All(h)) == "PartStartPreferences", "保存で変わるのは PartStartPreferences だけ（監査・Push端末・進行などは不変）");
        Check((await h.Db(d => d.PushDevices.CountAsync())) == 0, "（前提）Push購読は1件も無くても保存できた");
        Check(ReadEnabled(await Notifications(ca, "vis"), "vis:p1"), "通知の読取に保存結果（ON）が反映される");

        // ---- 同値：冪等（変更なし） -----------------------------------------------------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var fp = await Fp(h, "PartStartPreferences");
        var r2 = await ca.Post(Path("vis", "vis:p1"), On);
        Check(r2.Code == 200 && En(r2) && Ver(r2) == 1 && await Fp(h, "PartStartPreferences") == fp, "同値（ON→ON）は200・Version据え置き・行は不変（時刻も更新しない）");

        // ---- OFF：Armed 2列をnull・Version加算 -------------------------------------------------------------------------------------------------------
        var r3 = await ca.Post(Path("vis", "vis:p1"), Off);
        row = await Pref(h, alice.Id, "vis", "vis:p1");
        var t1 = h.Clock.Now.ToUnixTimeSeconds();
        Check(r3.Code == 200 && !En(r3) && Ver(r3) == 2 && row is { Enabled: false, Version: 2 } && row.ChangedAt == t1 && row.ArmedAt is null && row.ArmedProgressVersion is null, "ON→OFF：Version=2・ChangedAt更新・Armed 2列がnull。実際：" + r3.Body);
        Check(!ReadEnabled(await Notifications(ca, "vis"), "vis:p1"), "通知の読取に保存結果（OFF）が反映される");
        fp = await Fp(h, "PartStartPreferences");
        var r4 = await ca.Post(Path("vis", "vis:p1"), Off);
        Check(r4.Code == 200 && !En(r4) && Ver(r4) == 2 && await Fp(h, "PartStartPreferences") == fp, "同値（OFF→OFF）は200・Version据え置き・行は不変");

        // ---- 再ON：進行の RowVersion を ArmedProgressVersion へ。Version は更に加算 --------------------------------------------------------------------
        await h.Db(async d => { d.EventProgressStates.Add(new EventProgressState { EventId = "vis", RowVersion = 7, SourceVersion = 1, PlanJson = "{}", CreatedAt = "2026-10-25T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var r5 = await ca.Post(Path("vis", "vis:p1"), On);
        row = await Pref(h, alice.Id, "vis", "vis:p1");
        Check(r5.Code == 200 && En(r5) && Ver(r5) == 3 && row is { Enabled: true, Version: 3 } && row.ArmedAt == h.Clock.Now.ToUnixTimeSeconds() && row.ArmedProgressVersion == 7, "OFF→ON：Version=3・ArmedAt＝再武装の時刻・ArmedProgressVersion＝進行のRowVersion(7)。実際：" + r5.Body);
        var r6 = await ca.Post(Path("vis", "vis:p2"), On);
        Check(r6.Code == 200 && Ver(r6) == 1 && (await Pref(h, alice.Id, "vis", "vis:p2"))!.ArmedProgressVersion == 7, "別パートも独立に保存される（Version=1・進行7）");
        Check((await ca.Post(Path("vis", "vis:t1"), On)).Code == 200 && (await ca.Post(Path("vis", "vis:p1"), new { enabled = true })).Code == 200, "転換パートも保存できる");

        // ---- 他人の設定は読まず・変えない ------------------------------------------------------------------------------------------------------------
        await cb.Post(Path("vis", "vis:p1"), On);
        var bobFp = await Fp(h, "PartStartPreferences", $"\"UserId\"='{bob.Id}'"); var aliceOther = await Fp(h, "PartStartPreferences", $"\"UserId\"='{alice.Id}' AND \"PartId\"<>'vis:p1'");
        await ca.Post(Path("vis", "vis:p1"), Off); await ca.Post(Path("vis", "vis:p1"), On);
        Check(await Fp(h, "PartStartPreferences", $"\"UserId\"='{bob.Id}'") == bobFp && await Fp(h, "PartStartPreferences", $"\"UserId\"='{alice.Id}' AND \"PartId\"<>'vis:p1'") == aliceOther, "他人の行・自分の別パートの行は変わらない");
        Check(!ReadEnabled(await Notifications(cx, "vis"), "vis:p1"), "別の利用者（全体管理者）から見て、他人のONは反映されない（本人の行だけ）");
        Check(r1.Body.Contains(alice.Id) == false && !r1.Body.Contains("vis") , "応答に利用者IDやイベントの情報を含めない");

        // ---- 404の同一性：不存在／Hiddenで担当外／時刻表にない・長すぎるID／不正な文字 ---------------------------------------------------------------
        before = await All(h);
        var notFounds = new List<(string Label, Resp R)>
        {
            ("不存在イベント", await ca.Post(Path("nope", "vis:p1"), On)),
            ("Hiddenで担当外（一般）", await ca.Post(Path("hid", "hid:p1"), On)),
            ("Hiddenで担当外（別イベントの担当者）", await ch.Post(Path("hid2", "hid2:p1"), On)),
            ("時刻表にないパート", await ca.Post(Path("vis", "nope"), On)),
            ("削除済みパート", await ca.Post(Path("vis", "vis:px"), On)),
            ("別イベントのパート", await ca.Post(Path("vis", "hid:p1"), On)),
            ("パートID101字", await ca.Post(Path("vis", new string('p', 101)), On)),
            ("イベントID129字", await ca.Post(Path(new string('e', 129), "vis:p1"), On)),
            ("空白・日本語の文字を含むパートID", await ca.Post(Path("vis", "a%20%E3%81%82b"), On)),
            ("ドットだけのパートID", await ca.Post(Path("vis", "..."), On)),
            ("空白のパートID", await ca.Post(Path("vis", "%20"), On)),
            ("大文字小文字違い", await ca.Post(Path("vis", "VIS:P1"), On)),
        };
        var first = notFounds[0].R;
        foreach (var (label, r) in notFounds) Check(r.Code == 404 && r.Body == first.Body && r.Headers == first.Headers, "404が同一（本文・ヘッダー）：" + label + "。実際：" + r.Code + " " + r.Body);
        var nul = await ca.Post(Path("vis", "%00x"), On); // NULを含むパスはKestrelが先に拒否する（アプリへ届かない）
        Check(nul.Code is 400 or 404, "NUL文字を含むパートIDは拒否される。実際：" + nul.Code);
        Check(Changed(before, await All(h)) == "" && (await Prefs(h, alice.Id, "hid")).Count == 0, "404では何も書かない");
        Check((await Notifications(ca, "hid")).Code == 404, "（既存の読取）Hiddenで担当外は読取でも404");
        // 見える側：担当者・全体管理者は Hidden でも保存できる（読取の可視判定と同じ）。担当違いは読取も404
        Check((await ch.Post(Path("hid", "hid:p1"), On)).Code == 200 && (await cx.Post(Path("hid", "hid:p1"), On)).Code == 200 && (await cx.Post(Path("hid2", "hid2:p1"), On)).Code == 200, "Hiddenでも担当者・全体管理者は保存できる");
        Check((await Notifications(ch, "hid")).Code == 200 && ReadEnabled(await Notifications(ch, "hid"), "hid:p1") && (await Notifications(ch, "hid2")).Code == 404, "読取側の可視判定と一致（担当者は担当イベントだけ）");
        // 開始時刻を過ぎればHiddenが解除され、一般にも見えて保存できる（時計だけで判定）
        h.Clock.Advance(TimeSpan.FromHours(6));
        var late = await ca.Post(Path("hid", "hid:p1"), On);
        Check(late.Code == 200 && Ver(late) == 1, "開始時刻を過ぎて View になれば一般の利用者も保存できる。実際：" + late.Body);
        h.Clock.Advance(-TimeSpan.FromHours(6));

        // ---- 認可 ----------------------------------------------------------------------------------------------------------------------------------
        var stale = await h.SeedUser("sn-stale"); var (cs, _) = await h.Login(stale);
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET SecurityStamp='changed' WHERE Id={0}", stale.Id));
        before = await All(h);
        Check((await anon.Post(Path("vis", "vis:p1"), On)).Code == 401, "未認証は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{alice.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Post(Path("vis", "vis:p1"), Off)).Code == 403, $"用途限定セッション（{scheme}）は403");
        }
        Check((await cs.Post(Path("vis", "vis:p1"), On)).Code == 401, "SecurityStamp が変わったセッションは401");
        Check(Changed(before, await All(h)) == "", "認可で拒否された操作は何も書かない");
    }

    // 入力・境界：bool以外・過不足・型違い・CSRF・Origin・本文上限・クエリ・method。
    public static async Task RunBoundaryAsync()
    {
        await using var h = await Harness.StartAsync(Wide);
        var alice = await h.SeedUser("sb-alice"); await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z");
        var (c, _) = await h.Login(alice); var path = Path("vis", "vis:p1");
        var before = await All(h);
        foreach (var bad in new[] { "{}", "[]", "true", "null", "\"x\"", "{\"enabled\":\"true\"}", "{\"enabled\":1}", "{\"enabled\":0}", "{\"enabled\":null}", "{\"enabled\":[]}", "{\"enabled\":{}}", "{\"Enabled\":true}", "{\"enabled\":true,\"x\":1}", "{\"enabled\":true,\"enabled\":false}", "{\"enabled\":true,\"userId\":\"x\"}", "{\"x\":true}", "{\"enabled\":", "" })
        {
            var r = await c.Send(HttpMethod.Post, path, bad);
            Check(r.Code == 400 && !r.Body.Contains("enabled\":true"), "不正な本文は400（" + (bad.Length == 0 ? "空" : bad) + "）。実際：" + r.Code);
        }
        Check(Changed(before, await All(h)) == "", "不正な入力では何も書かない");
        var ok = JsonSerializer.Serialize(On);
        Check((await c.Send(HttpMethod.Post, path, ok, csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await c.Send(HttpMethod.Post, path, ok, csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await c.Send(HttpMethod.Post, path, ok, origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await c.Send(HttpMethod.Post, path, ok, sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await c.Send(HttpMethod.Post, path + "?x=1", ok)).Code == 400, "クエリ文字列は400");
        Check((await c.Send(HttpMethod.Post, path, ok, contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(StartNotificationEndpoints.BodyLimit == 1024 && (await c.Send(HttpMethod.Post, path, new string('x', StartNotificationEndpoints.BodyLimit + 1))).Code == 413, "本文上限（1KiB）超は413");
        Check((await c.Send(HttpMethod.Put, path, ok)).Code == 405 && (await c.Get(path)).Code == 405, "許可されないmethodは405");
        var refused = await c.Send(HttpMethod.Post, path, "{}");
        Check(refused.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && !refused.Body.Contains("vis"), "拒否応答もno-storeで、入力・ID・例外を含まない");
        Check(Changed(before, await All(h)) == "", "境界での拒否では何も書かない");
        Check((await c.Send(HttpMethod.Post, path, ok)).Code == 200, "（復旧）正しい要求は通る");
        Check(Leaks(h, "vis:p1", alice.Id).Count == 0, "アプリのコードはログへ利用者ID・パートIDを出さない。実際：" + string.Join(" / ", Leaks(h, "vis:p1", alice.Id).Take(3)));
    }

    // 並行：同じ利用者・同じパートへのON/OFFの同時送信。BEGIN IMMEDIATE の直列化により500なし・最終状態が一貫。数回反復する。
    public static async Task RunConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync(Wide);
        await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z");
        for (var round = 0; round < 5; round++)
        {
            var u = await h.SeedUser("sc-" + round); var v = await h.SeedUser("sc-v" + round);
            var clients = new List<Client>(); for (var i = 0; i < 4; i++) clients.Add((await h.Login(u)).Client);
            var (cv, _) = await h.Login(v);
            await cv.Post(Path("vis", "vis:p1"), On); var vFp = await Fp(h, "PartStartPreferences", $"\"UserId\"='{v.Id}'");
            // 2つのDbContext（別スコープ）から同じパートを交互にON/OFF。20並列。
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => clients[i % clients.Count].Post(Path("vis", "vis:p1"), i % 2 == 0 ? On : Off)));
            var row = await Pref(h, u.Id, "vis", "vis:p1");
            Check(results.All(r => r.Code == 200), "並行のON/OFFは全て200（500・409なし）。実際：" + string.Join(",", results.Select(r => r.Code)));
            Check(row is not null && row.Version >= 1 && (row.Enabled ? row.ArmedAt is not null : row.ArmedAt is null && row.ArmedProgressVersion is null), "最終状態が一貫（ON⇔Armedあり・OFF⇒Armed 2列null）。Version=" + row?.Version);
            Check(results.Where(r => En(r)).All(r => Ver(r) >= 1) && results.Max(Ver) == row!.Version && (await Prefs(h, u.Id, "vis")).Count == 1, "応答のVersionは最終Version以下で、行は1つ（二重作成なし）");
            // 同一値の同時送信：行は1つ・Version=1
            var u2 = await h.SeedUser("sc2-" + round); var (c2, _) = await h.Login(u2);
            var same = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => c2.Post(Path("vis", "vis:p2"), On)));
            Check(same.All(r => r.Code == 200 && En(r) && Ver(r) == 1) && (await Prefs(h, u2.Id, "vis")).Single().Version == 1, "同じ値のON同時送信は全て200・Version=1・行1つ");
            Check(await Fp(h, "PartStartPreferences", $"\"UserId\"='{v.Id}'") == vFp, "並行中も他人の行は不変");
        }
    }

    // 途中失敗の巻き戻し（トリガー注入）。
    public static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync(Wide);
        var alice = await h.SeedUser("sr-alice"); await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z"); var (c, _) = await h.Login(alice);
        var path = Path("vis", "vis:p1");
        async Task Trigger(string when, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON PartStartPreferences BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        // 挿入の失敗：行なし・他の表も不変
        var before = await All(h); await Trigger("INSERT", "sn_fail_ins");
        var failed = await c.Post(path, On);
        Check(failed.Code == 500 && Changed(before, await All(h)) == "" && !failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "挿入の失敗は500・固定語・全テーブル不変。実際：" + failed.Code + " " + failed.Body);
        await Drop("sn_fail_ins");
        Check((await c.Post(path, On)).Code == 200 && Ver(await c.Post(path, On)) == 1, "失敗は記録を残さず、同じ入力で再送できる");
        // 更新の失敗：旧行のまま
        var fp = await Fp(h, "PartStartPreferences"); before = await All(h); await Trigger("UPDATE", "sn_fail_upd");
        var failedUpdate = await c.Post(path, Off);
        Check(failedUpdate.Code == 500 && await Fp(h, "PartStartPreferences") == fp && Changed(before, await All(h)) == "", "更新の失敗は500・旧行は不変");
        await Drop("sn_fail_upd");
        var recovered = await c.Post(path, Off);
        Check(recovered.Code == 200 && !En(recovered) && Ver(recovered) == 2, "（復旧）失敗後の再送が通る");
        // 読取の失敗（表が無い）
        await h.Db(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE PartStartPreferences RENAME TO PartStartPreferencesX;"));
        var broken = await c.Post(path, On);
        await h.Db(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE PartStartPreferencesX RENAME TO PartStartPreferences;"));
        Check(broken.Code == 500 && !broken.Body.Contains("PartStart"), "読取の失敗は500・固定語");
        Check(Leaks(h, alice.Id, "vis:p1").Count == 0, "失敗時もログへ利用者ID・パートIDを出さない（EF Core標準の失敗記録はSQL値を含まない）");
    }


    // 一括設定（T66）：「全曲」「自分が演奏者」。状態は持たず、各曲の設定（PartStartPreferences）をその場で書き換える。
    public static async Task RunBulkAsync()
    {
        await using var h = await Harness.StartAsync(Wide);
        var alice = await h.SeedUser("sb-alice"); var bob = await h.SeedUser("sb-bob");
        await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z"); await SeedEvent(h, "hid", "2026-10-26T05:00:00.000Z", bob);
        await h.Db(async d =>
        {
            d.EventPartDefinitions.Add(new EventPartDefinition { Id = "vis:def", EventId = "vis", Name = "Vo", NormalizedName = "vo", Category = "Sing" });
            await d.SaveChangesAsync();
            d.SongParts.AddRange(new SongPart { Id = "vis:sp1", EventId = "vis", SongId = "vis:s1", PartDefinitionId = "vis:def", AssignedUserId = alice.Id, PhaseId = "vis:view" },
                new SongPart { Id = "vis:sp2", EventId = "vis", SongId = "vis:s2", PartDefinitionId = "vis:def", AssignedUserId = bob.Id, PhaseId = "vis:view" });
            await d.SaveChangesAsync();
        });
        var (ca, _) = await h.Login(alice); var (cb, _) = await h.Login(bob); var anon = h.NewClient();
        const string bulk = "/api/ui/events/vis/notifications/starts";
        static string Ids(Resp r) => string.Join(",", r.Json().GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("id").GetString() + "=" + p.GetProperty("enabled").GetBoolean()));

        // 自分が演奏者：担当の曲（p1）だけON、ほかの曲（p2）はOFF。曲以外の行（転換 t1）は触らない。
        var before = await All(h);
        var m = await ca.Post(bulk, new { mode = "Mine" });
        var t0 = h.Clock.Now.ToUnixTimeSeconds();
        var p1 = await Pref(h, alice.Id, "vis", "vis:p1");
        Check(m.Code == 200 && Ids(m) == "vis:p1=True,vis:p2=False" && m.Json().GetProperty("mode").GetString() == "Mine" && m.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["mode", "parts"]), "自分が演奏者：担当の曲だけON・ほかはOFF。実際：" + m.Body);
        Check(p1 is { Enabled: true, Version: 1 } && p1.ArmedAt == t0 && await Pref(h, alice.Id, "vis", "vis:p2") is null && await Pref(h, alice.Id, "vis", "vis:t1") is null, "ONの曲はその時刻を基準にし、OFFで行が無い曲・曲以外の行は何も作らない");
        Check(Changed(before, await All(h)) == "PartStartPreferences", "一括で変わるのは PartStartPreferences だけ");
        Check(ReadEnabled(await Notifications(ca, "vis"), "vis:p1") && !ReadEnabled(await Notifications(ca, "vis"), "vis:p2"), "通知の読取に反映される");

        // 全曲：全曲がON。すでにONの曲は不変（Version据え置き）。
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var a = await ca.Post(bulk, new { mode = "All" });
        var p1b = await Pref(h, alice.Id, "vis", "vis:p1"); var p2 = await Pref(h, alice.Id, "vis", "vis:p2");
        Check(a.Code == 200 && Ids(a) == "vis:p1=True,vis:p2=True" && p1b is { Version: 1 } && p1b.ArmedAt == t0 && p2 is { Enabled: true, Version: 1 } && p2.ArmedAt == h.Clock.Now.ToUnixTimeSeconds() && await Pref(h, alice.Id, "vis", "vis:t1") is null, "全曲：全曲がON・すでにONの曲は不変・新しくONにした曲は現在時刻が基準。実際：" + a.Body);

        // 個別の変更の後に押し直すと、ボタンの内容に揃う（自分が演奏者＝担当外はOFFへ戻る）。
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await ca.Post(Path("vis", "vis:p1"), Off);
        var m2 = await ca.Post(bulk, new { mode = "Mine" });
        var p1c = await Pref(h, alice.Id, "vis", "vis:p1"); var p2c = await Pref(h, alice.Id, "vis", "vis:p2");
        Check(m2.Code == 200 && Ids(m2) == "vis:p1=True,vis:p2=False" && p1c is { Enabled: true, Version: 3 } && p2c is { Enabled: false, Version: 2, ArmedAt: null }, "押し直すと各曲が内容に揃う（p1：OFF→ON、p2：ON→OFF）。実際：" + m2.Body);

        // 他人の設定は読まず・変えない。
        var bobPrefs = await Prefs(h, bob.Id, "vis");
        Check(bobPrefs.Count == 0, "他の利用者の設定は作られない");
        var mb = await cb.Post(bulk, new { mode = "Mine" });
        Check(mb.Code == 200 && Ids(mb) == "vis:p1=False,vis:p2=True" && (await Pref(h, alice.Id, "vis", "vis:p1"))!.Version == 3, "別の利用者の一括は本人の曲だけに効き、他人の行は変えない");

        // 入力の検査：本文は {mode:"All"|"Mine"} だけ。見えないイベントは404・未認証は401。
        var fp = await Fp(h, "PartStartPreferences");
        var bad = new object[] { new { mode = "None" }, new { mode = 1 }, new { }, new { mode = "All", extra = 1 }, new { enabled = true } };
        var codes = new List<int>(); foreach (var b in bad) codes.Add((await ca.Post(bulk, b)).Code);
        Check(codes.All(x => x == 400) && await Fp(h, "PartStartPreferences") == fp, "不正な本文は400で何も書かない。実際：" + string.Join(",", codes));
        Check((await ca.Post("/api/ui/events/hid/notifications/starts", new { mode = "All" })).Code == 404 && (await ca.Post("/api/ui/events/none/notifications/starts", new { mode = "All" })).Code == 404, "見えないイベント・不存在は同じ404");
        Check((await anon.Post(bulk, new { mode = "All" })).Code is 401 or 403, "未認証は書けない");
        Check(await Fp(h, "PartStartPreferences") == fp, "拒否では何も書かない");
    }

    // 流量：ユーザー別（既定60回/分）。
    public static async Task RunLimitsAsync()
    {
        await using var h = await Harness.StartAsync(o => o.PushStartSaveUserPermitLimit = 3);
        var a = await h.SeedUser("sl-a"); var b = await h.SeedUser("sl-b"); await SeedEvent(h, "vis", "2026-10-25T23:00:00.000Z");
        var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await ca.Post(Path("vis", "vis:p1"), i % 2 == 0 ? On : Off)).Code);
        Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量（上限を超えると429）。実際：" + string.Join(",", codes));
        Check((await cb.Post(Path("vis", "vis:p1"), On)).Code == 200, "別の利用者の枠は独立");
        var limited = await ca.Post(Path("vis", "vis:p1"), On);
        Check(limited.Code == 429 && !limited.Body.Contains("vis"), "429は固定語");
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Check((await ca.Post(Path("vis", "vis:p1"), On)).Code == 200, "窓が過ぎれば再び通る");
        Check(new EventAdminOptions().PushStartSaveUserPermitLimit == 60 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は60回/分（暫定値）");
    }
}
