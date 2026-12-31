using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// サービス設定の自動バックアップ（編集の検知 → 数秒まとめる → 1件作る）と、一覧API（GET /api/ui/admin/service-settings-backups）の検査。
/// 実HTTP経路・合成DB・手動の時計・一時ディレクトリ。実DB・実鍵・実volumeには触れない。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class ServiceSettingsBackupChecks
{
    const string Route = "/api/ui/admin/service-settings-backups";
    static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    static string[] Dirs(string root) => Directory.GetDirectories(root).Select(p => Path.GetFileName(p)!).Where(n => BackupNames.ServiceSettings.IsMatch(n)).Order(StringComparer.Ordinal).ToArray();

    public static async Task RunAsync()
    {
        await RunPipelineAsync();
        await RunEndpointAsync();
        await RunRestoreEndpointAsync();
        await RunCatalogEndpointAsync();
        RunTrigger();
        RunRegistration();
    }

    static void RunTrigger()
    {
        var t = new ManualTimeProvider(Start); var trigger = new ServiceSettingsBackupTrigger(t);
        Check(!trigger.Pending && !trigger.TryTake(), "合図が無ければ何もしない");
        trigger.Notify(); t.Advance(TimeSpan.FromSeconds(4));
        Check(trigger.Pending && !trigger.TryTake(), "合図から5秒は待つ（途中の状態を取らない）");
        trigger.Notify(); t.Advance(TimeSpan.FromSeconds(4)); // 最後の合図から4秒
        Check(!trigger.TryTake(), "続けて保存されたら待ちを延ばす");
        t.Advance(TimeSpan.FromSeconds(1));
        Check(trigger.TryTake() && !trigger.Pending && !trigger.TryTake(), "静かになって5秒で1回だけ取る（まとめる）");
        // 保存が続いても30秒で取る。
        trigger.Notify();
        for (var i = 0; i < 8; i++) { t.Advance(TimeSpan.FromSeconds(4)); if (i < 7) { Check(!trigger.TryTake(), "30秒までは待つ " + i); trigger.Notify(); } }
        Check(trigger.TryTake(), "合図が続いても最初から30秒で取る");
        // 時計の巻き戻り。
        trigger.Notify(); t.Rewind(TimeSpan.FromMinutes(10));
        Check(!trigger.TryTake(), "時計が戻ったら数え直す");
    }

    static async Task RunPipelineAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-settings-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var time = new ManualTimeProvider(Start);
            var trigger = new ServiceSettingsBackupTrigger(time);
            var interceptor = new ServiceSettingsChangeInterceptor(trigger);
            await using var h = await Harness.StartAsync(services: s => s.ConfigureDbContext<ApplicationDbContext>(o => o.AddInterceptors(interceptor)));
            var product = new ProductSettings(h.DbPath, Path.Combine(h.Dir, "startup"), new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
            var error = new StringWriter();
            var worker = new ServiceSettingsBackupWorker(trigger, new ServiceSettingsBackupWriter(product, new BackupSettings(root), time, 1024 * 1024), time, new ServiceSettingsBackupWorkerOptions(Error: error, MaxRetries: 2));

            // 検知：EFの保存・ExecuteUpdate・ExecuteDelete のどれでも、サービス設定の表への変更だけが合図になる。
            time.Advance(TimeSpan.FromSeconds(31)); trigger.TryTake(); // 起動時の初期化（組込みのテーマ・既定値）の書込みは数えない
            Check(!trigger.Pending, "（前提）合図なし");
            await h.Db(async d => { d.Set<ServiceSettings>().Add(new ServiceSettings { Id = 1, Name = "合成サービス", RowVersion = 1 }); await d.SaveChangesAsync(); });
            Check(trigger.Pending, "検知：保存（SaveChanges）で設定を作る");
            time.Advance(TimeSpan.FromSeconds(31)); trigger.TryTake();
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, "更新"));});
            Check(trigger.Pending, "検知：ExecuteUpdate（版つきの条件更新）");
            time.Advance(TimeSpan.FromSeconds(31)); trigger.TryTake();
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 999).ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, "無し")); });
            Check(!trigger.Pending, "検知しない：1行も変わらなかった更新（版の食い違いなど）");
            await h.Db(async d => { d.Audits.Add(new Audit { Id = "ss-audit-1", ActorId = "x", Action = "X", EntityId = "y", At = 1, Detail = "d" }); await d.SaveChangesAsync(); });
            await h.Db(async d => { _ = await d.Set<ServiceSettings>().AsNoTracking().ToListAsync(); });
            Check(!trigger.Pending, "検知しない：設定でない表の書込み・設定の読取");
            await h.Db(async d => { d.Set<PartPreset>().Add(new PartPreset { Id = Guid.NewGuid().ToString(), Name = "合成パート", NormalizedName = "合成パート" }); await d.SaveChangesAsync(); });
            Check(trigger.Pending, "検知：演奏パート（イベントプリセット設定）");
            time.Advance(TimeSpan.FromSeconds(31)); trigger.TryTake();
            await h.Db(async d => { await d.Set<PartPreset>().ExecuteDeleteAsync(); });
            Check(trigger.Pending, "検知：ExecuteDelete");
            time.Advance(TimeSpan.FromSeconds(31)); trigger.TryTake();

            // 取る：最初の周期は見回し、合図が無ければ idle。
            Check(await worker.RunOnceAsync(default) == "sweep" && await worker.RunOnceAsync(default) == "idle" && Dirs(root).Length == 0, "合図が無ければ何も作らない（最初の周期は期限切れの見回しだけ）");
            // 保存 → 5秒たたないうちは作らない → 静かになったら1件。
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Description, "説明1")); });
            time.Advance(TimeSpan.FromSeconds(3));
            Check(await worker.RunOnceAsync(default) == "idle" && Dirs(root).Length == 0, "保存の直後は作らない");
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Description, "説明2")); }); // 続けて別項目の保存
            time.Advance(TimeSpan.FromSeconds(6));
            Check(await worker.RunOnceAsync(default) == "ok" && Dirs(root).Length == 1, "続けて保存しても1件にまとまる");
            var text = File.ReadAllText(Path.Combine(root, Dirs(root)[0], "settings.json"));
            Check(text.Contains("説明2") && !text.Contains("説明1"), "最後の保存の内容を取る");
            // 取り消された保存（内容が前回と同じ）は積まない。
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Description, "説明2")); });
            time.Advance(TimeSpan.FromSeconds(6));
            Check(await worker.RunOnceAsync(default) == "unchanged" && Dirs(root).Length == 1, "内容が同じなら積まない");

            // 他のバックアップが保存先を使用中：失敗ではなく、少し待ってやり直す。上限を超えたら固定語1行。
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Description, "説明3")); });
            using (new FileStream(Path.Combine(root, BackupRunner.LockFileName), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            {
                time.Advance(TimeSpan.FromSeconds(6));
                Check(await worker.RunOnceAsync(default) == "busy" && trigger.Pending && error.ToString().Length == 0, "使用中は busy・合図を残す・失敗の出力なし（1回目）");
                time.Advance(TimeSpan.FromSeconds(6));
                Check(await worker.RunOnceAsync(default) == "busy" && trigger.Pending && error.ToString().Length == 0, "使用中は busy・合図を残す（2回目）");
                time.Advance(TimeSpan.FromSeconds(6));
                Check(await worker.RunOnceAsync(default) == "busy" && !trigger.Pending && error.ToString().Trim() == "SEM_SETTINGS_BACKUP_FAILED stage=busy", "続けて使用中なら、固定語1行だけ出して諦める");
            }
            // 利用者の保存はバックアップの失敗に影響されない（検知は保存を妨げない）。やり直しで取れる。
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Description, "説明4")); });
            time.Advance(TimeSpan.FromSeconds(6));
            Check(await worker.RunOnceAsync(default) == "ok" && Dirs(root).Length == 2, "使用中でなくなれば、次の保存で取れる");
            // 7日を超えたものは、見回しで消える。日次・手動には触れない。
            var oldName = BackupNames.CreateServiceSettings(time.GetUtcNow().AddDays(-9));
            Directory.CreateDirectory(Path.Combine(root, oldName)); File.WriteAllText(Path.Combine(root, oldName, "verified.json"), "{\"files\":[]}");
            var autoName = BackupNames.Create(BackupKind.Auto, time.GetUtcNow().AddDays(-40)); Directory.CreateDirectory(Path.Combine(root, autoName)); File.WriteAllText(Path.Combine(root, autoName, "verified.json"), "{\"files\":[]}");
            time.Advance(TimeSpan.FromHours(1));
            Check(await worker.RunOnceAsync(default) == "sweep" && !Directory.Exists(Path.Combine(root, oldName)) && Directory.Exists(Path.Combine(root, autoName)), "1時間ごとの見回しで7日超だけを消す（日次には触れない）");
            Check(!error.ToString().Contains(root) && !error.ToString().Contains("Exception"), "出力にパス・例外本文がない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static async Task RunEndpointAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-settings-backup-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using (var off = await Harness.StartAsync())
            {
                var a = await RoleChecks.Admin(off, "ssb-off-admin"); var (ca, _) = await off.Login(a);
                var r = await ca.Get(Route);
                Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "disabled" && r.Json().GetProperty("items").GetArrayLength() == 0 && r.Json().GetProperty("retentionDays").GetInt32() == 7, "保存先が未構成なら disabled（空の一覧を成功に見せない）：" + r.Body);
            }
            var old = BackupNames.CreateServiceSettings(DateTimeOffset.UtcNow.AddHours(-30)); var fresh = BackupNames.CreateServiceSettings(DateTimeOffset.UtcNow.AddHours(-1)); var broken = BackupNames.CreateServiceSettings(DateTimeOffset.UtcNow.AddMinutes(-10));
            Directory.CreateDirectory(Path.Combine(root, old)); File.WriteAllText(Path.Combine(root, old, "verified.json"), "{\"files\":[],\"bytes\":1234}");
            Directory.CreateDirectory(Path.Combine(root, fresh)); File.WriteAllText(Path.Combine(root, fresh, "verified.json"), "{\"files\":[],\"bytes\":5678,\"secret\":\"SENTINEL-SSB\"}");
            Directory.CreateDirectory(Path.Combine(root, broken));
            Directory.CreateDirectory(Path.Combine(root, "auto-20261201-20261201T000000000-" + new string('d', 32))); // 日次は一覧に出さない
            await using var h = await Harness.StartAsync(services: s => s.AddSingleton(new BackupSettings(root)));
            var admin = await RoleChecks.Admin(h, "ssb-admin"); var general = await h.SeedUser("ssb-general"); var manager = await h.SeedUser("ssb-manager");
            var (adminClient, _) = await h.Login(admin); var (generalClient, _) = await h.Login(general); var (managerClient, _) = await h.Login(manager);
            var presets = (await adminClient.Get("/api/ui/event-creation/editor")).Json();
            var created = await adminClient.Post("/api/ui/events", new Dictionary<string, object?>
            {
                ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "設定バックアップ検査", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
                ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
            });
            await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
            var before = string.Join("|", Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));

            var r2 = await adminClient.Get(Route); var j = r2.Json();
            var items = j.GetProperty("items").EnumerateArray().ToArray();
            Check(r2.Code == 200 && j.GetProperty("state").GetString() == "ready" && j.GetProperty("retentionDays").GetInt32() == 7 && items.Length == 3 && !j.GetProperty("truncated").GetBoolean(), "全体管理者は一覧を読める（3件・7日）：" + r2.Body);
            Check(items.All(i => i.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "at", "bytes", "id", "verified" })) && items[0].GetProperty("verified").GetBoolean() == false && items[1].GetProperty("bytes").GetInt64() == 5678 && items[2].GetProperty("bytes").GetInt64() == 1234
                && items[0].GetProperty("at").GetInt64() > items[1].GetProperty("at").GetInt64() && items[1].GetProperty("at").GetInt64() > items[2].GetProperty("at").GetInt64(), "新しい順・未検証は verified=false・サイズは検証済みだけ");
            Check(!r2.Body.Contains("settings-") && !r2.Body.Contains(root) && !r2.Body.Contains("SENTINEL-SSB") && !r2.Body.Contains("auto-") && !r2.Body.Contains("verified.json"), "名前・パス・印の中身を返さない（日次は含まない）");
            Check((await h.NewClient().Get(Route)).Code == 401, "未認証は401");
            var forbidden = new[] { await generalClient.Get(Route), await managerClient.Get(Route) };
            Check(forbidden.All(x => x.Code == 403) && forbidden[0].Body == forbidden[1].Body && !forbidden[0].Body.Contains("items"), "一般・担当管理者は403（全体管理者だけ）で、一覧を含まない同一の本文");
            Check((await adminClient.Get(Route + "?x=1")).Code == 400, "クエリ文字列は400");
            Check((await adminClient.Post(Route, new Dictionary<string, object?>())).Code is 404 or 405, "読むだけ（POSTは無い）");
            Check(before == string.Join("|", Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)), "保存先を変更しない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }


    // 復元API：試算（preview）と実行（restore）。実HTTP経路・合成DB。保管は書き出し部品で実際に作る。
    static async Task RunRestoreEndpointAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-settings-restore-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            await using var h = await Harness.StartAsync(services: s =>
            {
                s.AddSingleton(new BackupSettings(root));
                s.AddSingleton(sp =>
                {
                    using var scope = sp.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetDbConnection().DataSource;
                    return new ProductSettings(db, Path.Combine(Path.GetDirectoryName(db)!, "startup"), new AuthenticationSettings("https://localhost:5001", Path.Combine(Path.GetDirectoryName(db)!, "keys")));
                });
            });
            var product = new ProductSettings(h.DbPath, Path.Combine(h.Dir, "startup"), new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
            var admin = await RoleChecks.Admin(h, "ssr-admin"); var general = await h.SeedUser("ssr-general"); var manager = await h.SeedUser("ssr-manager");
            var (ac, _) = await h.Login(admin); var (gc, _) = await h.Login(general); var (mc, _) = await h.Login(manager);
            await h.Db(async d => { d.Set<ServiceSettings>().Add(new ServiceSettings { Id = 1, Name = "戻り先の名前", RowVersion = 1 }); await d.SaveChangesAsync(); });
            var snap = await new ServiceSettingsBackupWriter(product, new BackupSettings(root), TimeProvider.System, 1024 * 1024).RunAsync();
            Check(snap.Stage == "ok" && snap.Name is not null, "（前提）戻り先の保管を作る");
            var id = snap.Name![^32..];
            await h.Db(async d => { await d.Set<ServiceSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, "あとで変えた名前")); });
            var P = Route + "/" + id + "/preview"; var R = Route + "/restore";
            var list = (await ac.Get(Route)).Json().GetProperty("items").EnumerateArray().First();
            Check(list.GetProperty("id").GetString() == id, "一覧は戻す対象の識別子（32桁）を返す");

            Check((await h.NewClient().Get(P)).Code == 401 && (await gc.Get(P)).Code == 403 && (await mc.Get(P)).Code == 403, "試算：未認証401・一般/担当管理者403");
            Check((await ac.Get(Route + "/" + new string('f', 32) + "/preview")).Code == 404 && (await ac.Get(Route + "/not-an-id/preview")).Code is 404 or 400, "試算：無い／不正な識別子は404（400）");
            var pv = await ac.Get(P); var pj = pv.Json();
            Check(pv.Code == 200 && pj.GetProperty("total").GetInt32() >= 1 && pj.GetProperty("tables").EnumerateArray().Any(t => t.GetProperty("changed").GetInt32() > 0) && pj.GetProperty("notRestored").GetString()!.Contains("SMTP") && pj.GetProperty("kept").GetArrayLength() == 0, "試算：変更件数と戻さないものを返す：" + pv.Body);
            Check(!pv.Body.Contains("戻り先の名前") && !pv.Body.Contains("あとで変えた名前") && !pv.Body.Contains(root), "試算は値・パスを返さない");
            Check(Scalar(h.DbPath, "SELECT \"Name\" FROM \"ServiceSettings\"") == "あとで変えた名前" && Dirs(root).Length == 1, "試算は何も変えず、保管も増やさない");

            var ok = new Dictionary<string, object?> { ["id"] = id, ["confirm"] = "戻す" };
            Check((await h.NewClient().Post(R, ok)).Code == 401 && (await gc.Post(R, ok)).Code == 403 && (await mc.Post(R, ok)).Code == 403, "実行：未認証401・一般/担当管理者403");
            Check((await ac.Post(R, new Dictionary<string, object?> { ["id"] = id })).Code == 400 && (await ac.Post(R, new Dictionary<string, object?> { ["id"] = id, ["confirm"] = false })).Code == 400 && (await ac.Post(R, new Dictionary<string, object?> { ["id"] = id, ["confirm"] = true })).Code == 400 && (await ac.Post(R, new Dictionary<string, object?> { ["id"] = id, ["confirm"] = "戻さない" })).Code == 400
                && (await ac.Post(R, new Dictionary<string, object?> { ["id"] = id, ["confirm"] = "戻す", ["x"] = 1 })).Code == 400, "実行：確認の語が無い・違う・真偽値・不要な項目は400");
            Check((await ac.Post(R, new Dictionary<string, object?> { ["id"] = new string('f', 32), ["confirm"] = "戻す" })).Code == 404, "実行：無い識別子は404");
            Check(Scalar(h.DbPath, "SELECT \"Name\" FROM \"ServiceSettings\"") == "あとで変えた名前", "拒否された実行は何も変えない");

            var rr = await ac.Post(R, ok); var rj = rr.Json();
            Check(rr.Code == 200 && rj.GetProperty("restored").GetBoolean() && rj.GetProperty("total").GetInt32() >= 1 && !rr.Body.Contains("戻り先の名前") && !rr.Body.Contains(root), "実行：200・件数だけを返す：" + rr.Body);
            Check(Scalar(h.DbPath, "SELECT \"Name\" FROM \"ServiceSettings\"") == "戻り先の名前", "実行：設定が戻る");
            Check(Dirs(root).Length == 2, "実行：戻す前の状態も保管する（戻す操作を取り消せる）");
            var audit = Scalar(h.DbPath, "SELECT \"Action\"||'|'||\"EntityId\"||'|'||\"Detail\" FROM \"Audits\" WHERE \"Action\" = 'ServiceSettingsRestored'");
            Check(audit.StartsWith("ServiceSettingsRestored|service-settings|") && !audit.Contains("戻り先の名前") && !audit.Contains("あとで変えた名前"), "実行：監査に結果の件数だけを残す（値・名前は書かない）");
            Check(Scalar(h.DbPath, "SELECT \"ActorId\" FROM \"Audits\" WHERE \"Action\" = 'ServiceSettingsRestored'") == admin.Id, "実行：監査に実行者（全体管理者）を残す");
            Check(Scalar(h.DbPath, "SELECT \"AfterState\" FROM \"Audits\" WHERE \"Action\" = 'ServiceSettingsRestored'").Contains("戻した時点のバックアップ"), "サービス設定の復元の監査に操作後の状態データが残る");
            var again = await ac.Post(R, ok);
            Check(again.Code == 200 && again.Json().GetProperty("total").GetInt32() == 0, "もう一度戻しても変更なし");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static string Scalar(string db, string sql)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db + ";Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    // バックアップ一覧（全保管）と削除のAPI。
    static async Task RunCatalogEndpointAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-catalog-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const string Route = "/api/ui/admin/backup-catalog";
        try
        {
            await using (var off = await Harness.StartAsync())
            {
                var a0 = await RoleChecks.Admin(off, "cat-off-admin"); var (c0, _) = await off.Login(a0);
                var r0 = await c0.Get(Route);
                Check(r0.Code == 200 && r0.Json().GetProperty("state").GetString() == "disabled" && r0.Json().GetProperty("items").GetArrayLength() == 0, "保存先が未構成なら disabled");
                Check((await c0.Post(Route + "/delete", new Dictionary<string, object?> { ["id"] = new string('a', 32), ["confirm"] = "削除" })).Code == 409, "未構成の削除は409");
            }
            string Mk(string name, bool verified = true) { var d = Path.Combine(root, name); Directory.CreateDirectory(d); if (verified) File.WriteAllText(Path.Combine(d, "verified.json"), "{\"files\":[],\"bytes\":77}"); return name[^32..]; }
            var idA = Mk(BackupNames.Create(BackupKind.Auto, DateTimeOffset.UtcNow.AddHours(-2))); var idM = Mk(BackupNames.Create(BackupKind.Manual, DateTimeOffset.UtcNow.AddHours(-3)));
            var idB = Mk(BackupNames.Create(BackupKind.Manual, DateTimeOffset.UtcNow.AddHours(-4)), false);
            await using var h = await Harness.StartAsync(services: s =>
            {
                s.AddSingleton(new BackupSettings(root));
                s.AddSingleton(sp =>
                {
                    using var scope = sp.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetDbConnection().DataSource;
                    return new ProductSettings(db, Path.Combine(Path.GetDirectoryName(db)!, "startup"), new AuthenticationSettings("https://localhost:5001", Path.Combine(Path.GetDirectoryName(db)!, "keys")));
                });
            });
            var admin = await RoleChecks.Admin(h, "cat-admin"); var general = await h.SeedUser("cat-general"); var manager = await h.SeedUser("cat-manager");
            var (ac, _) = await h.Login(admin); var (gc, _) = await h.Login(general); var (mc, _) = await h.Login(manager);
            var lr = await ac.Get(Route); var j = lr.Json(); var items = j.GetProperty("items").EnumerateArray().ToArray();
            Check(lr.Code == 200 && j.GetProperty("state").GetString() == "ready" && items.Length == 3 && items[0].GetProperty("reason").GetString() == "auto" && items[0].GetProperty("bytes").GetInt64() == 77 && !items[2].GetProperty("valid").GetBoolean()
                && items.All(i => i.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "at", "bytes", "id", "reason", "valid" })), "一覧：新しい順・理由・サイズ・作成途中はvalid=false：" + lr.Body);
            Check(!lr.Body.Contains("manual-") && !lr.Body.Contains("auto-") && !lr.Body.Contains(root), "一覧：名前・パスを返さない");
            Check((await h.NewClient().Get(Route)).Code == 401 && (await gc.Get(Route)).Code == 403 && (await mc.Get(Route)).Code == 403 && (await ac.Get(Route + "?x=1")).Code == 400, "一覧：未認証401・一般/担当管理者403・クエリ400");
            var del = Route + "/delete"; Dictionary<string, object?> Body(string id, object? confirm) => new() { ["id"] = id, ["confirm"] = confirm };
            Check((await h.NewClient().Post(del, Body(idM, "削除"))).Code == 401 && (await gc.Post(del, Body(idM, "削除"))).Code == 403 && (await mc.Post(del, Body(idM, "削除"))).Code == 403, "削除：未認証401・一般/担当管理者403");
            Check((await ac.Post(del, Body(idM, true))).Code == 400 && (await ac.Post(del, Body(idM, "消す"))).Code == 400 && (await ac.Post(del, new Dictionary<string, object?> { ["id"] = idM })).Code == 400
                && (await ac.Post(del, new Dictionary<string, object?> { ["id"] = idM, ["confirm"] = "削除", ["x"] = 1 })).Code == 400, "削除：確認の語が無い・違う・真偽値・不要な項目は400");
            Check((await ac.Post(del, Body(new string('f', 32), "削除"))).Code == 404 && Directory.GetDirectories(root).Length == 3, "削除：無い識別子は404・何も消えない");
            // 復旧の予約が有効なあいだは消せない
            var product = new ProductSettings(h.DbPath, Path.Combine(h.Dir, "startup"), new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
            var autoName = Directory.GetDirectories(root).Select(Path.GetFileName).First(n => n!.EndsWith(idA))!;
            var made = RestoreReservation.Create(product, new BackupSettings(root), autoName, RestoreReservation.MarkerSha(new BackupSettings(root), autoName) ?? "", admin.Id, DateTimeOffset.UtcNow, out _);
            Check(made == ReservationCreate.Created, "（前提）復旧の予約を作る");
            var held = await ac.Post(del, Body(idM, "削除"));
            Check(held.Code == 409 && held.Body.Contains("予約") && Directory.GetDirectories(root).Length == 3, "削除：復旧の予約が有効なあいだは409（消さない）");
            RestoreReservation.Cancel(new BackupSettings(root));
            var dr = await ac.Post(del, Body(idM, "削除"));
            Check(dr.Code == 200 && dr.Json().GetProperty("deleted").GetBoolean() && Directory.GetDirectories(root).Length == 2 && !dr.Body.Contains("manual-"), "削除：1件だけ消える");
            var audit = Scalar(h.DbPath, "SELECT \"ActorId\"||'|'||\"Action\"||'|'||\"EntityId\"||'|'||\"Detail\" FROM \"Audits\" WHERE \"Action\" = 'BackupDeleted'");
            Check(audit.StartsWith(admin.Id + "|BackupDeleted|backup|手動（取得 ") && audit.EndsWith("JST）を削除") && !audit.Contains(idM) && !audit.Contains(root), "削除：監査に実行者・種類・取得時刻を残す（名前・パスは書かない）");
            Check((await ac.Post(del, Body(idM, "削除"))).Code == 404, "同じものをもう一度は404");
            Check((await ac.Post(del, Body(idB, "削除"))).Code == 200 && Directory.GetDirectories(root).Length == 1, "作成途中のものも消せる");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // 登録：保存先が設定されたときだけ、検知の口・合図・書き出し・ワーカーが入る。
    static void RunRegistration()
    {
        var auth = new AuthenticationSettings("https://localhost:5001", "/tmp/x/keys");
        var product = new ProductSettings("/tmp/x/sem.db", "/tmp/x/startup", auth);
        var none = new ServiceCollection(); none.AddSemBackup(product, null);
        Check(none.Count == 0, "未設定：何も登録しない（検知の口も入らない）");
        var services = new ServiceCollection(); services.AddSingleton(TimeProvider.System); services.AddScoped<ApplicationDbContext>(_ => null!);
        services.AddSemBackup(product, new BackupSettings("/tmp/x/bk"), new BackupRunnerOptions(Error: TextWriter.Null, RefuseRoot: false));
        using var sp = services.BuildServiceProvider();
        Check(sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<ServiceSettingsBackupWorker>().Count() == 1 && sp.GetService<ServiceSettingsChangeInterceptor>() is not null
            && ReferenceEquals(sp.GetRequiredService<ServiceSettingsBackupTrigger>(), sp.GetRequiredService<ServiceSettingsBackupTrigger>()), "設定あり：検知の口・合図・ワーカーが1つずつ登録される");
        var program = File.ReadAllText(FindFile("src/Sem.Web/Program.cs"));
        Check(program.Contains("sp.GetService<ServiceSettingsChangeInterceptor>()") && program.Contains("AddInterceptors(settingsBackup)"), "Program.cs：DbContextが検知の口を（あれば）つける");
    }

    static string FindFile(string relative)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) { var p = Path.Combine(d.FullName, relative); if (File.Exists(p)) return p; }
        throw new FileNotFoundException(relative);
    }
}
