using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// イベント単位のスナップショットAPI（T57 PR②：GET／POST /api/ui/events/{id}/snapshots、POST .../rollback-previews。設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.5・5・7・8・11章）の検査。
/// 実HTTP経路・合成DB・偽の時計・一時ディレクトリだけ（実DB・実鍵・実volumeには触れない）。ロールバックの実行・通知・画面は対象外。
/// </summary>
static class EventSnapshotChecks
{
    const string Sentinel = "SENTINEL-EVENT-SNAPSHOT-3b9d";
    const string E1 = "es-e1", E2 = "es-e2";
    static readonly List<string> Bodies = [];
    static string Route(string id) => $"/api/ui/events/{id}/snapshots";
    static string PreviewRoute(string id) => $"/api/ui/events/{id}/rollback-previews";
    static string Op() => Guid.NewGuid().ToString();
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();
    static async Task<Resp> Get(Client c, string id) { var r = await c.Get(Route(id)); Bodies.Add(r.Body); return r; }
    static async Task<Resp> Take(Client c, string id, string reason, string? op = null)
    {
        var r = await c.Post(Route(id), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["reason"] = reason }); Bodies.Add(r.Body); return r;
    }
    static async Task<Resp> Preview(Client c, string id, string snapshotId) { var r = await c.Post(PreviewRoute(id), new Dictionary<string, object?> { ["snapshotId"] = snapshotId }); Bodies.Add(r.Body); return r; }
    static string Hashes(Resp r) => string.Join(",", r.Json().GetProperty("users").EnumerateArray().Select(u => u.GetProperty("profileId").GetString() + u.GetProperty("change").GetString() + u.GetProperty("changeHash").GetString()));
    static string Tree(string root) => string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(p => Path.GetRelativePath(root, p) + ":" + (File.Exists(p) ? new FileInfo(p).Length + "@" + File.GetLastWriteTimeUtc(p).Ticks : "d")));
    static string[] ManualDirs(string root) => Directory.EnumerateDirectories(root).Select(Path.GetFileName).Where(n => BackupNames.EventManual.IsMatch(n!)).Order(StringComparer.Ordinal).ToArray()!;

    static async Task SeedEvent(Harness h, string id, string title, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = title, Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static async Task Exec(Harness h, string sql, params (string Name, object? Value)[] ps) => await h.Db(async d =>
    {
        var connection = d.Database.GetDbConnection(); await connection.OpenAsync();
        try
        {
            using var cmd = connection.CreateCommand(); cmd.CommandText = sql;
            foreach (var (n, v) in ps) { var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v ?? DBNull.Value; cmd.Parameters.Add(p); }
            await cmd.ExecuteNonQueryAsync();
        }
        finally { await connection.CloseAsync(); }
    });

    public static async Task RunAsync()
    {
        await RunDisabledAsync();
        await RunUnavailableAsync();
        await RunMainAsync();
        RunRetention();
        // すべての応答にパス・コピーの名前・内部のファイル名・メール・秘密・例外本文が出ていないこと（理由は一覧の reason にだけ出る）。
        Check(Bodies.Count > 80 && Bodies.All(b => !b.Contains(Sentinel) && !b.Contains("/tmp") && !b.Contains("sem-event-snapshot") && !b.Contains("event-manual") && !b.Contains("event-auto") && !b.Contains("verified.json") &&
                !b.Contains(".sqlite") && !b.Contains("database.sqlite") && !b.Contains("SnapshotMeta") && !b.Contains("@") && !b.Contains("Exception") && !b.Contains("SecurityStamp")),
            "全応答にパス・コピーの名前・内部のファイル名・メール・番兵・例外本文が含まれない（" + Bodies.Count + "件）");
    }

    // 保存先が未構成：固定語 disabled。権限は未構成でも先（404／401）。何も書かない。
    static async Task RunDisabledAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "esd-admin"); var general = await h.SeedUser("esd-general");
        await SeedEvent(h, E1, "未構成の検査イベント");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var snapshot = await RoleChecks.All(h);
        var r = await Get(ca, E1);
        Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "disabled" && r.Json().GetProperty("snapshots").GetArrayLength() == 0 && !r.Json().GetProperty("truncated").GetBoolean(),
            "未構成は disabled・一覧なし（空の一覧を成功に見せない）。実際：" + r.Body);
        var t = await Take(ca, E1, "未構成での取得");
        Check(t.Code == 503 && Code(t) == "disabled", "未構成の手動取得は503 disabled。実際：" + t.Code + " " + t.Body);
        var p = await Preview(ca, E1, new string('a', 32));
        Check(p.Code == 503 && Code(p) == "disabled", "未構成のプレビューは503 disabled。実際：" + p.Code);
        Check((await Get(cg, E1)).Code == 404 && (await Take(cg, E1, "x")).Code == 404 && (await Preview(cg, E1, new string('a', 32))).Code == 404, "未構成でも非管理者は404（権限が先）");
        Check((await Get(h.NewClient(), E1)).Code == 401 && (await h.NewClient().Post(Route(E1), new { })).Code == 401, "未構成でも未認証は401");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "未構成では何も書かない");
    }

    // 保存先が使えない（存在しない）：固定語 unavailable。
    static async Task RunUnavailableAsync()
    {
        var missing = Path.Combine(Path.GetTempPath(), "sem-event-snapshot-missing-" + Guid.NewGuid().ToString("N"));
        await using var h = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(missing)));
        var admin = await RoleChecks.Admin(h, "esu-admin");
        await SeedEvent(h, E1, "使えない保存先の検査イベント");
        var (ca, _) = await h.Login(admin);
        var r = await Get(ca, E1);
        Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "unavailable" && r.Json().GetProperty("snapshots").GetArrayLength() == 0, "保存先が使えなければ unavailable。実際：" + r.Body);
        var t = await Take(ca, E1, "使えない保存先");
        Check(t.Code == 503 && Code(t) == "unavailable" && !Directory.Exists(missing), "手動取得は503 unavailable（保存先を作らない）。実際：" + t.Code + " " + t.Body);
    }

    static async Task RunMainAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-event-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var h = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(root)));
            var admin = await h.SeedUser("es-admin", "全体 太郎", admin: true); var manager = await h.SeedUser("es-manager", "担当 花子"); var other = await h.SeedUser("es-other", "他担当");
            var general = await h.SeedUser("es-general");
            var u1 = await h.SeedUser("es-u1", "利用者一"); var u2 = await h.SeedUser("es-u2", "利用者二"); var u3 = await h.SeedUser("es-u3", "利用者三"); var u4 = await h.SeedUser("es-u4", "利用者四");
            var u5 = await h.SeedUser("es-u5", "利用者五"); var u6 = await h.SeedUser("es-u6", "利用者六"); var u7 = await h.SeedUser("es-u7", "利用者七");
            await SeedEvent(h, E1, "スナップショット検査イベント", manager); await SeedEvent(h, E2, "別のイベント", other);
            var anon = h.NewClient();
            var (ca, _) = await h.Login(admin); var (cm, _) = await h.Login(manager); var (co, _) = await h.Login(other); var (cg, _) = await h.Login(general);

            // ---- シード：E1 の定義・曲・枠・観覧・コメント・設問と回答（E2 には別の枠を1つ） ------------------------------------------------------
            await h.Db(async d =>
            {
                d.EventPartDefinitions.Add(new EventPartDefinition { Id = "es-d1", EventId = E1, Name = "ギター", NormalizedName = "ぎたー", SortOrder = 1 });
                d.EventPartDefinitions.Add(new EventPartDefinition { Id = "es-d2", EventId = E1, Name = "ドラム", NormalizedName = "どらむ", SortOrder = 2 });
                d.EventPartDefinitions.Add(new EventPartDefinition { Id = "es-d3", EventId = E2, Name = "他イベントのパート", NormalizedName = "た", SortOrder = 1 });
                d.Songs.Add(new Song { Id = "es-s1", EventId = E1, Title = "曲一", Artist = "合成", SortOrder = 1 });
                d.Songs.Add(new Song { Id = "es-s2", EventId = E1, Title = "曲二", Artist = "合成", SortOrder = 2 });
                d.Songs.Add(new Song { Id = "es-s9", EventId = E2, Title = "他イベントの曲", Artist = "合成", SortOrder = 1 });
                await d.SaveChangesAsync();
                d.SongParts.Add(new SongPart { Id = "es-p1", EventId = E1, SongId = "es-s1", PartDefinitionId = "es-d1", AssignedUserId = u1.Id, PhaseId = E1 + ":hidden" });
                d.SongParts.Add(new SongPart { Id = "es-p2", EventId = E1, SongId = "es-s1", PartDefinitionId = "es-d2", AssignedUserId = u2.Id, PhaseId = E1 + ":hidden" });
                d.SongParts.Add(new SongPart { Id = "es-p3", EventId = E1, SongId = "es-s2", PartDefinitionId = "es-d1", AssignedUserId = null });
                d.SongParts.Add(new SongPart { Id = "es-p4", EventId = E1, SongId = "es-s2", PartDefinitionId = "es-d2", AssignedUserId = u5.Id, PhaseId = E1 + ":hidden" });
                d.SongParts.Add(new SongPart { Id = "es-p9", EventId = E2, SongId = "es-s9", PartDefinitionId = "es-d3", AssignedUserId = u1.Id, PhaseId = E2 + ":hidden" });
                d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = u3.Id, RegisteredAt = "2026-10-01T00:00:00.000Z", RegisteredBy = u3.Id });
                d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = u6.Id, RegisteredAt = "2026-10-01T00:00:00.000Z", RegisteredBy = u6.Id });
                d.EventComments.Add(new EventComment { Id = "es-c1", EventId = E1, UserId = u1.Id, Body = "最初のコメント " + Sentinel, CreatedAt = "2026-10-02T00:00:00.000Z" });
                d.EventComments.Add(new EventComment { Id = "es-c3", EventId = E1, UserId = u2.Id, Body = "あとで消えるコメント " + Sentinel, CreatedAt = "2026-10-02T00:00:00.000Z" });
                d.EventQuestions.Add(new EventQuestion { Id = "es-q1", EventId = E1, Text = "参加できますか", Type = "YesNo" });
                await d.SaveChangesAsync();
                d.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = "es-q1", UserId = u1.Id, Value = "YES", UpdatedAt = "2026-10-02T00:00:00.000Z" });
                d.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = "es-q1", UserId = u7.Id, Value = "YES", UpdatedAt = "2026-10-02T00:00:00.000Z" });
                await d.SaveChangesAsync();
            });

            // ---- 認可：未認証401・限定Cookie403・失効/停止/Stamp変更401・非担当/他イベント担当/一般は同じ404（本文もヘッダーも） --------------------------
            Check((await Get(anon, E1)).Code == 401 && (await anon.Post(Route(E1), new { })).Code == 401 && (await anon.Post(PreviewRoute(E1), new { })).Code == 401, "未認証は一覧・取得・プレビューとも401");
            foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
            {
                var limited = h.NewClient();
                Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
                limited.ResetCsrf();
                Check((await Get(limited, E1)).Code == 403 && (await Take(limited, E1, "x")).Code == 403 && (await Preview(limited, E1, new string('a', 32))).Code == 403, $"限定Cookie（{scheme}）は一覧・取得・プレビューとも403");
            }
            var stamped = await RoleChecks.Admin(h, "es-stamp"); var (cs, _) = await h.Login(stamped);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
            var disabled = await RoleChecks.Admin(h, "es-disabled"); var (cdis, _) = await h.Login(disabled);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
            var revokedSeed = await RoleChecks.Admin(h, "es-revoked"); var (crev, revokedSession) = await h.Login(revokedSeed);
            await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
            foreach (var (who, c) in new[] { ("Stamp変更後", cs), ("停止中", cdis), ("失効後", crev) })
                Check((await Get(c, E1)).Code == 401 && (await Take(c, E1, "x")).Code == 401 && (await Preview(c, E1, new string('a', 32))).Code == 401, who + "は一覧・取得・プレビューとも401");
            var s0 = await RoleChecks.All(h);
            var denied = new List<Resp>();
            foreach (var (who, c, id) in new[] { ("一般", cg, E1), ("他イベントの担当", co, E1), ("担当（別イベント）", cm, E2), ("全体管理者（存在しないイベント）", ca, "es-none"), ("担当（存在しないイベント）", cm, "es-none") })
            {
                var g = await Get(c, id); var t = await Take(c, id, "x"); var pvx = await Preview(c, id, new string('a', 32));
                var bad = await c.Post(Route(id), new { bad = 1 }); var badPv = await c.Send(HttpMethod.Post, PreviewRoute(id), "{}");
                Check(g.Code == 404 && t.Code == 404 && pvx.Code == 404 && bad.Code == 404 && badPv.Code == 404, $"{who}は一覧・取得・プレビューとも404（入力検査の結果（400）を返さない）。実際：{g.Code},{t.Code},{pvx.Code},{bad.Code},{badPv.Code}");
                denied.AddRange([g, t, pvx, bad, badPv]);
            }
            Check(denied.All(x => x.Body == denied[0].Body && x.Headers == denied[0].Headers), "404の本文とヘッダーは、一般・他イベント担当・存在しないイベントで同一");
            Check(RoleChecks.Changed(s0, await RoleChecks.All(h)) == "" && ManualDirs(root).Length == 0, "認可の拒否では何も書かず、何も作らない");

            // ---- 一覧：最初は idle・空。キーは固定。GET の入力規則 ----------------------------------------------------------------------------------
            var l0 = await Get(ca, E1);
            Check(l0.Code == 200 && l0.Json().GetProperty("state").GetString() == "idle" && l0.Json().GetProperty("snapshots").GetArrayLength() == 0 && Keys(l0.Json()).SequenceEqual(["snapshots", "state", "truncated"]) &&
                  l0.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "初期は idle・空・キー固定・no-store。実際：" + l0.Body);
            Check((await ca.Get(Route(E1) + "?x=1")).Code == 400 && (await ca.Send(HttpMethod.Get, Route(E1), "{}", sendOrigin: false, csrfHeader: false)).Code == 400, "GETのクエリ文字列・本文は400");

            // ---- 入力検査（400）：権限の後。拒否では何も作らず書かない ----------------------------------------------------------------------------
            var s1 = await RoleChecks.All(h);
            var longReason = new string('あ', 201);
            var bad400 = new (string Label, Resp R, string Expect)[]
            {
                ("operationIdが不正", await Take(ca, E1, "理由", "not-a-guid"), "operationId"), ("operationIdが空GUID", await Take(ca, E1, "理由", Guid.Empty.ToString()), "operationId"),
                ("理由が空", await Take(ca, E1, ""), "reason"), ("理由が空白だけ", await Take(ca, E1, "  　 "), "reason"), ("理由が201字", await Take(ca, E1, longReason), "reason"),
                ("理由に制御文字", await Take(ca, E1, "理由\u0001あり"), "reason"), ("理由に改行", await Take(ca, E1, "理由\nあり"), "reason"),
                ("理由が数値", await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\",\"reason\":1}"), "reason"),
                ("余分な項目", await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\",\"reason\":\"理由\",\"kind\":\"auto\"}"), "body"),
                ("理由の欠落", await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\"}"), "body"),
                ("重複した項目", await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\",\"reason\":\"a\",\"reason\":\"b\"}"), "body"),
                ("本文が配列", await ca.Send(HttpMethod.Post, Route(E1), "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Route(E1), "{"), "body"),
                ("プレビュー：snapshotIdが短い", await Preview(ca, E1, "abc"), "snapshotId"), ("プレビュー：大文字", await Preview(ca, E1, new string('A', 32)), "snapshotId"),
                ("プレビュー：16進でない", await Preview(ca, E1, new string('g', 32)), "snapshotId"), ("プレビュー：64桁", await Preview(ca, E1, new string('a', 64)), "snapshotId"),
                ("プレビュー：数値", await ca.Send(HttpMethod.Post, PreviewRoute(E1), "{\"snapshotId\":1}"), "snapshotId"),
                ("プレビュー：余分な項目", await ca.Send(HttpMethod.Post, PreviewRoute(E1), "{\"snapshotId\":\"" + new string('a', 32) + "\",\"x\":1}"), "body"),
                ("プレビュー：欠落", await ca.Send(HttpMethod.Post, PreviewRoute(E1), "{}"), "body"),
            };
            foreach (var (label, r, expect) in bad400) { Bodies.Add(r.Body); Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {r.Body}"); }
            Check(bad400.All(x => !x.R.Body.Contains("not-a-guid") && Keys(x.R.Json()).SequenceEqual(["code", "error"])), "400の応答は固定語だけで入力値を出さない");
            var noCsrf = await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\",\"reason\":\"理由\"}", csrfHeader: false);
            var wrongOrigin = await ca.Send(HttpMethod.Post, Route(E1), "{\"operationId\":\"" + Op() + "\",\"reason\":\"理由\"}", origin: "https://evil.example");
            Check(noCsrf.Code is 400 or 403 && wrongOrigin.Code is 400 or 403, "CSRFトークンなし・別Originは拒否。実際：" + noCsrf.Code + "," + wrongOrigin.Code);
            Check((await ca.Post(Route(E1) + "?a=1", new { })).Code == 400, "POSTのクエリ文字列は400");
            Check(RoleChecks.Changed(s1, await RoleChecks.All(h)) == "" && ManualDirs(root).Length == 0, "入力の拒否では何も書かず、何も作らない");

            // ---- 手動取得：担当管理者で成功。ファイル・監査・DB（変わるのは Audits だけ）・理由の置き場所 ----------------------------------------------
            var s2 = await RoleChecks.All(h);
            var opA = Op(); const string reasonA = "手動取得の検査用の理由";
            var first = await Take(cm, E1, reasonA, opA);
            var fj = first.Json();
            Check(first.Code == 200 && fj.GetProperty("state").GetString() == "completed" && !fj.GetProperty("replayed").GetBoolean() && Keys(fj).SequenceEqual(["replayed", "snapshot", "state"]) &&
                  Keys(fj.GetProperty("snapshot")).SequenceEqual(["at", "bytes", "kind", "reason", "restorable", "snapshotId", "takenBy"]) && fj.GetProperty("snapshot").GetProperty("kind").GetString() == "manual" &&
                  fj.GetProperty("snapshot").GetProperty("at").GetInt64() == h.Clock.Now.ToUnixTimeSeconds() && fj.GetProperty("snapshot").GetProperty("snapshotId").GetString()!.Length == 32 && fj.GetProperty("snapshot").GetProperty("bytes").GetInt64() > 0,
                "担当管理者の手動取得は200 completed・キー固定。実際：" + first.Body);
            Check(RoleChecks.Changed(s2, await RoleChecks.All(h)) == "Audits", "変わる表は Audits だけ。実際：" + RoleChecks.Changed(s2, await RoleChecks.All(h)));
            var dirs = ManualDirs(root);
            Check(dirs.Length == 1 && BackupRetention.IsVerified(Path.Combine(root, dirs[0])), "event-manual-* が1つ・検証済み（verified.json あり）");
            var snapDir = Path.Combine(root, dirs[0]); var eventFile = Path.Combine(snapDir, "events", EventSnapshotWriter.FileNameFor(E1));
            Check(File.Exists(eventFile) && Directory.GetFiles(Path.Combine(snapDir, "events")).Length == 1 && fj.GetProperty("snapshot").GetProperty("snapshotId").GetString() == EventSnapshotStore.SnapshotIdFor(dirs[0], E1), "そのイベントのファイル1つだけ（他イベントを含まない）。snapshotIdは名前とイベントIDのsha256");
            Check((File.GetUnixFileMode(snapDir) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0 && (File.GetUnixFileMode(eventFile) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "権限は所有者のみ（0700／0600）");
            using (var c = new SqliteConnection(ProductStorage.ConnectionString(eventFile, SqliteOpenMode.ReadOnly)))
            {
                c.Open();
                string Scalar(string sql) { using var q = c.CreateCommand(); q.CommandText = sql; return Convert.ToString(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!; }
                Check(Scalar("SELECT \"Kind\" FROM \"SnapshotMeta\"") == "manual" && Scalar("SELECT \"Reason\" FROM \"SnapshotMeta\"") == reasonA && Scalar("SELECT \"ActorId\" FROM \"SnapshotMeta\"") == manager.Id &&
                      Scalar("SELECT COUNT(*) FROM \"SongParts\"") == "4" && Scalar("SELECT COUNT(*) FROM \"EventSpectators\"") == "2" && Scalar("SELECT COUNT(*) FROM \"SessionEvents\"") == "1" && Scalar("SELECT COUNT(*) FROM \"Songs\"") == "2",
                    "理由と操作者はSnapshotMetaにだけあり、行はそのイベントのものだけ");
                Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('AspNetUsers','Audits','EventAdmins','Messages')") == "0", "利用者・認証・監査・権限・通知の表を含まない");
            }
            var audits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == "EventSnapshotTaken").ToListAsync());
            Check(audits.Count == 1 && audits[0].EntityId == E1 && audits[0].ActorId == manager.Id && audits[0].Detail == "手動スナップショットの取得" && audits[0].At == h.Clock.Now.ToUnixTimeSeconds() && audits[0].Id.StartsWith("esn:", StringComparison.Ordinal),
                "監査 EventSnapshotTaken が1行（固定の要約・操作者・イベントID）");
            var allAudits = await h.Db(d => d.Audits.AsNoTracking().ToListAsync());
            Check(allAudits.All(a => !(a.Detail ?? "").Contains(reasonA) && !a.Id.Contains(reasonA) && !a.Id.Contains(dirs[0]) && !(a.Detail ?? "").Contains("event-manual")), "監査に理由・コピーの名前を書かない");

            // ---- 冪等：同じ操作・同じ理由は再実行せず記録済み。理由違いは409。クールダウン（同じイベント1分1件）。並行は1件だけ ------------------------------------
            var replay = await Take(cm, E1, reasonA, opA);
            Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && replay.Json().GetProperty("snapshot").ValueKind == JsonValueKind.Null && ManualDirs(root).Length == 1, "同じ操作の再送は再実行せず replayed。実際：" + replay.Body);
            var conflict = await Take(cm, E1, reasonA + "違い", opA);
            Check(conflict.Code == 409 && Code(conflict) == "operationId" && ManualDirs(root).Length == 1, "同じ操作番号で理由が違えば409 operationId");
            var cool = await Take(ca, E1, "すぐあとの取得");
            Check(cool.Code == 429 && Code(cool) == "cooldown" && ManualDirs(root).Length == 1, "同じイベントは1分に1件（別の管理者でも429 cooldown）。実際：" + cool.Code);
            Check((await Take(ca, E2, "別イベントは別枠")).Code == 200 && ManualDirs(root).Length == 2, "別イベントは別枠で取れる");
            h.Clock.Advance(TimeSpan.FromSeconds(61));
            var racers = await Task.WhenAll(Take(ca, E1, "並行A"), Take(cm, E1, "並行B"), Take(ca, E1, "並行C"));
            Check(racers.Count(r => r.Code == 200) == 1 && racers.Count(r => r.Code == 429) == 2 && ManualDirs(root).Length == 3, "並行の取得は1件だけ成功し、残りは429（実際：" + string.Join(",", racers.Select(r => r.Code)) + "）");
            h.Clock.Advance(TimeSpan.FromSeconds(61));

            // ---- 自動分（event-auto-*）：合成の全体バックアップのコピーから作る ------------------------------------------------------------------
            var autoName = BackupNames.Create(BackupKind.Auto, h.Clock.GetUtcNow());
            Directory.CreateDirectory(Path.Combine(root, autoName), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var src = new SqliteConnection(ProductStorage.ConnectionString(h.DbPath, SqliteOpenMode.ReadOnly)))
            using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, autoName, "database.sqlite"), Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            { src.Open(); dst.Open(); src.BackupDatabase(dst); using var m = dst.CreateCommand(); m.CommandText = "PRAGMA journal_mode=DELETE;"; m.ExecuteNonQuery(); }
            SqliteConnection.ClearAllPools();
            File.WriteAllText(Path.Combine(root, autoName, "verified.json"), "{\"schema\":1,\"files\":[]}");
            var autoResult = await new EventSnapshotWriter(h.Clock).WriteAutoAsync(root, autoName, 3);
            Check(autoResult.Stage == "ok" && autoResult.Events >= 2, "（前提）自動分の event-auto-* を合成の全体コピーから作る。実際：" + autoResult.Stage);

            // ---- 一覧：自動と手動・新しい順・理由と取得者の表示名・restorable・別イベントのファイルだけのものは出ない --------------------------------------------
            var list = await Get(ca, E1); var items = list.Json().GetProperty("snapshots").EnumerateArray().ToArray();
            Check(list.Code == 200 && items.Length == 3 && items.Select(i => i.GetProperty("kind").GetString()).Count(k => k == "manual") == 2 && items.Count(i => i.GetProperty("kind").GetString() == "auto") == 1, "一覧は E1 の手動2件＋自動1件。実際：" + list.Body);
            Check(items.Zip(items.Skip(1)).All(p => p.First.GetProperty("at").GetInt64() >= p.Second.GetProperty("at").GetInt64()) && items.All(i => Keys(i).SequenceEqual(["at", "bytes", "kind", "reason", "restorable", "snapshotId", "takenBy"]) && i.GetProperty("restorable").GetBoolean()), "新しい順・キー固定・戻せる");
            var mine = items.Single(i => i.GetProperty("reason").ValueKind == JsonValueKind.String && i.GetProperty("reason").GetString() == reasonA);
            Check(mine.GetProperty("takenBy").GetString() == "担当 花子" && items.Where(i => i.GetProperty("kind").GetString() == "auto").All(i => i.GetProperty("reason").ValueKind == JsonValueKind.Null && i.GetProperty("takenBy").ValueKind == JsonValueKind.Null), "手動は理由と取得者の現在の表示名、自動は理由・取得者なし");
            Check(items.Select(i => i.GetProperty("snapshotId").GetString()).Distinct().Count() == 3 && items.All(i => i.GetProperty("snapshotId").GetString()!.Length == 32), "snapshotIdは固定長・重複なし");
            var listE2 = (await Get(ca, E2)).Json().GetProperty("snapshots").EnumerateArray().ToArray();
            Check(listE2.Length == 2 && listE2.All(i => i.GetProperty("snapshotId").GetString() != mine.GetProperty("snapshotId").GetString()), "E2 の一覧は E2 のもの（手動1・自動1）だけで、E1 のIDを含まない");
            Check((await Get(cm, E1)).Json().GetProperty("snapshots").GetArrayLength() == 3, "担当管理者も同じ一覧を読める");

            // ---- busy：他が backup.lock を保持している間は state busy・手動取得は409 busy（何も作らない） ----------------------------------------------
            var before = ManualDirs(root).Length;
            using (new FileStream(Path.Combine(root, BackupRunner.LockFileName), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            {
                var busyList = await Get(ca, E1); var busyTake = await Take(ca, E1, "busy中");
                Check(busyList.Json().GetProperty("state").GetString() == "busy" && busyList.Json().GetProperty("snapshots").GetArrayLength() == 3, "lock保持中は state busy（一覧は読める）");
                Check(busyTake.Code == 409 && Code(busyTake) == "busy" && ManualDirs(root).Length == before, "lock保持中の手動取得は409 busy・何も作らない");
            }
            Check((await Get(ca, E1)).Json().GetProperty("state").GetString() == "idle", "lock解放後は idle");
            h.Clock.Advance(TimeSpan.FromSeconds(61));

            // ---- 残骸が3件：手動取得は拒否（500 remnant-limit）。失敗を成功にしない --------------------------------------------------------------------
            var remnants = Enumerable.Range(0, 3).Select(i => Path.Combine(root, "event-manual-20260101T00000000" + i + "-" + new string((char)('a' + i), 32))).ToArray();
            foreach (var r in remnants) Directory.CreateDirectory(r);
            var limited2 = await Take(ca, E1, "残骸上限");
            Check(limited2.Code == 500 && Code(limited2) == "remnant-limit" && limited2.Json().GetProperty("state").GetString() == "failed" && ManualDirs(root).Length == before + 3, "残骸3件で500 remnant-limit（成功にしない）。実際：" + limited2.Code + " " + limited2.Body);
            foreach (var r in remnants) Directory.Delete(r);
            h.Clock.Advance(TimeSpan.FromSeconds(61));

            // ---- 保持：180日を超えた検証済み手動は、新しい取得の後に消える（最新1件・自動・他の種類は残る） ----------------------------------------------
            var old1 = "event-manual-" + h.Clock.Now.AddDays(-200).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('d', 32);
            var old2 = "event-manual-" + h.Clock.Now.AddDays(-181).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('e', 32);
            var fresh = "event-manual-" + h.Clock.Now.AddDays(-179).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('f', 32);
            var oldManualFull = "manual-" + h.Clock.Now.AddDays(-400).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('9', 32);
            foreach (var n in new[] { old1, old2, fresh, oldManualFull }) { Directory.CreateDirectory(Path.Combine(root, n)); File.WriteAllText(Path.Combine(root, n, "verified.json"), "{\"schema\":1,\"files\":[]}"); }
            var kept = await Take(ca, E1, "保持の検査");
            Check(kept.Code == 200 && !Directory.Exists(Path.Combine(root, old1)) && !Directory.Exists(Path.Combine(root, old2)) && Directory.Exists(Path.Combine(root, fresh)) &&
                  Directory.Exists(Path.Combine(root, oldManualFull)) && Directory.Exists(Path.Combine(root, autoName)), "手動の保持：180日超の2件が消え、179日前・全体の手動（manual-*）・自動は残る。実際：" + kept.Code);
            Directory.Delete(Path.Combine(root, fresh), true); Directory.Delete(Path.Combine(root, oldManualFull), true);
            h.Clock.Advance(TimeSpan.FromSeconds(61));

            // ---- プレビュー：現在との差分を作る（何も保存しない・DBも変えない） --------------------------------------------------------------------
            var snapshotId = mine.GetProperty("snapshotId").GetString()!;
            // snapshot 取得後の変更：u1 の枠を外す（戻すと増える）／u2 の枠を別の枠へ（changed）／u4 が観覧を追加（戻すと消える）／u6 の観覧が消え停止（戻すと増える・disabled）／
            // u3・u5 は変わらない／u7 は回答だけ変わる／u1 の回答も変わる／コメント：変更・削除・追加／曲：追加。
            await Exec(h, "UPDATE \"SongParts\" SET \"AssignedUserId\" = NULL, \"PhaseId\" = NULL WHERE \"Id\" = 'es-p1'");
            await Exec(h, "UPDATE \"SongParts\" SET \"AssignedUserId\" = NULL, \"PhaseId\" = NULL WHERE \"Id\" = 'es-p2'");
            await Exec(h, "UPDATE \"SongParts\" SET \"AssignedUserId\" = $u, \"PhaseId\" = 'es-e1:hidden' WHERE \"Id\" = 'es-p3'", ("$u", u2.Id));
            await Exec(h, "INSERT INTO \"EventSpectators\" (\"EventId\",\"UserId\",\"RegisteredAt\",\"RegisteredBy\") VALUES ($e,$u,'2026-10-20T00:00:00.000Z',$u)", ("$e", E1), ("$u", u4.Id));
            await Exec(h, "DELETE FROM \"EventSpectators\" WHERE \"EventId\" = $e AND \"UserId\" = $u", ("$e", E1), ("$u", u6.Id));
            await Exec(h, "UPDATE \"AspNetUsers\" SET \"Enabled\" = 0 WHERE \"Id\" = $u", ("$u", u6.Id));
            await Exec(h, "UPDATE \"EventQuestionAnswers\" SET \"Value\" = 'NO' WHERE \"QuestionId\" = 'es-q1' AND \"UserId\" IN ($a,$b)", ("$a", u1.Id), ("$b", u7.Id));
            await Exec(h, "UPDATE \"EventComments\" SET \"Body\" = 'あとで変えたコメント' WHERE \"Id\" = 'es-c1'");
            await Exec(h, "DELETE FROM \"EventComments\" WHERE \"Id\" = 'es-c3'");
            await Exec(h, "INSERT INTO \"EventComments\" (\"Id\",\"EventId\",\"UserId\",\"Body\",\"CreatedAt\") VALUES ('es-c4',$e,$u,'新しいコメント','2026-10-20T00:00:00.000Z')", ("$e", E1), ("$u", u3.Id));
            await Exec(h, "INSERT INTO \"Songs\" (\"Id\",\"EventId\",\"Title\",\"Artist\",\"PerformanceSeconds\",\"SortOrder\") VALUES ('es-s3',$e,'後から足した曲','合成',270,3)", ("$e", E1));
            var s3 = await RoleChecks.All(h); var treeBefore = Tree(root);
            var pv = await Preview(cm, E1, snapshotId); var pj = pv.Json();
            Check(pv.Code == 200 && Keys(pj).SequenceEqual(["counts", "keptTables", "previewFingerprint", "snapshot", "users"]) && pj.GetProperty("previewFingerprint").GetString()!.Length == 64 && pj.GetProperty("snapshot").GetProperty("snapshotId").GetString() == snapshotId, "担当管理者のプレビューは200・キー固定・指紋は64桁。実際：" + pv.Body[..Math.Min(400, pv.Body.Length)]);
            var users = pj.GetProperty("users").EnumerateArray().ToDictionary(u => u.GetProperty("profileId").GetString()!, u => u);
            Check(users.Count == 4 && users.ContainsKey(u1.Id) && users.ContainsKey(u2.Id) && users.ContainsKey(u4.Id) && users.ContainsKey(u6.Id), "影響を受けるのは u1・u2・u4・u6 の4人だけ（変わらない人・回答だけ変わった人・他イベントの枠は出ない）。実際：" + users.Count);
            Check(users[u1.Id].GetProperty("change").GetString() == "added" && users[u1.Id].GetProperty("before").GetArrayLength() == 0 && users[u1.Id].GetProperty("after").GetArrayLength() == 1 &&
                  users[u1.Id].GetProperty("after")[0].GetProperty("song").GetString() == "曲一" && users[u1.Id].GetProperty("after")[0].GetProperty("part").GetString() == "ギター" && users[u1.Id].GetProperty("after")[0].GetProperty("phase").GetString() == "非表示" &&
                  users[u1.Id].GetProperty("displayName").GetString() == "利用者一" && users[u1.Id].GetProperty("status").GetString() == "active", "u1：登録が増える（added）・曲/パート/フェーズ名・表示名");
            Check(users[u2.Id].GetProperty("change").GetString() == "changed" && users[u2.Id].GetProperty("before")[0].GetProperty("song").GetString() == "曲二" && users[u2.Id].GetProperty("after")[0].GetProperty("song").GetString() == "曲一", "u2：増減の両方（changed）。現在は曲二、戻すと曲一");
            Check(users[u4.Id].GetProperty("change").GetString() == "removed" && users[u4.Id].GetProperty("before")[0].GetProperty("kind").GetString() == "spectator" && users[u4.Id].GetProperty("after").GetArrayLength() == 0, "u4：観覧が消える（removed）");
            Check(users[u6.Id].GetProperty("change").GetString() == "added" && users[u6.Id].GetProperty("status").GetString() == "disabled", "u6：観覧が増える・停止中の利用者は status disabled");
            var cj = pj.GetProperty("counts");
            Check(Keys(cj).SequenceEqual(["answersChangedUsers", "commentsAdded", "commentsChanged", "commentsRemoved", "songsAdded", "songsRemoved", "users"]) && cj.GetProperty("users").GetInt32() == 4 && cj.GetProperty("answersChangedUsers").GetInt32() == 2 &&
                  cj.GetProperty("commentsAdded").GetInt32() == 1 && cj.GetProperty("commentsRemoved").GetInt32() == 1 && cj.GetProperty("commentsChanged").GetInt32() == 1 && cj.GetProperty("songsAdded").GetInt32() == 0 && cj.GetProperty("songsRemoved").GetInt32() == 1,
                "回答・コメント・曲の変化は件数だけ：回答2人・コメント 戻る1/消える1/変更1・曲は消える1。実際：" + cj);
            Check(users.Values.All(u => Keys(u).SequenceEqual(["after", "before", "change", "changeHash", "displayName", "key", "profileId", "status"]) && u.GetProperty("key").GetString()!.Length == 32 && u.GetProperty("changeHash").GetString()!.Length == 64) &&
                  users.Values.Select(u => u.GetProperty("key").GetString()).Distinct().Count() == 4, "ユーザー行のキー固定・key は32桁で重複なし・changeHash は64桁");
            Check(!pv.Body.Contains("コメント") && !pv.Body.Contains("あとで") && !pv.Body.Contains("YES") && !pv.Body.Contains("NO\"") && !pv.Body.Contains("event-admin-") && !pv.Body.Contains(snapDir), "回答・コメントの内容、メール、パスを含まない");
            Check(RoleChecks.Changed(s3, await RoleChecks.All(h)) == "" && Tree(root) == treeBefore, "プレビューはDBの全表・保存先のファイルを何も変えない");
            var pv2 = await Preview(ca, E1, snapshotId);
            Check(pv2.Code == 200 && pv2.Json().GetProperty("previewFingerprint").GetString() == pj.GetProperty("previewFingerprint").GetString() && pv2.Json().GetProperty("users").GetRawText() == pj.GetProperty("users").GetRawText(), "状態が同じなら指紋・一覧は同一（全体管理者でも同じ）");
            // 状態が変わると指紋が変わる（回答だけの変化でも）。
            await Exec(h, "UPDATE \"EventQuestionAnswers\" SET \"Value\" = 'YES' WHERE \"QuestionId\" = 'es-q1' AND \"UserId\" = $u", ("$u", u7.Id));
            var pv3 = await Preview(ca, E1, snapshotId);
            Check(pv3.Json().GetProperty("previewFingerprint").GetString() != pj.GetProperty("previewFingerprint").GetString() && Hashes(pv3) == Hashes(pv) && pv3.Json().GetProperty("counts").GetProperty("answersChangedUsers").GetInt32() == 1,
                "状態が変わると指紋が変わる（登録の一覧が同じでも。回答の変化は人数に反映）。実際：" + pv3.Json().GetProperty("previewFingerprint").GetString() + " vs " + pj.GetProperty("previewFingerprint").GetString() + " " + pv3.Json().GetProperty("counts") );
            await Exec(h, "UPDATE \"SongParts\" SET \"RowVersion\" = \"RowVersion\" + 1 WHERE \"Id\" = 'es-p4'");
            Check((await Preview(ca, E1, snapshotId)).Json().GetProperty("previewFingerprint").GetString() != pv3.Json().GetProperty("previewFingerprint").GetString(), "版の列の変化でも指紋が変わる");
            // 自動分のプレビュー（同じ時点を含む別のファイル）。
            var autoId = items.Single(i => i.GetProperty("kind").GetString() == "auto").GetProperty("snapshotId").GetString()!;
            var pva = await Preview(ca, E1, autoId);
            Check(pva.Code == 200 && pva.Json().GetProperty("snapshot").GetProperty("kind").GetString() == "auto" && pva.Json().GetProperty("users").GetArrayLength() >= 4, "自動分のスナップショットもプレビューできる");

            // ---- 別イベント・存在しない snapshotId は同じ404（本文・ヘッダーとも） ------------------------------------------------------------------
            var e2Id = listE2[0].GetProperty("snapshotId").GetString()!;
            var other404 = await Preview(ca, E1, e2Id); var none404 = await Preview(ca, E1, new string('0', 32)); var deniedAgain = await Preview(cg, E1, snapshotId);
            Check(other404.Code == 404 && none404.Code == 404 && other404.Body == none404.Body && other404.Headers == none404.Headers && other404.Body == denied[0].Body && deniedAgain.Body == other404.Body, "別イベントのID・存在しないIDは、権限なしと同じ404（本文・ヘッダー）");
            Check((await Preview(co, E2, snapshotId)).Code == 404, "（確認）E1 のIDを E2 の担当管理者が E2 で使っても404");

            // ---- 形が違えば戻せない：一覧は restorable=false、プレビューは409 incompatible。migrationが増えただけなら戻せる ------------------------------------
            await Exec(h, "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\",\"ProductVersion\") VALUES ('99990101000000_FutureCheck','10.0.0')");
            Check((await Get(ca, E1)).Json().GetProperty("snapshots").EnumerateArray().All(i => i.GetProperty("restorable").GetBoolean()) && (await Preview(ca, E1, snapshotId)).Code == 200, "migrationが増えただけなら、一覧は restorable=true・プレビューできる");
            await Exec(h, "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '99990101000000_FutureCheck'");
            await Exec(h, "ALTER TABLE \"EventComments\" RENAME COLUMN \"Body\" TO \"BodyZz\"");
            var incompatibleList = (await Get(ca, E1)).Json().GetProperty("snapshots").EnumerateArray().ToArray();
            var inc = await Preview(ca, E1, snapshotId);
            Check(incompatibleList.All(i => !i.GetProperty("restorable").GetBoolean()) && inc.Code == 409 && Code(inc) == "incompatible", "保管にある列が無ければ一覧は restorable=false・プレビューは409 incompatible。実際：" + inc.Code);
            await Exec(h, "ALTER TABLE \"EventComments\" RENAME COLUMN \"BodyZz\" TO \"Body\"");
            Check((await Preview(ca, E1, snapshotId)).Code == 200, "（確認）元に戻せば再びプレビューできる");

            // ---- 改ざん・破損：verified.json の sha256 と合わなければ失敗（成功にしない） -------------------------------------------------------------
            var tamperDir = Path.Combine(root, ManualDirs(root).Last()); var tamperId = EventSnapshotStore.SnapshotIdFor(Path.GetFileName(tamperDir), E1);
            var tamperFile = Path.Combine(tamperDir, "events", EventSnapshotWriter.FileNameFor(E1));
            Check((await Preview(ca, E1, tamperId)).Code == 200, "（前提）改ざん前はプレビューできる");
            await using (var fs = new FileStream(tamperFile, FileMode.Append, FileAccess.Write)) fs.WriteByte(0);
            var tampered = await Preview(ca, E1, tamperId);
            Check(tampered.Code == 500 && !tampered.Body.Contains("users"), "ファイルがverified.jsonの記録と合わなければ500（差分を返さない）。実際：" + tampered.Code);

            // ---- 最後の確認：実行API（T57 PR③c。検査は EventRollbackChecks）は、このハーネスでは無効（EventRollbackExecuteEnabled=false）で何も実行しない ----------------------
            var rb = await ca.Post($"/api/ui/events/{E1}/rollbacks", new { });
            Check(rb.Code == 400 && Code(rb) == "body", "ロールバックの実行APIは入力検査で止まる（本文が不正）。実際：" + rb.Code);
            // 監査：イベント監査の読取に日本語ラベルで出る。
            var audit = (await ca.Get($"/api/ui/events/{E1}/audit")).Json().GetProperty("rows").EnumerateArray().ToArray();
            Check(audit.Any(r => r.GetProperty("action").GetString() == "スナップショットの取得"), "イベント監査の読取に「スナップショットの取得」が出る");
            Check(audit.Where(r => r.GetProperty("action").GetString() == "スナップショットの取得").All(r => !(r.GetProperty("detail").GetString() ?? "").Contains("理由")), "監査の変更内容に理由は出ない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // 保持の単体（HTTPを通さない）：最新の検証済み1件は期限後も残す・未検証や他の種類には触れない・時計の巻き戻りでは消さない。
    static void RunRetention()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-event-snapshot-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = DateTimeOffset.Parse("2027-06-01T00:00:00Z");
            string Name(string prefix, int daysAgo, char c) => prefix + now.AddDays(-daysAgo).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string(c, 32);
            void Make(string name, bool verified) { Directory.CreateDirectory(Path.Combine(root, name)); if (verified) File.WriteAllText(Path.Combine(root, name, "verified.json"), "{\"schema\":1,\"files\":[]}"); }
            var onlyOld = Name("event-manual-", 300, 'a');
            Make(onlyOld, true);
            var r0 = BackupRetention.ApplyEventManual(root, onlyOld, 180, now);
            Check(r0.Result == "ok" && r0.Deleted == 0 && Directory.Exists(Path.Combine(root, onlyOld)), "最新の検証済み1件は期限後も残す");
            var e180 = Name("event-manual-", 180, 'b'); var e181 = Name("event-manual-", 181, 'c'); var newest = Name("event-manual-", 0, 'd'); var unverifiedOld = Name("event-manual-", 400, 'e');
            var autoOld = Name("event-auto-20270101-", 400, 'f'); var fullManualOld = Name("manual-", 400, '7'); var preOld = Name("pre-restore-", 400, '8');
            Make(e180, true); Make(e181, true); Make(newest, true); Make(unverifiedOld, false); Make(autoOld, true); Make(fullManualOld, true); Make(preOld, true);
            var r1 = BackupRetention.ApplyEventManual(root, newest, 180, now);
            Check(r1.Result == "ok" && r1.Deleted == 2 && !Directory.Exists(Path.Combine(root, onlyOld)) && !Directory.Exists(Path.Combine(root, e181)) && Directory.Exists(Path.Combine(root, e180)) && Directory.Exists(Path.Combine(root, newest)), "180日ちょうどは残し、181日・300日は消える（件数上限なし）。実際：" + r1.Deleted);
            Check(Directory.Exists(Path.Combine(root, unverifiedOld)) && Directory.Exists(Path.Combine(root, autoOld)) && Directory.Exists(Path.Combine(root, fullManualOld)) && Directory.Exists(Path.Combine(root, preOld)), "未検証の残骸・event-auto-*・manual-*・pre-restore-* には触れない");
            var future = Name("event-manual-", -1, '9'); Make(future, true);
            var rewind = BackupRetention.ApplyEventManual(root, newest, 180, now);
            Check(rewind.Result == "clock-rewind" && rewind.Deleted == 0, "時計の巻き戻り（今回より新しい時刻がある）では消さない。実際：" + rewind.Result + " " + rewind.Deleted);
            Check(BackupRetention.CountEventRemnants(root, BackupNames.EventManual) == 1 && BackupRetention.CountEventRemnants(root) == 0, "残骸の数は種類ごと（event-manual-* の未検証1件・event-auto-* は0）");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
