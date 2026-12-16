using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>検査用の固定結果。発行したchallengeだけを成功にし、本人の鍵のIDだけを allowCredentials に入れる。製品assemblyには置かない（設計 7.1）。</summary>
sealed class RollbackFixedReauthState
{
    public readonly ConcurrentDictionary<string, string> Issued = new();
    public volatile bool NotUserVerified, WrongUser;
}

sealed class RollbackFixedReauth(RollbackFixedReauthState state, ApplicationDbContext db) : IPasskeyReauthentication
{
    public async Task<string> CreateOptionsAsync(ApplicationUser user)
    {
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        state.Issued[challenge] = user.Id;
        var ids = (await db.UserPasskeys.AsNoTracking().Where(p => p.UserId == user.Id).Select(p => p.CredentialId).ToListAsync()).Select(WebEncoders.Base64UrlEncode).ToArray();
        return JsonSerializer.Serialize(new { challenge, rpId = "localhost", userVerification = "required", allowCredentials = ids.Select(i => new { type = "public-key", id = i }) });
    }

    public Task<PasskeyReauthenticationResult> VerifyAsync(string credentialJson)
    {
        using var doc = JsonDocument.Parse(credentialJson);
        var id = doc.RootElement.GetProperty("id").GetString()!;
        if (!state.Issued.TryGetValue(RollbackCred.Challenge(credentialJson), out var userId)) return Task.FromResult(new PasskeyReauthenticationResult(false, null, false, null));
        return Task.FromResult(new PasskeyReauthenticationResult(true, state.WrongUser ? "someone-else" : userId, !state.NotUserVerified, Encoding.UTF8.GetBytes(id)));
    }
}

static class RollbackCred
{
    public static string Assertion(string optionsJson, string id)
    {
        using var o = JsonDocument.Parse(optionsJson);
        var challenge = o.RootElement.GetProperty("challenge").GetString()!;
        var client = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "webauthn.get", challenge, origin = "https://localhost" })));
        return JsonSerializer.Serialize(new { id, rawId = id, type = "public-key", response = new { clientDataJSON = client, authenticatorData = "AA", signature = "AA" } });
    }

    public static string Challenge(string credentialJson)
    {
        using var outer = JsonDocument.Parse(credentialJson);
        var client = WebEncoders.Base64UrlDecode(outer.RootElement.GetProperty("response").GetProperty("clientDataJSON").GetString()!);
        using var inner = JsonDocument.Parse(client);
        return inner.RootElement.GetProperty("challenge").GetString()!;
    }
}

/// <summary>
/// ロールバックの再認証（T57 PR③a：POST /api/ui/events/{id}/rollback-reauth-options と BoundActionReauthentication の消費）の検査。
/// 実HTTP経路・合成データ・一時SQLite・偽の時計・一時ディレクトリだけ（実DB・実鍵・実volumeには触れない）。実行API（…/rollbacks）は③cで、ここでは消費の関数を直接呼ぶ。
/// 標準Identityの暗号検証（署名・UV・他人の鍵）は tests/Sem.Authentication.Checks（BoundActionReauthChecks）で確かめる。
/// </summary>
static class EventRollbackReauthChecks
{
    const string E1 = "rr-e1", E2 = "rr-e2";
    const string Purpose = BoundActionReauthentication.EventRollbackPurpose;
    static readonly string Snap = new('a', 32), Fp = new('b', 64);
    static readonly List<string> Bodies = [];
    static string Route(string id) => $"/api/ui/events/{id}/rollback-reauth-options";
    static string Op() => Guid.NewGuid().ToString();
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();

    static async Task<Resp> Issue(Client c, string id, string? op = null, string? snap = null, string? fp = null)
    {
        var r = await c.Post(Route(id), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["snapshotId"] = snap ?? Snap, ["previewFingerprint"] = fp ?? Fp });
        Bodies.Add(r.Body); return r;
    }

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "再認証の検査イベント", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static async Task<string> AddKey(Harness h, Seed u)
    {
        var credentialId = Encoding.UTF8.GetBytes("key-of-" + u.Id);
        using var scope = h.App.Services.CreateScope();
        var store = (IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
        var info = new UserPasskeyInfo(credentialId, [1, 2, 3], h.Clock.Now, 0, [], true, true, false, [], []) { Name = "鍵1" };
        await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = u.Id }, info, default);
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SaveChangesAsync();
        return WebEncoders.Base64UrlEncode(credentialId);
    }

    static async Task<AccountPasskeySession> SessionOf(Harness h, Seed u, string sessionClaim) =>
        new(u.Id, AuthenticationSession.Hash(sessionClaim), await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.SecurityStamp!).SingleAsync()));

    static async Task<bool> Consume(Harness h, AccountPasskeySession s, string purpose, string binding, string credential)
    {
        using var scope = h.App.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BoundActionReauthentication>().ConsumeAsync(s, purpose, binding, credential, default);
    }

    static async Task<(BoundReauthStatus Status, string? Options, DateTimeOffset Expires)> IssueDirect(Harness h, AccountPasskeySession s, string binding)
    {
        using var scope = h.App.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BoundActionReauthentication>().IssueAsync(s, Purpose, binding, default);
    }

    static Task<List<EmailTicket>> Tickets(Harness h) => h.Db(d => d.EmailTickets.AsNoTracking().Where(t => t.Id.StartsWith("arq:")).ToListAsync());

    public static async Task RunAsync()
    {
        await RunDisabledAsync();
        await RunNoBackupSettingsAsync();
        await RunMainAsync();
        await RunLimitsAsync();
        Check(Bodies.Count > 40 && Bodies.All(b => !b.Contains("@") && !b.Contains("SecurityStamp") && !b.Contains("Exception") && !b.Contains("/tmp") && !b.Contains("someone-else")),
            "全応答にメール・stamp・例外本文・パスが含まれない（" + Bodies.Count + "件）");
    }

    // 既定（EventRollbackExecuteEnabled=false）：入力検査の後に、不明イベントと同じ404。権限・入力検査は先。何も保存しない。
    static async Task RunDisabledAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-rollback-reauth-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var state = new RollbackFixedReauthState();
            await using var h = await Harness.StartAsync(services: s => { s.AddSingleton(new Sem.Hosting.BackupSettings(root)); s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
            var admin = await RoleChecks.Admin(h, "rrd-admin");
            await SeedEvent(h, E1);
            var (ca, _) = await h.Login(admin);
            var disabled = await Issue(ca, E1); var unknown = await Issue(ca, "no-such-event");
            Check(disabled.Code == 404 && unknown.Code == 404 && disabled.Body == unknown.Body, "実行系が無効（既定）の間は、不明イベントと同じ404。実際：" + disabled.Code + " " + disabled.Body);
            var bad = await ca.Post(Route(E1), new { operationId = "x", snapshotId = Snap, previewFingerprint = Fp });
            Check(bad.Code == 400 && Code(bad) == "operationId", "無効の間でも入力検査（400）は先。実際：" + bad.Code);
            Check((await Tickets(h)).Count == 0, "無効の間は何も保存しない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // 有効でも BackupSettings が未登録なら 503 disabled（何も保存しない）。権限は先。
    static async Task RunNoBackupSettingsAsync()
    {
        var state = new RollbackFixedReauthState();
        await using var h = await Harness.StartAsync(o => o.EventRollbackExecuteEnabled = true, services: s => { s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
        var admin = await RoleChecks.Admin(h, "rrn-admin"); var general = await h.SeedUser("rrn-general");
        await SeedEvent(h, E1);
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var r = await Issue(ca, E1);
        Check(r.Code == 503 && Code(r) == "disabled", "BackupSettings が未登録なら503 disabled。実際：" + r.Code + " " + r.Body);
        Check((await Issue(cg, E1)).Code == 404, "未構成でも非管理者は404（権限が先）");
        Check((await Tickets(h)).Count == 0, "未構成では何も保存しない");
    }

    static async Task RunMainAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-rollback-reauth-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var state = new RollbackFixedReauthState();
            await using var h = await Harness.StartAsync(o => o.EventRollbackExecuteEnabled = true,
                services: s => { s.AddSingleton(new Sem.Hosting.BackupSettings(root)); s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
            var admin = await h.SeedUser("rr-admin", "全体 太郎", admin: true); var manager = await h.SeedUser("rr-manager", "担当 花子"); var other = await h.SeedUser("rr-other");
            var general = await h.SeedUser("rr-general");
            var keyAdmin = await AddKey(h, admin); var keyManager = await AddKey(h, manager); var keyOther = await AddKey(h, other);
            await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other);
            var (ca, sa) = await h.Login(admin); var (cm, sm) = await h.Login(manager); var (co, _) = await h.Login(other); var (cg, _) = await h.Login(general);
            var anon = h.NewClient();

            // ---- 200：担当管理者・全体管理者。本人の鍵だけ・UV必須・no-store・キー固定 --------------------------------------------------------------
            var before = await RoleChecks.All(h);
            var op = Op();
            var r = await Issue(cm, E1, op);
            var j = r.Json();
            Check(r.Code == 200 && Keys(j).SequenceEqual(["expiresAt", "options"]) && r.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "担当管理者は200・キー固定・no-store。実際：" + r.Code + " " + r.Body);
            var opt = j.GetProperty("options");
            var allowed = opt.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
            Check(opt.GetProperty("userVerification").GetString() == "required" && allowed.SequenceEqual([keyManager]) && !r.Body.Contains(keyAdmin) && !r.Body.Contains(keyOther),
                "optionsは本人の鍵だけ・UV必須（他人の鍵IDを出さない）");
            Check(DateTimeOffset.Parse(j.GetProperty("expiresAt").GetString()!) == h.Clock.Now.AddMinutes(5), "有効期限は5分");
            var challenge = opt.GetProperty("challenge").GetString()!;
            var tickets = await Tickets(h);
            Check(tickets.Count == 1 && !tickets[0].Used && tickets[0].UserId == manager.Id && tickets[0].Hash.Length == 64 && tickets[0].Expires == h.Clock.Now.AddMinutes(5).ToUnixTimeSeconds(),
                "EmailTickets に arq: の行が1件（未使用・本人・5分・SHA-256の64桁）");
            Check(tickets.All(t => !t.Hash.Contains(challenge) && !t.Id.Contains(challenge)) && !(await h.Db(d => d.EmailTickets.AsNoTracking().AnyAsync(t => t.Hash == challenge))),
                "平文のchallengeは保存されない（ハッシュだけ）");
            var changed = RoleChecks.Changed(before, await RoleChecks.All(h));
            Check(changed == "EmailTickets", "発行が書く表は EmailTickets だけ。実際：" + changed);
            var ra = await Issue(ca, E1); var rb = await Issue(ca, E2);
            Check(ra.Code == 200 && rb.Code == 200, "全体管理者は任意のイベントで200");

            // ---- 認証・権限・入力検査・境界 -------------------------------------------------------------------------------------------------------------
            var denied = await Issue(cg, E1); var unknown = await Issue(cg, "no-such-event");
            Check(denied.Code == 404 && unknown.Code == 404 && denied.Body == unknown.Body && denied.Headers == unknown.Headers, "非管理者・不明イベントは同じ本文・ヘッダーの404");
            var otherEvent = await Issue(co, E1); var managerOther = await Issue(cm, E2);
            Check(otherEvent.Code == 404 && managerOther.Code == 404 && otherEvent.Body == unknown.Body, "他イベントの担当は404（同じ本文）");
            Check((await Issue(anon, E1)).Code == 401, "未認証は401");
            var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/enrollment/{manager.Id}");
            Check((await Issue(limited, E1)).Code == 403, "限定Cookieだけなら403");
            var denyBad = await cg.Post(Route(E1), new { operationId = "x" });
            Check(denyBad.Code == 404, "権限は入力検査より先（非管理者に400を返さない）");
            Check((await cm.Send(HttpMethod.Post, Route(E1) + "?x=1", "{}")).Code == 400, "クエリ文字列は400");
            Check((await cm.Send(HttpMethod.Post, Route(E1), JsonSerializer.Serialize(new { operationId = Op(), snapshotId = Snap, previewFingerprint = Fp }), csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
            Check((await cm.Send(HttpMethod.Post, Route(E1), JsonSerializer.Serialize(new { operationId = Op(), snapshotId = Snap, previewFingerprint = Fp }), origin: "https://evil.example")).Code is 400 or 403, "別Originは拒否");
            Check((await cm.Send(HttpMethod.Post, Route(E1), "x", contentType: "text/plain")).Code is 400 or 415, "Content-Type違いは拒否");
            Check((await cm.Send(HttpMethod.Get, Route(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない");
            var big = await cm.Send(HttpMethod.Post, Route(E1), JsonSerializer.Serialize(new { operationId = Op(), snapshotId = Snap, previewFingerprint = Fp, pad = new string('x', 3000) }));
            Check(big.Code is 400 or 413, "2KiB超は拒否。実際：" + big.Code);

            async Task<Resp> Raw(string body) { var x = await cm.Send(HttpMethod.Post, Route(E1), body); Bodies.Add(x.Body); return x; }
            string Good(string key, string? value) => JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Op(), ["snapshotId"] = Snap, ["previewFingerprint"] = Fp, [key] = value });
            foreach (var (body, code) in new (string, string)[]
            {
                (Good("operationId", "not-a-guid"), "operationId"), (Good("operationId", Guid.Empty.ToString()), "operationId"), (Good("operationId", Op().ToUpperInvariant().Replace("-", "")), "operationId"),
                (Good("snapshotId", new string('A', 32)), "snapshotId"), (Good("snapshotId", new string('a', 31)), "snapshotId"), (Good("snapshotId", new string('g', 32)), "snapshotId"),
                (Good("previewFingerprint", new string('B', 64)), "previewFingerprint"), (Good("previewFingerprint", new string('b', 63)), "previewFingerprint"), (Good("previewFingerprint", new string('b', 65)), "previewFingerprint"),
                (Good("previewFingerprint", null), "previewFingerprint"),
                (JsonSerializer.Serialize(new { operationId = Op(), snapshotId = Snap }), "body"),
                (JsonSerializer.Serialize(new { operationId = Op(), snapshotId = Snap, previewFingerprint = Fp, extra = 1 }), "body"),
                ("{\"operationId\":\"" + Op() + "\",\"snapshotId\":\"" + Snap + "\",\"previewFingerprint\":\"" + Fp + "\",\"snapshotId\":\"" + Snap + "\"}", "body"),
                ("[]", "body"), ("{}", "body"),
            })
            {
                var x = await Raw(body);
                Check(x.Code == 400 && Code(x) == code, "入力検査：" + code + " → " + x.Code + " " + x.Body);
            }
            Check((await Tickets(h)).Count == 3, "拒否された要求は何も保存しない（発行済みの3件のまま）");
            Check(h.Logs.Text.Contains(challenge) == false, "ログにchallengeが出ない");

            // ---- 消費（実行API③cが呼ぶ関数を直接呼ぶ）。FixedReauth（発行したchallengeだけが成功）+ 実際のDB行 ------------------------------------------
            var sessM = await SessionOf(h, manager, sm);
            var binding = EventSnapshotService.RollbackBinding(E1, Snap, Fp, op);
            var good = RollbackCred.Assertion(opt.GetRawText(), keyManager);

            // 束縛違い（別イベント・snapshotId・指紋・operationId）、別の用途、別の操作者（別セッション・別利用者）は拒否。拒否は行を消費しない（正しい要求はまだ通る）。
            Check(!await Consume(h, sessM, Purpose, EventSnapshotService.RollbackBinding(E2, Snap, Fp, op), good), "別イベントへの流用は拒否");
            Check(!await Consume(h, sessM, Purpose, EventSnapshotService.RollbackBinding(E1, new string('c', 32), Fp, op), good), "別のsnapshotIdへの流用は拒否");
            Check(!await Consume(h, sessM, Purpose, EventSnapshotService.RollbackBinding(E1, Snap, new string('d', 64), op), good), "別のpreviewFingerprintへの流用は拒否");
            Check(!await Consume(h, sessM, Purpose, EventSnapshotService.RollbackBinding(E1, Snap, Fp, Op()), good), "別のoperationIdへの流用は拒否");
            Check(!await Consume(h, sessM with { SessionHash = AuthenticationSession.Hash("another-session") }, Purpose, binding, good), "別セッション（盗まれたassertion）は拒否");
            Check(!await Consume(h, sessM with { UserId = admin.Id }, Purpose, binding, good), "別の操作者は拒否");
            await Assert.ThrowsAsync<ArgumentException>(() => Consume(h, sessM, "mail-settings-reauth", binding, good), "未知の用途は ArgumentException");
            Check(!await Consume(h, sessM, Purpose, binding, "{not json"), "壊れた入力は拒否");
            Check(!await Consume(h, sessM, Purpose, binding, RollbackCred.Assertion(JsonSerializer.Serialize(new { challenge = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }), keyManager)), "発行していないchallengeは拒否");
            Check((await Tickets(h)).Count(t => t.Used) == 0, "拒否は発行済みの行を消費しない");

            // UVなし・他人の鍵は拒否（行は消費される＝使い切り）。成功は1回だけ。
            state.NotUserVerified = true;
            Check(!await Consume(h, sessM, Purpose, binding, good), "UVなしは拒否");
            state.NotUserVerified = false;
            Check(!await Consume(h, sessM, Purpose, binding, good), "UVなしで失敗した行は使い切り（同じ credential は再利用できない）");

            var (st2, opt2, _) = await IssueDirect(h, sessM, binding);
            var good2 = RollbackCred.Assertion(opt2!, keyManager);
            state.WrongUser = true;
            Check(!await Consume(h, sessM, Purpose, binding, good2), "他人の鍵（検証結果のUserIdが操作者と違う）は拒否");
            state.WrongUser = false;

            var (_, opt3, _) = await IssueDirect(h, sessM, binding);
            var good3 = RollbackCred.Assertion(opt3!, keyManager);
            Check(await Consume(h, sessM, Purpose, binding, good3), "正しいoptions・credentialで成功");
            Check(!await Consume(h, sessM, Purpose, binding, good3), "同じcredentialの再送（二度目）は拒否");
            Check((await Tickets(h)).Count(t => t.Used) == 1, "消費した行は Used=1（使用済みの古い行は次の発行で掃除される）");

            // 期限切れ：5分を過ぎたら拒否（偽の時計）。
            var (_, opt4, _) = await IssueDirect(h, sessM, binding);
            var good4 = RollbackCred.Assertion(opt4!, keyManager);
            h.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            Check(!await Consume(h, sessM, Purpose, binding, good4), "期限切れは拒否");

            // 並行消費：同じcredentialの同時8要求で成功は1つだけ。
            var (_, opt5, _) = await IssueDirect(h, sessM, binding);
            var good5 = RollbackCred.Assertion(opt5!, keyManager);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Consume(h, sessM, Purpose, binding, good5))));
            Check(results.Count(x => x) == 1, "並行消費で成功は1件だけ。実際：" + results.Count(x => x));

            // 発行時の確認：stamp変更・無効化・メール未確認の操作者には発行しない。
            var (stBad, _, _) = await IssueDirect(h, sessM with { Stamp = "stale" }, binding);
            Check(stBad == BoundReauthStatus.Rejected, "stampが違う操作者には発行しない");
            await Assert.ThrowsAsync<ArgumentException>(async () =>
            {
                using var scope = h.App.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BoundActionReauthentication>().IssueAsync(sessM, "other", binding, default);
            }, "未知の用途の発行は ArgumentException");

            // 発行後に担当を外された（トランザクション内の再確認）：書き込まず Rejected。
            var before2 = await Tickets(h);
            using (var scope = h.App.Services.CreateScope())
            {
                var rejected = await scope.ServiceProvider.GetRequiredService<BoundActionReauthentication>().IssueAsync(sessM, Purpose, binding, default, _ => Task.FromResult(false));
                Check(rejected.Status == BoundReauthStatus.Rejected && rejected.OptionsJson is null, "トランザクション内の権限確認が外れたら Rejected");
            }
            Check((await Tickets(h)).Count == before2.Count, "Rejected では何も保存しない");

            // 保存されるのはハッシュだけ：全行の Hash に、発行したどの challenge も含まれない。
            var allTickets = await h.Db(d => d.EmailTickets.AsNoTracking().ToListAsync());
            Check(state.Issued.Keys.All(c => allTickets.All(t => !t.Hash.Contains(c, StringComparison.Ordinal) && !t.Id.Contains(c, StringComparison.Ordinal))), "どの行にも平文challengeは保存されない");
            Check(!h.Logs.Text.Contains(good3) && state.Issued.Keys.All(c => !h.Logs.Text.Contains(c)), "ログにcredential・challengeが出ない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // 流量：ユーザー別の窓、未使用の上限、失敗ロック（設計 3.7）。
    static async Task RunLimitsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-rollback-reauth-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var state = new RollbackFixedReauthState();
            await using var h = await Harness.StartAsync(o => { o.EventRollbackExecuteEnabled = true; o.EventRollbackReauthUserPermitLimit = 3; },
                services: s => { s.AddSingleton(new Sem.Hosting.BackupSettings(root)); s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
            var admin = await h.SeedUser("rrl-admin", admin: true); var admin2 = await h.SeedUser("rrl-admin2", admin: true);
            await AddKey(h, admin); await AddKey(h, admin2);
            await SeedEvent(h, E1);
            var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2);

            // ユーザー別の窓（3回／窓）。別の利用者は影響しない。窓が過ぎれば戻る。
            Check((await Issue(ca, E1)).Code == 200 && (await Issue(ca, E1)).Code == 200 && (await Issue(ca, E1)).Code == 200, "窓の中の3回は200");
            var limited = await Issue(ca, E1);
            Check(limited.Code == 429 && Code(limited) == "", "窓の上限を超えると429");
            Check((await Issue(cb, E1)).Code == 200, "別の利用者の窓は別");
            h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));

            // 未使用の上限（5件）：6件目は429（コードなし）。期限切れ・使用済みは発行時に掃除される。
            Check((await Issue(ca, E1)).Code == 200 && (await Issue(ca, E1)).Code == 200, "未使用が5件になるまで200（既に3件ある）");
            var sixth = await Issue(ca, E1);
            Check(sixth.Code == 429 && Code(sixth) == "", "未使用が上限（5件）なら429。実際：" + sixth.Code + " " + sixth.Body);
            h.Clock.Advance(TimeSpan.FromMinutes(5));
            Check((await Issue(ca, E1)).Code == 200, "期限切れの行が掃除され、また発行できる");

            // 失敗ロック：5回で 429 reauth-locked（optionsも）。他の利用者は影響しない。15分後に解除。
            var gate = h.App.Services.GetRequiredService<EventRollbackReauthLock>();
            var t0 = h.Clock.Now;
            for (var i = 0; i < 4; i++) gate.RecordFailure(admin.Id, h.Clock.Now);
            Check(!gate.IsLocked(admin.Id, h.Clock.Now), "4回の失敗ではロックしない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await Issue(ca, E1)).Code == 200, "ロック前は発行できる");
            gate.RecordFailure(admin.Id, h.Clock.Now);
            Check(gate.IsLocked(admin.Id, h.Clock.Now), "5回目の失敗でロック");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var locked = await Issue(ca, E1);
            Check(locked.Code == 429 && Code(locked) == "reauth-locked" && !locked.Body.Contains("15") && !locked.Body.Contains("5回"), "ロック中は429 reauth-locked（残り回数・解除時刻を出さない）。実際：" + locked.Body);
            Check((await Issue(cb, E1)).Code == 200 && !gate.IsLocked(admin2.Id, h.Clock.Now), "別の利用者はロックされない");
            h.Clock.Advance(TimeSpan.FromMinutes(15));
            Check(!gate.IsLocked(admin.Id, h.Clock.Now) && (await Issue(ca, E1)).Code == 200, "15分後にロックが解除される");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

static class Assert
{
    public static async Task ThrowsAsync<T>(Func<Task> body, string label) where T : Exception
    {
        try { await body(); }
        catch (T) { Checks.Count++; return; }
        throw new Exception("検査失敗: " + label);
    }
}
