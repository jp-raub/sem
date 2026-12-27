using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>検査用の停止口。実際には止めず、予約された回数と、停止の直前の確認（予約がまだ有効か）の答えだけを記録する。</summary>
sealed class RecordingShutdown : IServiceRestoreShutdown
{
    public readonly List<Func<bool>> Scheduled = [];
    public void Schedule(Func<bool> stillReserved) => Scheduled.Add(stillReserved);
}

/// <summary>
/// サービス全体の復旧のAPI（GET／POST /api/ui/admin/service-restore…。設計 docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）の検査。
/// 実HTTP経路・合成DB・偽の時計・一時ディレクトリの合成バックアップ（実際の BackupRunner で作る）。偽の再認証（発行したchallengeだけが成功）を使い、アプリは止めない。
/// 実DB・実鍵・実volumeには触れない。復元そのもの（起動時の適用）は tests/Sem.Hosting.Checks で確かめる。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class ServiceRestoreChecks
{
    const string Route = "/api/ui/admin/service-restore";
    static readonly List<string> Bodies = [];
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();

    sealed record Layout(string Dir, string Db, string Keys, string Startup, string Bk)
    {
        public ProductSettings Product => new(Db, Startup, new("https://localhost:19878", Keys));
        public BackupSettings Backup => new(Bk);
    }

    static async Task<Layout> MakeLayout()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sem-service-restore-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var unix700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var data = Path.Combine(dir, "data"); var l = new Layout(dir, Path.Combine(data, "sem.sqlite"), Path.Combine(data, "keys"), Path.Combine(dir, "startup"), Path.Combine(dir, "bk"));
        foreach (var d in new[] { data, l.Keys, l.Startup, l.Bk }) Directory.CreateDirectory(d, unix700);
        var seed = new ServiceCollection(); seed.AddLogging();
        seed.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(l.Db, Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate)));
        seed.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using (var provider = seed.BuildServiceProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }
        var keys = new ServiceCollection(); keys.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(l.Keys));
        using (var sp = keys.BuildServiceProvider()) sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
        return l;
    }

    static async Task<string> Backup(Layout l, BackupKind kind)
    {
        var r = await new BackupRunner(l.Product, l.Backup, new BackupRunnerOptions(null, TextWriter.Null, false)).RunAsync(kind);
        Check(r.Succeeded, "復旧API：検査用のバックアップ作成"); return r.Name!;
    }

    static async Task<string> AddKey(Harness h, Seed u)
    {
        var credentialId = System.Text.Encoding.UTF8.GetBytes("key-of-" + u.Id);
        using var scope = h.App.Services.CreateScope();
        var store = (IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
        await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = u.Id }, new UserPasskeyInfo(credentialId, [1, 2, 3], h.Clock.Now, 0, [], true, true, false, [], []) { Name = "鍵1" }, default);
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SaveChangesAsync();
        return WebEncoders.Base64UrlEncode(credentialId);
    }

    static async Task<Resp> Post(Client c, string path, object body) { var r = await c.Post(Route + path, body); Bodies.Add(r.Body); return r; }

    public static async Task RunAsync()
    {
        await RunDisabledAsync();
        await RunMainAsync();
    }

    // バックアップ先が未構成：固定語 disabled。権限は先。
    static async Task RunDisabledAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await h.SeedUser("sr-d-admin", "全体 太郎", admin: true); var general = await h.SeedUser("sr-d-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var r = await ca.Get(Route); Bodies.Add(r.Body);
        Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "disabled" && r.Json().GetProperty("candidates").GetArrayLength() == 0, "復旧API：未構成は disabled・候補なし。実際：" + r.Code + " " + r.Body);
        Check((await cg.Get(Route)).Code == 403 && (await h.NewClient().Get(Route)).Code == 401, "復旧API：未構成でも権限（403／401）が先");
        var p = await Post(ca, "/requests", new { name = "x", confirmName = "x", credential = "x" });
        Check(p.Code == 503 && Code(p) == "disabled" && (await Post(ca, "/requests", new { name = "x" })).Code == 400, "復旧API：未構成は503 disabled（入力の形の誤りは先に400）。実際：" + p.Code + " " + p.Body);
    }

    static async Task RunMainAsync()
    {
        var l = await MakeLayout(); var shutdown = new RecordingShutdown(); var state = new RollbackFixedReauthState();
        try
        {
            await using var h = await Harness.StartAsync(o => { o.EventRollbackReauthFailureLimit = 3; }, services: s =>
            {
                s.AddSingleton(l.Backup); s.AddSingleton(l.Product); s.AddSingleton(new RestoreBackupHooks(TreatAsRoot: false)); s.AddSingleton<IServiceRestoreShutdown>(shutdown);
                s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>();
            });
            var admin = await h.SeedUser("sr-admin", "全体 太郎", admin: true); var admin2 = await h.SeedUser("sr-admin2", "全体 次郎", admin: true); var general = await h.SeedUser("sr-general");
            var keyAdmin = await AddKey(h, admin); await AddKey(h, admin2);
            var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var anon = h.NewClient();
            var name = await Backup(l, BackupKind.Manual);

            // ---- 読取：全体管理者だけ。名前・種類・時刻・migrationの一致だけを返す -------------------------------------------------------------------
            var r = await ca.Get(Route); Bodies.Add(r.Body);
            var j = r.Json();
            Check(r.Code == 200 && Keys(j).SequenceEqual(["candidates", "last", "preRestoreCount", "preRestoreLimit", "reservation", "state"]) && j.GetProperty("state").GetString() == "ready" && r.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "復旧API：読取のキーは固定・no-store。実際：" + r.Body);
            var c0 = j.GetProperty("candidates")[0];
            Check(j.GetProperty("candidates").GetArrayLength() == 1 && Keys(c0).SequenceEqual(["at", "kind", "migrations", "name"]) && c0.GetProperty("name").GetString() == name && c0.GetProperty("kind").GetString() == "manual" && c0.GetProperty("migrations").GetString() == "match" &&
                  j.GetProperty("reservation").ValueKind == JsonValueKind.Null && j.GetProperty("last").ValueKind == JsonValueKind.Null && j.GetProperty("preRestoreLimit").GetInt32() == 3, "復旧API：候補は検証済みのコピー（migration一致）。予約・結果は無し");
            Check((await cg.Get(Route)).Code == 403 && (await anon.Get(Route)).Code == 401, "復旧API：一般は403・未認証は401");
            var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/enrollment/{admin.Id}");
            Check((await limited.Get(Route)).Code == 403, "復旧API：限定Cookieだけなら403");
            Check((await ca.Get(Route + "?x=1")).Code == 400, "復旧API：クエリ文字列は400");

            // ---- 権限は入力の検査より先／境界 ------------------------------------------------------------------------------------------------------------
            Check((await Post(cg, "/requests", new { })).Code == 403 && (await Post(cg, "/reauth-options", new { })).Code == 403 && (await Post(cg, "/cancel", new { })).Code == 403, "復旧API：非管理者は入力が不正でも403（項目の検査結果を返さない）");
            Check((await Post(anon, "/cancel", new { })).Code == 401, "復旧API：未認証のPOSTは401");
            Check((await ca.Send(HttpMethod.Post, Route + "/cancel", "{}", csrfHeader: false)).Code == 400, "復旧API：CSRFトークンなしは400");
            Check((await ca.Send(HttpMethod.Post, Route + "/cancel", "{}", origin: "https://evil.example")).Code is 400 or 403, "復旧API：別Originは拒否");
            Check((await Post(ca, "/requests", new { name, confirmName = name })).Code == 400 && (await Post(ca, "/requests", new { name, confirmName = name, credential = "c", extra = 1 })).Code == 400 && (await Post(ca, "/reauth-options", new { name, extra = 1 })).Code == 400, "復旧API：項目の過不足は400");

            // ---- 再認証のoptions：本人の鍵だけ。復元できない名前は発行しない ---------------------------------------------------------------------------
            var bad = await Post(ca, "/reauth-options", new { name = "manual-20200101T000000000-" + new string('0', 32) });
            Check(bad.Code == 409 && Code(bad) == "not-found", "復旧API：存在しないコピーのoptionsは発行しない（409 not-found）。実際：" + bad.Code + " " + bad.Body);
            Check((await Post(ca, "/reauth-options", new { name = "../" + name })).Code == 409, "復旧API：不正な名前は409");
            var issued = await Post(ca, "/reauth-options", new { name });
            var opt = issued.Json().GetProperty("options");
            Check(issued.Code == 200 && Keys(issued.Json()).SequenceEqual(["expiresAt", "options"]) && opt.GetProperty("userVerification").GetString() == "required" &&
                  opt.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).SequenceEqual([keyAdmin]), "復旧API：optionsは本人の鍵だけ・UV必須");

            // ---- 予約：名前の入力一致・再認証 ---------------------------------------------------------------------------------------------------------------
            var wrongName = await Post(ca, "/requests", new { name, confirmName = name + "x", credential = RollbackCred.Assertion(opt.GetRawText(), keyAdmin) });
            Check(wrong(wrongName, 400, "confirm"), "復旧API：バックアップ名の入力が違えば予約しない（400 confirm）。実際：" + wrongName.Code + " " + wrongName.Body);
            var noReauth = await Post(ca, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion("{\"challenge\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}", keyAdmin) });
            Check(wrong(noReauth, 400, "reauthentication") && !File.Exists(Path.Combine(l.Bk, RestoreReservation.FileName)) && shutdown.Scheduled.Count == 0, "復旧API：再認証が通らなければ予約しない・止めない");
            state.NotUserVerified = true;
            var noUv = await Post(ca, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion(opt.GetRawText(), keyAdmin) });
            state.NotUserVerified = false;
            Check(wrong(noUv, 400, "reauthentication"), "復旧API：UVなしの再認証は拒否");
            var other = await Post(cb, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion(opt.GetRawText(), keyAdmin) });
            Check(wrong(other, 400, "reauthentication") && !File.Exists(Path.Combine(l.Bk, RestoreReservation.FileName)), "復旧API：他の管理者のoptionsは使えない（束縛）");

            var before = await RoleChecks.All(h);
            var again = await Post(ca, "/reauth-options", new { name }); var optA = again.Json().GetProperty("options");
            var ok = await Post(ca, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion(optA.GetRawText(), keyAdmin) });
            var jo = ok.Json();
            Check(ok.Code == 200 && Keys(jo).SequenceEqual(["reservation", "state", "stopsInSeconds"]) && jo.GetProperty("state").GetString() == "scheduled" && jo.GetProperty("reservation").GetProperty("name").GetString() == name &&
                  jo.GetProperty("reservation").GetProperty("expiresAt").GetInt64() - jo.GetProperty("reservation").GetProperty("requestedAt").GetInt64() == 900, "復旧API：予約できる（200 scheduled・15分）。実際：" + ok.Code + " " + ok.Body);
            Check(File.Exists(Path.Combine(l.Bk, RestoreReservation.FileName)) && shutdown.Scheduled.Count == 1 && shutdown.Scheduled[0](), "復旧API：予約ファイルができ、止める口が1回呼ばれ、停止直前の確認は「予約あり」");
            var changed = RoleChecks.Changed(before, await RoleChecks.All(h));
            Check(changed.Split(',').Order().SequenceEqual(["Audits", "EmailTickets"]), "復旧API：予約が書くDBの表は Audits と EmailTickets だけ。実際：" + changed);
            Check(await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.Action == "BackupRestoreRequested" && a.ActorId == admin.Id && a.Detail == "サービス全体の復旧を予約（次の起動で適用）")) == 1, "復旧API：予約を監査（BackupRestoreRequested）へ記録");

            // ---- 2件目・取り消し ---------------------------------------------------------------------------------------------------------------------------
            var o2 = await Post(cb, "/reauth-options", new { name }); var optB = o2.Json().GetProperty("options");
            var keyB = WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes("key-of-" + admin2.Id));
            var second = await Post(cb, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion(optB.GetRawText(), keyB) });
            Check(second.Code == 409 && Code(second) == "reserved" && shutdown.Scheduled.Count == 1, "復旧API：予約は1件だけ（2件目は409 reserved）");
            var view = (await ca.Get(Route)).Json();
            Check(view.GetProperty("reservation").GetProperty("name").GetString() == name && view.GetProperty("last").GetProperty("result").GetString() == "requested", "復旧API：読取に予約と「予約した」の記録が出る");
            var cancel = await Post(cb, "/cancel", new { });
            Check(cancel.Code == 200 && cancel.Json().GetProperty("state").GetString() == "cancelled" && !File.Exists(Path.Combine(l.Bk, RestoreReservation.FileName)) && !shutdown.Scheduled[0](), "復旧API：別の全体管理者も取り消せる。停止直前の確認は「予約なし」（止めない）");
            Check((await Post(ca, "/cancel", new { })).Code == 404, "復旧API：予約が無ければ取り消しは404");
            Check(await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.Action == "BackupRestoreCancelled" && a.ActorId == admin2.Id)) == 1, "復旧API：取り消しを監査へ記録");

            // ---- 失敗ロック：再認証の失敗が続くと、以降は発行も予約も止まる ----------------------------------------------------------------------------------
            var sink = await h.SeedUser("sr-lock", "全体 三郎", admin: true); await AddKey(h, sink); var (cs, _) = await h.Login(sink);
            var oo = (await Post(cs, "/reauth-options", new { name })).Json().GetProperty("options");
            var bogus = RollbackCred.Assertion("{\"challenge\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}", "x");
            for (var i = 0; i < 3; i++) await Post(cs, "/requests", new { name, confirmName = name, credential = bogus });
            var locked = await Post(cs, "/requests", new { name, confirmName = name, credential = RollbackCred.Assertion(oo.GetRawText(), WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes("key-of-" + sink.Id))) });
            Check(locked.Code == 429 && Code(locked) == "reauth-locked" && (await Post(cs, "/reauth-options", new { name })).Code == 429, "復旧API：再認証の失敗が続くとロック（429 reauth-locked）");

            // ---- 復元できないコピー：今のイメージで開けない・未検証 ---------------------------------------------------------------------------------------
            var mismatch = await Backup(l, BackupKind.Manual);
            var marker = Path.Combine(l.Bk, mismatch, "verified.json"); File.WriteAllText(marker, File.ReadAllText(marker).Replace("\"migrations\":[", "\"migrations\":[\"0_Other\","));
            var mm = await Post(ca, "/reauth-options", new { name = mismatch });
            Check(mm.Code == 409 && Code(mm) is "checksum-mismatch" or "migration-mismatch" or "invalid-manifest", "復旧API：復元できないコピーは予約へ進めない（409）。実際：" + mm.Code + " " + mm.Body);
            var list = (await ca.Get(Route)).Json().GetProperty("candidates").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToArray();
            Check(list.Contains(name) && list.Contains(mismatch), "復旧API：候補には載る（画面で可否を示す）");

            // ---- 応答にパス・メール・例外本文・秘密を出さない -------------------------------------------------------------------------------------------------
            Check(Bodies.Count > 20 && Bodies.All(b => !b.Contains("/tmp") && !b.Contains(l.Dir) && !b.Contains("@") && !b.Contains("Exception") && !b.Contains("SecurityStamp") && !b.Contains("database.sqlite") && !b.Contains("verified.json") && !b.Contains("sem.sqlite")),
                "復旧API：全応答にパス・内部のファイル名・メール・例外本文が含まれない（" + Bodies.Count + "件）");
        }
        finally { try { Directory.Delete(l.Dir, true); } catch (IOException) { } }

        static bool wrong(Resp r, int code, string c) => r.Code == code && Code(r) == c;
    }
}
