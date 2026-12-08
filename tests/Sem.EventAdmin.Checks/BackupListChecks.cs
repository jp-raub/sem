using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Microsoft.Extensions.DependencyInjection;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 保管一覧の読取API（GET /api/ui/admin/backups。設計書8.2。サーバーのみ・画面未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計・一時ディレクトリの合成コピー（verified.json は手書きの合成JSON）。実DB・実鍵・実volumeには触れない。
/// </summary>
static class BackupListChecks
{
    const string Route = "/api/ui/admin/backups";
    const string Sentinel = "SENTINEL-BACKUP-LIST-77c1";
    static readonly List<string> Bodies = [];
    static int counter;

    static async Task<Resp> Get(Client c) { var r = await c.Get(Route); Bodies.Add(r.Body); return r; }
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(x => x.Name).Order().ToArray();
    static string Hex() => (++counter).ToString("x32");
    static string Auto(DateTimeOffset utc) => "auto-" + utc.ToOffset(TimeSpan.FromHours(9)).ToString("yyyyMMdd") + "-" + utc.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + Hex();
    static string Manual(DateTimeOffset utc) => "manual-" + utc.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + Hex();
    static string Made(string root, string name, string? marker)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        if (marker is not null) File.WriteAllText(Path.Combine(dir, "verified.json"), marker);
        return dir;
    }
    static string Verified(long bytes) => "{\"schema\":1,\"files\":[{\"file\":\"database.sqlite\",\"sha256\":\"" + Sentinel + "\"}],\"kind\":\"manual\",\"createdAt\":\"2026-10-20T00:00:00Z\",\"migrations\":[\"" + Sentinel + "\"],\"seconds\":1.5,\"bytes\":" + bytes + "}";
    static string Tree(string root) => string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(root, p) + ":" + (File.Exists(p) ? new FileInfo(p).Length + "@" + File.GetLastWriteTimeUtc(p).Ticks : "d")));

    public static async Task RunAsync()
    {
        await RunDisabledAsync();
        await RunMainAsync();
        await RunLimitsAsync();
        RunScanLimit();
        // すべての応答に秘密・パス・名前などが出ていないこと。
        Check(Bodies.Count > 20 && Bodies.All(b => !b.Contains(Sentinel) && !b.Contains("/tmp") && !b.Contains("sem-backup-list") && !b.Contains("auto-") && !b.Contains("manual-") && !b.Contains("pre-restore") && !b.Contains("verified.json") &&
                !b.Contains("database.sqlite") && !b.Contains("backup-status") && !b.Contains("@") && !b.Contains("Exception")), "全応答にパス・コピーの名前・内部のファイル名・秘密・メール・例外本文が含まれない（" + Bodies.Count + "件）");
    }

    // 保存先が未構成：固定語 disabled。権限・入力の規則は未構成でも先。何も書かない。
    static async Task RunDisabledAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "bld-admin"); var general = await h.SeedUser("bld-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var snapshot = await RoleChecks.All(h);
        var r = await Get(ca);
        Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "disabled" && r.Json().GetProperty("items").GetArrayLength() == 0 && r.Json().GetProperty("lastAuto").ValueKind == JsonValueKind.Null && !r.Json().TryGetProperty("nextAuto", out _),
            "未構成は disabled・一覧なし・次回の自動なし（空の一覧を成功に見せない）。実際：" + r.Body);
        Check((await Get(cg)).Code == 403 && (await Get(h.NewClient())).Code == 401, "未構成でも権限（403／401）が先");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "未構成では何も書かない");
    }

    static async Task RunMainAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var outside = Path.Combine(Path.GetTempPath(), "sem-backup-list-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            await using var h = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(root)));
            var admin = await RoleChecks.Admin(h, "bl-admin");
            var general = await h.SeedUser("bl-general"); var manager = await h.SeedUser("bl-manager");
            var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
            var anon = h.NewClient();
            var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
            var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
            {
                ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "保管一覧検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
                ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
            });
            Check(created.Code == 200, "（前提）イベントの作成");
            await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

            // ---- 認可 ----------------------------------------------------------------------------------------------------------------
            Check((await Get(anon)).Code == 401, "未認証は401");
            foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
            {
                var limited = h.NewClient();
                Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
                limited.ResetCsrf();
                Check((await Get(limited)).Code == 403, $"限定Cookie（{scheme}）は403");
            }
            var revokedSeed = await RoleChecks.Admin(h, "bl-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
            await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
            Check((await Get(revoked)).Code == 401, "失効後は401");
            var demoted = await RoleChecks.Admin(h, "bl-demoted"); var (demotedClient, _) = await h.Login(demoted);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
            var forbidden = new[] { await Get(cg), await Get(demotedClient) };
            Check(forbidden.All(x => x.Code == 403) && forbidden[0].Body == forbidden[1].Body && !forbidden[0].Body.Contains("items"), "一般・降格後（担当なし）は403で、一覧を含まない同一の本文");

            // ---- 空の保存先 ----------------------------------------------------------------------------------------------------------
            var empty = await Get(ca);
            Check(empty.Code == 200 && Keys(empty.Json()).SequenceEqual(["consecutiveFailures", "items", "lastAuto", "nextAuto", "state", "truncated"]) && empty.Json().GetProperty("state").GetString() == "ready" &&
                  empty.Json().GetProperty("items").GetArrayLength() == 0 && empty.Json().GetProperty("truncated").GetBoolean() == false && empty.Json().GetProperty("lastAuto").ValueKind == JsonValueKind.Null && empty.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase),
                "空の保存先は ready・一覧なし・最後の自動なし・no-store。実際：" + empty.Body);
            var next = empty.Json().GetProperty("nextAuto");
            Check(Keys(next).SequenceEqual(["at", "timeOfDayMinutesJst", "todayDone"]) && next.GetProperty("timeOfDayMinutesJst").GetInt32() == 210 && !next.GetProperty("todayDone").GetBoolean() &&
                  next.GetProperty("at").GetInt64() == DateTimeOffset.Parse("2026-10-25T18:30:00Z").ToUnixTimeSeconds(), "全体管理者の次回の自動＝当日未作成なら当日の指定時刻（既定 03:30 JST）。実際：" + empty.Body);
            var mEmpty = await Get(cm);
            Check(mEmpty.Code == 200 && !mEmpty.Json().TryGetProperty("nextAuto", out _) && Keys(mEmpty.Json()).SequenceEqual(["consecutiveFailures", "items", "lastAuto", "state", "truncated"]), "担当管理者は200だが nextAuto のキーを含まない（時刻設定は全体管理者だけ）。実際：" + mEmpty.Body);
            await h.Db(async d => { d.BackupSchedules.Add(new BackupSchedule { Id = 1, TimeOfDayMinutesJst = 4 * 60 + 15, Version = 1, UpdatedAt = 1, UpdatedBy = admin.Id }); await d.SaveChangesAsync(); });
            Check((await Get(ca)).Json().GetProperty("nextAuto").GetProperty("timeOfDayMinutesJst").GetInt32() == 255, "保存した時刻設定が次回の自動に反映される");

            // ---- 複数件：auto／manual 混在・未検証・壊れた印・リンク・形式外 --------------------------------------------------------------
            var now = h.Clock.Now;
            var autoNew = Auto(now.AddDays(-1)); var autoOld = Auto(now.AddDays(-3)); var manualNew = Manual(now.AddHours(-2)); var manualRemnant = Manual(now.AddHours(-5));
            var autoBroken = Auto(now.AddDays(-2)); var manualWrongFiles = Manual(now.AddHours(-9)); var manualNoBytes = Manual(now.AddHours(-12));
            Made(root, autoNew, Verified(2000)); Made(root, autoOld, Verified(1000)); Made(root, manualNew, Verified(3000)); Made(root, manualRemnant, null);
            Made(root, autoBroken, "{not json " + Sentinel); Made(root, manualWrongFiles, "{\"files\":\"" + Sentinel + "\",\"bytes\":9}"); Made(root, manualNoBytes, "{\"files\":[]}");
            var linked = Manual(now.AddHours(-1)); Directory.CreateSymbolicLink(Path.Combine(root, linked), outside); File.WriteAllText(Path.Combine(outside, "verified.json"), Verified(777));
            Made(root, "random-" + Sentinel, Verified(5)); Made(root, "pre-restore-20261025T000000000-" + Hex(), Verified(6)); Made(root, "manual-20261025T000000000-ZZ" + Hex()[2..], Verified(7)); Made(root, "manual-20269999T999999999-" + Hex(), Verified(8));
            File.WriteAllText(Path.Combine(root, Manual(now.AddHours(-3))), "通常ファイル");
            var snapshotDir = Tree(root); var snapshotDb = await RoleChecks.All(h);
            var multi = await Get(ca);
            var items = multi.Json().GetProperty("items").EnumerateArray().Select(i => (Kind: i.GetProperty("kind").GetString()!, At: i.GetProperty("at").GetInt64(), Ok: i.GetProperty("verified").GetBoolean(), Bytes: i.GetProperty("bytes"))).ToArray();
            Check(multi.Code == 200 && items.Length == 7 && items.Select(i => i.At).SequenceEqual(items.Select(i => i.At).OrderDescending()), "名前の時刻の新しい順に7件（リンク・形式外・不正日付・通常ファイル・復元前の退避は出さない）。実際：" + multi.Body);
            Check(multi.Json().GetProperty("items").EnumerateArray().All(i => Keys(i).SequenceEqual(["at", "bytes", "kind", "verified"])), "1件のキーは固定（名前・パスを含まない）");
            var byTime = items.ToDictionary(i => i.At);
            long T(string name) { var t = name[(name.IndexOf('T') - 8)..(name.IndexOf('T') + 10)]; return DateTimeOffset.ParseExact(t, "yyyyMMdd'T'HHmmssfff", null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds(); }
            Check(byTime[T(manualNew)] is { Kind: "manual", Ok: true } a && a.Bytes.GetInt64() == 3000 && byTime[T(autoNew)] is { Kind: "auto", Ok: true } b && b.Bytes.GetInt64() == 2000 && byTime[T(autoOld)].Bytes.GetInt64() == 1000, "検証済みは種類・サイズ付き（auto／manual 混在）");
            Check(byTime[T(manualRemnant)] is { Ok: false } r1 && r1.Bytes.ValueKind == JsonValueKind.Null && byTime[T(autoBroken)] is { Ok: false } r2 && r2.Bytes.ValueKind == JsonValueKind.Null && byTime[T(manualWrongFiles)] is { Ok: false } r3 && r3.Bytes.ValueKind == JsonValueKind.Null,
                "印が無い・壊れた・files が配列でないものは verified=false（残骸）でサイズなし（検証済みに見せない）");
            Check(byTime[T(manualNoBytes)] is { Ok: true } r4 && r4.Bytes.ValueKind == JsonValueKind.Null, "検証済みでサイズ不明は bytes=null");
            Check(!items.Any(i => i.At == T(linked)) && !multi.Body.Contains("777"), "リンクは辿らず一覧に出さない（リンク先の内容も出ない）");
            Check(Tree(root) == snapshotDir && RoleChecks.Changed(snapshotDb, await RoleChecks.All(h)) == "" && File.Exists(Path.Combine(outside, "verified.json")), "読取は保存先も DB も変えない（削除・更新・作成なし）");
            Check(Keys((await Get(cm)).Json()).SequenceEqual(["consecutiveFailures", "items", "lastAuto", "state", "truncated"]) && (await Get(cm)).Json().GetProperty("items").GetArrayLength() == 7, "担当管理者にも同じ一覧（時刻は含まない）");

            // ---- 次回の自動：当日の検証済みの自動があれば翌日の指定時刻。未検証・リンク・手動は数えない -----------------------------------------------
            var today = Auto(now.AddHours(-1)); // JST 08:00 に作成（当日分）
            Made(root, today, null);
            Check(!(await Get(ca)).Json().GetProperty("nextAuto").GetProperty("todayDone").GetBoolean(), "当日分が未検証（残骸）なら todayDone=false");
            File.WriteAllText(Path.Combine(root, today, "verified.json"), Verified(10));
            var done = (await Get(ca)).Json().GetProperty("nextAuto");
            Check(done.GetProperty("todayDone").GetBoolean() && done.GetProperty("at").GetInt64() == DateTimeOffset.Parse("2026-10-26T19:15:00Z").ToUnixTimeSeconds(), "当日分が済んでいれば翌日の指定時刻（04:15 JST）。実際：" + done);

            // ---- 最後の自動（状態ファイル）：固定語・時刻・サイズ・所要秒だけ ------------------------------------------------------------------
            var statusPath = Path.Combine(root, "backup-status.json");
            File.WriteAllText(statusPath, "{\"schema\":1,\"lastAuto\":{\"kind\":\"auto\",\"result\":\"ok\",\"name\":\"" + autoNew + "\",\"at\":\"2026-10-25T18:30:05Z\",\"bytes\":2048,\"seconds\":1.25},\"lastManual\":{\"result\":\"ok\"},\"consecutiveFailures\":0,\"remnants\":1,\"retention\":{\"result\":\"ok\"},\"lastRestore\":{\"x\":\"" + Sentinel + "\"}}");
            var okStatus = (await Get(ca)).Json();
            var la = okStatus.GetProperty("lastAuto");
            Check(Keys(la).SequenceEqual(["at", "bytes", "result", "seconds"]) && la.GetProperty("result").GetString() == "ok" && la.GetProperty("at").GetInt64() == DateTimeOffset.Parse("2026-10-25T18:30:05Z").ToUnixTimeSeconds() && la.GetProperty("bytes").GetInt64() == 2048 && la.GetProperty("seconds").GetDouble() == 1.25 &&
                  okStatus.GetProperty("consecutiveFailures").GetInt32() == 0, "最後の自動の成功：固定語・時刻・サイズ・所要秒（名前・手動・復元の記録は出さない）");
            File.WriteAllText(statusPath, "{\"lastAuto\":{\"result\":\"verify\",\"name\":null,\"at\":\"2026-10-25T18:30:05Z\",\"bytes\":999,\"seconds\":9},\"consecutiveFailures\":3}");
            var failed = (await Get(ca)).Json();
            Check(failed.GetProperty("lastAuto").GetProperty("result").GetString() == "verify" && failed.GetProperty("lastAuto").GetProperty("bytes").ValueKind == JsonValueKind.Null && failed.GetProperty("lastAuto").GetProperty("seconds").ValueKind == JsonValueKind.Null && failed.GetProperty("consecutiveFailures").GetInt32() == 3,
                "最後の自動の失敗：段階の固定語・連続失敗回数。失敗にサイズ・所要秒は付けない");
            File.WriteAllText(statusPath, "{\"lastAuto\":{\"result\":\"" + Sentinel + "\",\"at\":\"" + Sentinel + "\"},\"consecutiveFailures\":\"" + Sentinel + "\"}");
            var odd = (await Get(ca)).Json();
            Check(odd.GetProperty("lastAuto").GetProperty("result").GetString() == "failed" && odd.GetProperty("lastAuto").GetProperty("at").ValueKind == JsonValueKind.Null && odd.GetProperty("consecutiveFailures").GetInt32() == 0, "固定語でない結果は failed・不正な時刻は null に丸める（成功に見せず、内容を出さない）");
            File.WriteAllText(statusPath, "{ broken " + Sentinel);
            var broken = await Get(ca);
            Check(broken.Code == 200 && broken.Json().GetProperty("lastAuto").ValueKind == JsonValueKind.Null, "状態ファイルが壊れていても一覧は返し、最後の自動は null（成功に見せない）");
            File.WriteAllText(statusPath, "{\"lastAuto\":{\"result\":\"ok\"},\"pad\":\"" + new string('x', BackupListReader.StatusLimitBytes) + "\"}");
            Check((await Get(ca)).Json().GetProperty("lastAuto").ValueKind == JsonValueKind.Null, "上限を超える状態ファイルは読まない");
            File.Delete(statusPath);
            var linkTarget = Path.Combine(outside, "status.json"); File.WriteAllText(linkTarget, "{\"lastAuto\":{\"result\":\"ok\"},\"consecutiveFailures\":4}");
            File.CreateSymbolicLink(statusPath, linkTarget);
            var linkStatus = (await Get(ca)).Json();
            Check(linkStatus.GetProperty("lastAuto").ValueKind == JsonValueKind.Null && linkStatus.GetProperty("consecutiveFailures").GetInt32() == 0, "リンクの状態ファイルは読まない");
            File.Delete(statusPath);

            // ---- 削除・更新の経路が無い --------------------------------------------------------------------------------------------------
            var post = await ca.Post(Route, new { operationId = Guid.NewGuid().ToString() });
            var del = await ca.Send(HttpMethod.Delete, Route + "/anything", "");
            Check(post.Code is 404 or 405 && del.Code is 404 or 405 && Tree(root).Contains(autoNew) && (await ca.Get(Route + "?x=1")).Code == 400, "POST・DELETE の経路は無く（404／405）、クエリ文字列は400。保存先は変わらない");

            // ---- 保存先が読めない：unavailable（成功を装わない）。リンクの保存先も辿らない ------------------------------------------------------
            await using var h2 = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(Path.Combine(outside, "missing"))));
            var a2 = await RoleChecks.Admin(h2, "bl2-admin"); var (c2, _) = await h2.Login(a2);
            var un = await Get(c2);
            Check(un.Code == 200 && un.Json().GetProperty("state").GetString() == "unavailable" && un.Json().GetProperty("items").GetArrayLength() == 0 && !un.Json().TryGetProperty("nextAuto", out _), "保存先が無ければ unavailable（空の一覧・次回の自動を出さない）。実際：" + un.Body);
            var rootLink = Path.Combine(Path.GetTempPath(), "sem-backup-list-link-" + Guid.NewGuid().ToString("N"));
            Directory.CreateSymbolicLink(rootLink, root);
            try
            {
                await using var h3 = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(rootLink)));
                var a3 = await RoleChecks.Admin(h3, "bl3-admin"); var (c3, _) = await h3.Login(a3);
                Check((await Get(c3)).Json().GetProperty("state").GetString() == "unavailable", "保存先自体がリンクなら辿らず unavailable");
            }
            finally { File.Delete(rootLink); }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } try { Directory.Delete(outside, true); } catch (IOException) { } }
    }

    // 専用の読取窓（sem-backup-state）とユーザー別制限。イベント系の共有読取窓・管理系の窓は消費しない。
    static async Task RunLimitsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using (var limited = await Harness.StartAsync(o => o.BackupManualUserPermitLimit = 3, services: s => s.AddSingleton(new BackupSettings(root))))
            {
                var a = await RoleChecks.Admin(limited, "blu-a"); var b = await RoleChecks.Admin(limited, "blu-b");
                var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
                var codes = new List<int>();
                for (var i = 0; i < 5; i++) codes.Add((await Get(c)).Code);
                Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限3を超えると429）。実際：" + string.Join(",", codes));
                Check((await Get(c2)).Code == 200, "別の利用者の枠は独立");
            }
            await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3, productReadLimit: true, services: s => s.AddSingleton(new BackupSettings(root))))
            {
                var a = await RoleChecks.Admin(limited, "bli-a"); var (c, _) = await limited.Login(a);
                var codes = new List<int>();
                for (var i = 0; i < 5; i++) codes.Add((await Get(c)).Code);
                Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "IP別の専用窓（sem-backup-state）。実際：" + string.Join(",", codes));
                var events = new List<int>();
                for (var i = 0; i < 5; i++) events.Add((await c.Get("/api/ui/events")).Code);
                Check(events.All(x => x != 429) && (await c.Get("/api/ui/event-creation/editor")).Code != 429, "専用窓を使い切っても、イベント系の共有読取窓（sem-event-read）・管理系の窓（sem-event-admin）は別。実際：" + string.Join(",", events));
                var before = new List<int>();
                await using var other = await Harness.StartAsync(o => o.IpPermitLimit = 3, productReadLimit: true, services: s => s.AddSingleton(new BackupSettings(root)));
                var oa = await RoleChecks.Admin(other, "bli-o"); var (oc, _) = await other.Login(oa);
                for (var i = 0; i < 3; i++) before.Add((await oc.Get("/api/ui/events")).Code);
                for (var i = 0; i < 4; i++) before.Add((await Get(oc)).Code);
                Check(before.Take(3).All(x => x != 429) && before.Skip(3).Take(3).All(x => x == 200), "イベント系の読取を先に消費しても、保管一覧の窓は別（200）。実際：" + string.Join(",", before));
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // 大量：走査・一覧の件数に上限。上限を超える保管でも固定の時間・件数で返る。
    static void RunScanLimit()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            for (var i = 0; i < 130; i++) Made(root, Manual(start.AddMinutes(i)), i % 2 == 0 ? Verified(i) : null);
            var sw = Stopwatch.StartNew();
            var view = BackupListReader.Read(root)!;
            Check(view.Items.Count == BackupListReader.ItemLimit && view.Truncated && view.Items[0].At == start.AddMinutes(129).ToUnixTimeSeconds() && view.Items.Zip(view.Items.Skip(1)).All(p => p.First.At > p.Second.At), "130件あっても一覧は新しい順に上限100件で truncated");
            Check(view.Items.All(i => i.Verified == (((i.At - start.ToUnixTimeSeconds()) / 60) % 2 == 0)), "上限内の検証済み／残骸の判定は正しい");
            for (var i = 0; i < BackupListReader.ScanLimit + 200; i++) Directory.CreateDirectory(Path.Combine(root, "x" + i));
            sw.Restart();
            var big = BackupListReader.Read(root)!;
            Check(big.Items.Count <= BackupListReader.ItemLimit && big.Truncated && sw.Elapsed < TimeSpan.FromSeconds(20), "走査の上限（" + BackupListReader.ScanLimit + "件）を超える保存先でも件数・時間が有限。" + sw.ElapsedMilliseconds + "ms");
            Check(BackupListReader.ItemLimit == 100 && BackupListReader.ScanLimit == 5000, "上限の既定値（暫定）：一覧100件・走査5000件");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
