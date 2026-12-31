#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者の割当API（GET .../admins/editor・POST .../admins・POST .../admins/candidates。WP14 PR①）の検査。実HTTP経路・合成DB・偽の時計。</summary>
static class AdminAssignChecks
{
    const string Sentinel = "SENTINEL-ADMIN-ASSIGN-7d2e";
    static readonly string Zero = new('0', 64);

    static string Path(string id) => $"/api/ui/events/{id}/admins";
    static string EditorPath(string id) => $"/api/ui/events/{id}/admins/editor";
    static string CandPath(string id) => $"/api/ui/events/{id}/admins/candidates";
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

    static async Task<string> AdminFp(Harness h, string eventId) => await h.Db(async d =>
        JsonSerializer.Serialize(await d.EventAdmins.AsNoTracking().Where(a => a.EventId == eventId).OrderBy(a => a.UserId).Select(a => new { a.UserId, a.GrantedAt }).ToListAsync()));
    static async Task<string[]> AdminIds(Harness h, string eventId) => await h.Db(async d => (await d.EventAdmins.AsNoTracking().Where(a => a.EventId == eventId).Select(a => a.UserId).ToListAsync()).Order(StringComparer.Ordinal).ToArray());
    // 担当管理者の保存が触れてはならない行（概要・版・フェーズ・設問）の指紋。
    static async Task<string> Other(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[]
        {
            e.Title, e.ScheduledDate, e.Location, e.Description, e.RowVersion, e.PhaseKind, e.ManualPhaseOverride,
            e.Phases.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.IsActive }),
            await d.EventQuestions.AsNoTracking().Where(q => q.EventId == id).OrderBy(q => q.Id).Select(q => new { q.Id, q.Text, q.DeletedAt }).ToListAsync()
        });
    });

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の担当 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static Dictionary<string, object?> Req(string version, IEnumerable<string> userIds, string? op = null) => new()
    {
        ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = version, ["userIds"] = userIds.ToArray()
    };

    static async Task<JsonElement> Ed(Client c, string id)
    {
        var r = await c.Get(EditorPath(id));
        if (r.Code != 200) throw new Exception("検査失敗: 担当管理者の編集用読取 " + r.Code + " " + r.Body);
        return r.Json();
    }
    static string Ver(JsonElement ed) => ed.GetProperty("adminVersion").GetString()!;
    static string[] Ids(JsonElement ed) => ed.GetProperty("admins").EnumerateArray().Select(a => a.GetProperty("userId").GetString()!).Order(StringComparer.Ordinal).ToArray();
    static string[] Sorted(params string[] ids) => ids.Order(StringComparer.Ordinal).ToArray();
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
    static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("a-admin", admin: true);
        var manager = await h.SeedUser("a-manager");
        var other = await h.SeedUser("a-other");
        var general = await h.SeedUser("a-general");
        var ca = await h.SeedUser("a-ca", "検査 アルファ");
        var cb = await h.SeedUser("a-cb", "検査 ブラボー");
        var cc = await h.SeedUser("a-cc", "検査 チャーリー");
        var cd = await h.SeedUser("a-cd", "検査 デルタ");
        var disabled = await h.SeedUser("a-disabled", "検査 停止中"); var unconfirmed = await h.SeedUser("a-unconfirmed", "検査 未確認");
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == disabled.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unconfirmed.Id)).EmailConfirmed = false;
            await d.SaveChangesAsync();
        });
        const string E1 = "a-e1", E2 = "a-e2";
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other);
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        await a.Csrf(); await m.Csrf(); // 同時要求の前にCSRFトークンを取っておく（同時の取得で互いのCookieを上書きしない）
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var fp0 = await AdminFp(h, E1);
        Check((await anon.Post(Path(E1), Req(Zero, []))).Code == 401 && (await anon.Get(EditorPath(E1))).Code == 401 && (await anon.Post(CandPath(E1), new { query = "検査" })).Code == 401, "未認証の保存・編集用読取・候補検索は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path(E1), Req(Zero, []))).Code == 403 && (await limited.Get(EditorPath(E1))).Code == 403 && (await limited.Post(CandPath(E1), new { query = "検査" })).Code == 403, "限定Cookie(" + kind + ")は保存・読取・候補検索とも403");
        }
        var rvSeed = await h.SeedUser("a-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath(E1))).Code == 200, "（前提）通常セッションの全体管理者は読める");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path(E1), Req(Zero, []))).Code == 401 && (await rv.Get(EditorPath(E1))).Code == 401 && (await rv.Post(CandPath(E1), new { query = "検査" })).Code == 401, "失効後は保存・読取・候補検索とも401");
        var stampSeed = await h.SeedUser("a-stamp", admin: true); var (sk, _) = await h.Login(stampSeed);
        Check((await sk.Get(EditorPath(E1))).Code == 200, "（前提）Stampが一致する間は読める");
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == stampSeed.Id)).SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
        Check((await sk.Post(Path(E1), Req(Zero, []))).Code == 401 && (await sk.Get(EditorPath(E1))).Code == 401 && (await sk.Post(CandPath(E1), new { query = "検査" })).Code == 401, "SecurityStamp不一致は401");
        var suspended = await h.SeedUser("a-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath(E1))).Code == 200, "（前提）担当管理者は読める");
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == suspended.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Post(Path(E1), Req(Zero, []))).Code == 401 && (await sc.Get(EditorPath(E1))).Code == 401 && (await sc.Post(CandPath(E1), new { query = "検査" })).Code == 401, "停止中の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        var bad = Req("x", []); bad["userIds"] = "x";
        var notFound = new[]
        {
            await o.Post(Path(E1), Req(Zero, [])), await g.Post(Path(E1), Req(Zero, [])), await m.Post(Path("missing-event"), Req(Zero, [])), await o.Post(Path(E1), bad), await g.Post(Path(E1), new { }),
            await o.Get(EditorPath(E1)), await g.Get(EditorPath(E1)), await m.Get(EditorPath("missing-event")),
            await o.Post(CandPath(E1), new { query = "検査" }), await g.Post(CandPath(E1), new { query = "x" }), await m.Post(CandPath("missing-event"), new { query = "検査" })
        };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1 && notFound.Select(r => r.Headers).Distinct().Count() == 1, "他イベントの管理者・一般利用者・不明IDは同じ404（本文・ヘッダーとも同一）。検査結果の400も返さない");
        Check(Diff(before, await Counts(h)) == "" && fp0 == await AdminFp(h, E1), "拒否された要求では何も書かない");

        // ---- 編集用読取 ------------------------------------------------------------------------------------
        var ed = await Ed(m, E1);
        Check(Keys(ed).SequenceEqual(["adminVersion", "admins", "canManage"]) && ed.GetProperty("canManage").GetBoolean(), "編集用読取の項目（adminVersion・admins・canManage）");
        var first = ed.GetProperty("admins").EnumerateArray().Single();
        Check(Keys(first).SequenceEqual(["displayName", "self", "userId"]) && first.GetProperty("userId").GetString() == manager.Id && first.GetProperty("self").GetBoolean(), "担当管理者の項目は userId・displayName・self だけ（メールなし）");
        Check(Ver(ed).Length == 64 && Ver(ed) == Sha(manager.Id + "|2026-01-01T00:00:00.000Z"), "adminVersionは UserId|GrantedAt のSHA-256 hex64");
        var edAdmin = await Ed(a, E1);
        Check(Ver(edAdmin) == Ver(ed) && !edAdmin.GetProperty("admins").EnumerateArray().Single().GetProperty("self").GetBoolean() && edAdmin.GetProperty("canManage").GetBoolean(), "全体管理者も読め、selfは本人だけ");
        Check(!(await m.Get(EditorPath(E1))).Body.Contains("example.invalid") && !(await m.Get(EditorPath(E1))).Body.Contains("@"), "編集用読取にメールを出さない");
        Check((await m.Get(EditorPath(E1))).Headers.Contains("no-store") && (await m.Get(EditorPath(E1) + "?x=1")).Code == 400 && (await m.Send(HttpMethod.Get, EditorPath(E1), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取はno-store・クエリ・本文は400");
        Check((await m.Send(HttpMethod.Post, EditorPath(E1), "{}")).Code is 404 or 405, "編集用読取へのPOSTは通らない");

        // ---- 追加 ----------------------------------------------------------------------------------------
        var v0 = Ver(ed); var c0 = await Counts(h); var other0 = await Other(h, E1);
        var op1 = Guid.NewGuid().ToString();
        var add = await m.Post(Path(E1), Req(v0, [manager.Id, ca.Id], op1));
        Check(add.Code == 200, "追加は200 " + add.Body);
        var aj = add.Json();
        Check(Keys(aj).SequenceEqual(["adminVersion", "admins", "canManage"]) && Ids(aj).SequenceEqual(Sorted(manager.Id, ca.Id)) && Ver(aj) != v0 && Ver(aj) == Ver(await Ed(m, E1)), "追加後の応答は編集用読取と同じ形・同じ内容");
        Check(Diff(c0, await Counts(h)) == "Audits:+1,EventAdmins:+1" && other0 == await Other(h, E1), "増えた表は Audits・EventAdmins だけ。概要・版・フェーズ・設問は不変");
        await h.Db(async d =>
        {
            var row = await d.EventAdmins.AsNoTracking().SingleAsync(x => x.EventId == E1 && x.UserId == ca.Id);
            Check(row.GrantedAt == "2026-10-26T00:00:00.000Z", "GrantedAtは偽の時計の時刻");
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("eva:")).ToListAsync();
            Check(audits.Count == 1 && audits[0].Action == "EventAdminGranted" && audits[0].EntityId == E1 + "/" + ca.Id && audits[0].ActorId == manager.Id && audits[0].At == h.Clock.Now.ToUnixTimeSeconds(), "監査 EventAdminGranted（EntityId＝イベントID/利用者ID・操作者・時刻）");
            Check(audits[0].Detail == "追加：検査 アルファ", "Detail は「追加：表示名」だけ（メール・利用者IDなし）：" + audits[0].Detail);
            Check(AuditState.Parse(audits[0].BeforeState)?.Any(k => k.Value == "なし") == true && AuditState.Parse(audits[0].AfterState)?.Any(k => k.Value == "あり") == true, "担当管理者の追加の監査に操作前（なし）・操作後（あり）の状態データが残る");
            Check(audits[0].Id.StartsWith("eva:") && audits[0].Id.Length <= 80 && audits[0].EntityId.Length <= 128 + 1 + 36, "Audit.Idは80字以内・EntityIdは複合形式の長さ内");
        });
        var c1 = await Counts(h);
        var detailsBeforeResend = await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("eva:")).OrderBy(x => x.Id).ToListAsync()).Select(x => x.Id + "|" + x.Detail).ToList());
        var resend = await m.Post(Path(E1), Req(v0, [manager.Id, ca.Id], op1));
        Check((await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("eva:")).OrderBy(x => x.Id).ToListAsync()).Select(x => x.Id + "|" + x.Detail).ToList())).SequenceEqual(detailsBeforeResend), "冪等再送で Detail は増えず書き換わらない");
        Check(resend.Code == 200 && Ids(resend.Json()).SequenceEqual(Sorted(manager.Id, ca.Id)) && Diff(c1, await Counts(h)) == "", "同じoperationId・同じ内容の再送は200で増えない");
        var resendReorder = await m.Post(Path(E1), Req(v0, [ca.Id, manager.Id], op1));
        Check(resendReorder.Code == 200 && Diff(c1, await Counts(h)) == "", "並びだけ違う再送も同じ要求として200");
        var opConflict = await m.Post(Path(E1), Req(v0, [manager.Id, cb.Id], op1));
        Check(opConflict.Code == 409 && Code(opConflict) == "operationId" && Diff(c1, await Counts(h)) == "" && Ids(await Ed(m, E1)).SequenceEqual(Sorted(manager.Id, ca.Id)), "同じoperationIdで内容違いは409 operationId");
        var stale = await m.Post(Path(E1), Req(v0, [manager.Id, cb.Id]));
        Check(stale.Code == 409 && Code(stale) == "adminVersion" && stale.Json().GetProperty("currentVersion").GetString() == Ver(aj) && Diff(c1, await Counts(h)) == "", "古い版は409 adminVersion（currentVersion付き）");
        var v1 = Ver(aj);
        var noop = await m.Post(Path(E1), Req(v1, [ca.Id, manager.Id]));
        Check(noop.Code == 200 && Ver(noop.Json()) == v1 && Diff(c1, await Counts(h)) == "", "変更が無い保存は200で、版も監査も書かない");

        // ---- 検証（400。何も書かない） ---------------------------------------------------------------------------
        var cv = await Counts(h); var fpv = await AdminFp(h, E1);
        async Task Bad400(string label, string code, object body)
        {
            var r = await m.Post(Path(E1), body);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"{label} は400 {code}");
        }
        Dictionary<string, object?> With(string key, object? value) { var r = Req(v1, [manager.Id]); r[key] = value; return r; }
        await Bad400("本文が配列", "body", new[] { 1 });
        await Bad400("項目の欠落", "body", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = v1 });
        await Bad400("余分な項目", "body", With("extra", 1));
        await Bad400("operationIdが型違い", "operationId", With("operationId", 1));
        await Bad400("operationIdがUUIDでない", "operationId", With("operationId", "not-a-uuid"));
        await Bad400("operationIdが空のUUID", "operationId", With("operationId", Guid.Empty.ToString()));
        await Bad400("expectedVersionが短い", "expectedVersion", With("expectedVersion", "abc"));
        await Bad400("expectedVersionが大文字", "expectedVersion", With("expectedVersion", new string('A', 64)));
        await Bad400("expectedVersionがnull", "expectedVersion", With("expectedVersion", null));
        await Bad400("userIdsが配列でない", "userIds", With("userIds", "x"));
        await Bad400("userIdsにnull", "userIds", With("userIds", new object?[] { null }));
        await Bad400("userIdsに数値", "userIds", With("userIds", new object[] { 1 }));
        await Bad400("userIdsに空文字", "userIds", With("userIds", new[] { "" }));
        await Bad400("userIdsが長すぎる", "userIds", With("userIds", new[] { new string('x', 129) }));
        await Bad400("userIdsに制御文字", "userIds", With("userIds", new[] { "a\nb" + Sentinel }));
        await Bad400("userIdsに重複", "userIds", With("userIds", new[] { ca.Id, ca.Id }));
        await Bad400("userIdsが21件", "count", With("userIds", Enumerable.Range(0, 21).Select(i => Guid.NewGuid().ToString()).ToArray()));
        Check((await m.Send(HttpMethod.Post, Path(E1), "{\"operationId\":")).Code == 400, "壊れたJSONは400");
        Check(Diff(cv, await Counts(h)) == "" && fpv == await AdminFp(h, E1), "400では何も書かない");

        // ---- 追加できない利用者（停止・未確認・不明）。理由は区別しない。全体を適用しない --------------------------------------------
        var inel = new[] { await m.Post(Path(E1), Req(v1, [manager.Id, ca.Id, disabled.Id])), await m.Post(Path(E1), Req(v1, [manager.Id, ca.Id, unconfirmed.Id])), await m.Post(Path(E1), Req(v1, [manager.Id, ca.Id, Guid.NewGuid().ToString()])),
            await m.Post(Path(E1), Req(v1, [manager.Id, cb.Id, disabled.Id])) };
        Check(inel.All(r => r.Code == 400 && Code(r) == "userId") && inel.Select(r => r.Body).Distinct().Count() == 1, "停止中・未確認・不明の利用者の追加は同じ400 userId（理由を区別しない）");
        Check(Diff(cv, await Counts(h)) == "" && fpv == await AdminFp(h, E1), "追加できない利用者を含む保存は、他の追加も含め何も書かない");

        // ---- 解除は状態を問わない（停止中・未確認でも外せる） -----------------------------------------------------------------
        await h.Db(async d => { d.EventAdmins.AddRange(new EventAdmin { EventId = E1, UserId = disabled.Id, GrantedAt = "2026-01-02T00:00:00.000Z" }, new EventAdmin { EventId = E1, UserId = unconfirmed.Id, GrantedAt = "2026-01-02T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var edX = await Ed(m, E1);
        Check(Ids(edX).Length == 4, "（前提）停止中・未確認の担当も一覧に出る");
        var revokeAll = await m.Post(Path(E1), Req(Ver(edX), [manager.Id, ca.Id]));
        Check(revokeAll.Code == 200 && Ids(revokeAll.Json()).SequenceEqual(Sorted(manager.Id, ca.Id)), "停止中・未確認の担当も解除できる");
        await h.Db(async d =>
        {
            var revoked = await d.Audits.AsNoTracking().Where(x => x.Action == "EventAdminRevoked").ToListAsync();
            Check(revoked.Count == 2 && revoked.All(x => x.Id.StartsWith("eva:") && x.ActorId == manager.Id) && revoked.Select(x => x.EntityId).Order().SequenceEqual(new[] { E1 + "/" + disabled.Id, E1 + "/" + unconfirmed.Id }.Order()), "監査 EventAdminRevoked（EntityId＝イベントID/利用者ID）");
            Check(revoked.Select(x => x.Detail).Order().SequenceEqual(new[] { "解除：検査 停止中", "解除：検査 未確認" }.Order()), "解除の Detail は「解除：表示名」（停止中・未確認も）");
            var all = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("eva:")).OrderBy(x => x.Id).ToListAsync();
            Check(all.Count == 3 && all.Count(x => x.Id.Contains('#')) == 1 && all.Max(x => x.Id.Length) <= 80, "1回の保存で複数行は #n 付き・80字以内");
        });

        // ---- 複数の同時追加・全置換 -------------------------------------------------------------------------------
        var edM = await Ed(m, E1);
        var multi = await m.Post(Path(E1), Req(Ver(edM), [manager.Id, cb.Id, cc.Id]));
        Check(multi.Code == 200 && Ids(multi.Json()).SequenceEqual(Sorted(manager.Id, cb.Id, cc.Id)), "全置換：追加と解除を同時に反映");
        Check((await h.Db(d => d.Audits.AsNoTracking().CountAsync(x => x.Id.StartsWith("eva:") && x.Action == "EventAdminGranted"))) == 3 && other0 == await Other(h, E1), "概要・フェーズ・設問は最後まで不変");

        // ---- 同時保存（複数ラウンド）：同じ版から同時に出した要求は1件だけ成功 ----------------------------------------------------
        for (var round = 0; round < 3; round++)
        {
            var edNow = await Ed(m, E1); var vr = Ver(edNow); var cr = await Counts(h); var currentIds = Ids(edNow);
            var pool = new[] { ca, cd, cb, cc };
            var target = pool.First(p => !currentIds.Contains(p.Id));
            var reqs = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? m : a).Post(Path(E1), Req(vr, [.. currentIds, target.Id])));
            var results = await Task.WhenAll(reqs);
            // 同じ内容の同時要求は、操作番号が別でも最初の1件だけが書き、後続は版の競合になる（二重追加・主キー衝突の500にならない）。
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5, $"同時保存（{round + 1}回目）は成功1件・競合5件（最後の保存が黙って勝たない）。実際：" + string.Join(",", results.Select(r => r.Code)));
            Check(Diff(cr, await Counts(h)) == "Audits:+1,EventAdmins:+1", "同時保存の増分は成功した1件分だけ");
            Check(Ver(results.Single(r => r.Code == 200).Json()) == Ver(await Ed(m, E1)), "成功応答は保存後の状態");
            // 次のラウンドのため、プールの最初の人を外して戻す。
            var backEd = await Ed(m, E1);
            var restored = await m.Post(Path(E1), Req(Ver(backEd), [manager.Id, cb.Id, cc.Id]));
            Check(restored.Code == 200, "（後始末）元の担当へ戻す");
        }

        // ---- 途中失敗の巻き戻し（トリガー注入）。先に書いた削除も全体を巻き戻す -----------------------------------------------
        var rbEd = await Ed(m, E1); var rbVer = Ver(rbEd);
        object RbBody() => Req(rbVer, [manager.Id, cb.Id, cd.Id]); // cc を外して cd を足す
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "a_fail_audit"), ("EventAdmins", "INSERT", "a_fail_ins"), ("EventAdmins", "DELETE", "a_fail_del") })
        {
            var rb = await Counts(h); var fp = await AdminFp(h, E1); var other1 = await Other(h, E1);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await m.Post(Path(E1), RbBody());
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && fp == await AdminFp(h, E1) && other1 == await Other(h, E1), $"{table}の{kind}の失敗は500で担当・監査とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        var okAfterFail = await m.Post(Path(E1), RbBody());
        Check(okAfterFail.Code == 200 && Ids(okAfterFail.Json()).SequenceEqual(Sorted(manager.Id, cb.Id, cd.Id)), "失敗は記録を残さず、同じ版から保存し直せる");

        // ---- 自己解除・0人 ---------------------------------------------------------------------------------
        var selfEd = await Ed(m, E1);
        var selfRevoke = await m.Post(Path(E1), Req(Ver(selfEd), [cb.Id]));
        Check(selfRevoke.Code == 200 && Ids(selfRevoke.Json()).SequenceEqual(Sorted(cb.Id)) && !selfRevoke.Json().GetProperty("canManage").GetBoolean(), "自己解除は許可され、応答の canManage は false");
        Check(Keys(selfRevoke.Json()).SequenceEqual(["adminVersion", "admins", "canManage"]), "自己解除後の応答も同じ形（canManage付き）");
        var selfDetails = await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Action == "EventAdminRevoked" && (x.EntityId == E1 + "/" + manager.Id || x.EntityId == E1 + "/" + cc.Id)).OrderByDescending(x => x.At).ToListAsync()).Select(x => x.EntityId + "|" + x.Detail).ToList());
        Check(selfDetails.Contains(E1 + "/" + manager.Id + "|解除：合成 a-manager（自己解除）") && selfDetails.Contains(E1 + "/" + cc.Id + "|解除：検査 チャーリー"), "自己解除は「（自己解除）」を添え、他者の解除には添えない：" + string.Join(",", selfDetails));
        var gone = new[] { await m.Get(EditorPath(E1)), await m.Post(Path(E1), Req(Zero, [])), await m.Post(CandPath(E1), new { query = "検査" }), await m.Get($"/api/ui/events/{E1}/questions/editor"), await m.Get($"/api/ui/events/{E1}/overview/editor") };
        Check(gone.All(r => r.Code == 404), "自己解除後は同じイベントの担当管理者API・設問・概要の管理APIも404");
        var zero = await a.Post(Path(E1), Req(Ver(await Ed(a, E1)), []));
        Check(zero.Code == 200 && zero.Json().GetProperty("admins").GetArrayLength() == 0 && zero.Json().GetProperty("canManage").GetBoolean() && Ver(zero.Json()) == Sha(""), "0人は許可され、全体管理者は引き続き管理できる（canManage true・空の版）");
        Check(await AdminIds(h, E1) is { Length: 0 } && (await a.Get(EditorPath(E1))).Code == 200 && (await m.Get(EditorPath(E1))).Code == 404, "0人の後も全体管理者だけが読める");
        var regrant = await a.Post(Path(E1), Req(Ver(zero.Json()), [manager.Id]));
        Check(regrant.Code == 200 && regrant.Json().GetProperty("admins").EnumerateArray().Single().GetProperty("self").GetBoolean() == false && (await m.Get(EditorPath(E1))).Code == 200, "全体管理者が担当を戻せる（selfは操作者基準）");

        // ---- 候補検索 --------------------------------------------------------------------------------------
        const string E3 = "a-e3"; await SeedEvent(h, E3, manager);
        var wildA = await h.SeedUser("a-wild1", "wild-pct%x"); var wildB = await h.SeedUser("a-wild2", "wild-pctyx"); var wildC = await h.SeedUser("a-wild3", "wild_under"); var wildD = await h.SeedUser("a-wild4", "wildXunder");
        var back1 = await h.SeedUser("a-bs", "back\\slash"); var back2 = await h.SeedUser("a-bs2", "backXslash");
        var bulk = new List<Seed>(); foreach (var suffix in "abcdefghijkl") bulk.Add(await h.SeedUser("a-bulk" + suffix, "bulkname-" + suffix));
        var mail = await h.SeedUser("a-mailtarget", "メール一致の人");
        var other3 = await h.SeedUser("a-sameadmin", "bulkname-already");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E3, UserId = other3.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (m3, _) = await h.Login(manager);
        string[] Cand(Resp r) => r.Json().GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("userId").GetString()!).ToArray();
        var cnt = await Counts(h); var adm3 = await AdminFp(h, E3);

        var byName = await m3.Post(CandPath(E3), new { query = "アルファ" });
        Check(byName.Code == 200 && Cand(byName).SequenceEqual([ca.Id]) && Keys(byName.Json()).SequenceEqual(["candidates"]), "表示名の部分一致で候補が出る");
        Check(Keys(byName.Json().GetProperty("candidates")[0]).SequenceEqual(["displayName", "userId"]), "候補の項目は userId・displayName だけ");
        var upper = await m3.Post(CandPath(E3), new { query = "BULKNAME-A" });
        Check(upper.Code == 200 && Cand(upper).SequenceEqual([bulk[0].Id]), "ASCIIの大文字小文字は区別しない");
        var trimmed = await m3.Post(CandPath(E3), new { query = "   アルファ   " });
        Check(Cand(trimmed).SequenceEqual([ca.Id]), "前後の空白はtrimして検索");

        var email = $"event-admin-a-mailtarget@example.invalid";
        var partialMail = await m3.Post(CandPath(E3), new { query = "a-mailtarget" });
        var partialMail2 = await m3.Post(CandPath(E3), new { query = "event-admin-a-mailtarg" });
        var exactMail = await m3.Post(CandPath(E3), new { query = email });
        var exactMailUpper = await m3.Post(CandPath(E3), new { query = "  " + email.ToUpperInvariant() + " " });
        Check(partialMail.Code == 200 && Cand(partialMail).Length == 0 && Cand(partialMail2).Length == 0 && partialMail.Body == "{\"candidates\":[]}", "メールの部分一致では0件（200 {candidates:[]}）");
        Check(Cand(exactMail).SequenceEqual([mail.Id]) && Cand(exactMailUpper).SequenceEqual([mail.Id]), "正規化後のメール完全一致は1件");
        Check(Keys(exactMail.Json()).SequenceEqual(Keys(byName.Json())) && Keys(exactMail.Json().GetProperty("candidates")[0]).SequenceEqual(["displayName", "userId"]) && exactMail.Json().GetProperty("candidates")[0].GetProperty("displayName").GetString() == "メール一致の人", "メール一致でも応答の形は同じ（メールで見つかったと区別できない）");
        Check(!new[] { byName, upper, trimmed, partialMail, partialMail2, exactMail, exactMailUpper }.Any(r => r.Body.Contains("example.invalid") || r.Body.Contains("@") || r.Body.Contains("event-admin-")), "候補の応答にメールを出さない");

        var pct = await m3.Post(CandPath(E3), new { query = "pct%x" });
        var us = await m3.Post(CandPath(E3), new { query = "pct_x" });
        var under = await m3.Post(CandPath(E3), new { query = "wild_under" });
        var back = await m3.Post(CandPath(E3), new { query = "back\\slash" });
        var allPct = await m3.Post(CandPath(E3), new { query = "%%" });
        Check(Cand(pct).SequenceEqual([wildA.Id]) && Cand(us).Length == 0 && Cand(under).SequenceEqual([wildC.Id]) && Cand(back).SequenceEqual([back1.Id]) && Cand(allPct).Length == 0, "LIKEのワイルドカード（% _）と \\ はエスケープされ、文字として一致する");

        var many = await m3.Post(CandPath(E3), new { query = "bulkname-" });
        Check(Cand(many).Length == 10 && Cand(many).All(id => bulk.Any(b => b.Id == id)) && !Cand(many).Contains(other3.Id), "最大10件。既に担当の人は候補に出ない");
        var alreadyOnly = await m3.Post(CandPath(E3), new { query = "bulkname-already" });
        Check(alreadyOnly.Code == 200 && Cand(alreadyOnly).Length == 0, "既に担当の人だけに一致しても0件");
        var disabledCand = await m3.Post(CandPath(E3), new { query = "検査 停止中" });
        var unconfCand = await m3.Post(CandPath(E3), new { query = "検査 未確認" });
        var disabledMail = await m3.Post(CandPath(E3), new { query = "event-admin-a-disabled@example.invalid" });
        Check(Cand(disabledCand).Length == 0 && Cand(unconfCand).Length == 0 && Cand(disabledMail).Length == 0, "停止中・未確認の利用者は表示名でもメールでも候補に出ない");
        Check(Cand(await a.Post(CandPath(E3), new { query = "アルファ" })).SequenceEqual([ca.Id]), "全体管理者も候補検索できる");

        async Task BadQuery(string label, object body)
        {
            var r = await m3.Post(CandPath(E3), body);
            Check(r.Code == 400 && Code(r) is "query" or "body" && !r.Body.Contains(Sentinel), $"候補検索：{label} は400");
        }
        await BadQuery("1文字", new { query = "a" });
        await BadQuery("空白だけ", new { query = "    " });
        await BadQuery("51字", new { query = new string('a', 51) });
        await BadQuery("改行を含む", new { query = "ab\ncd" + Sentinel });
        await BadQuery("タブを含む", new { query = "ab\tcd" });
        await BadQuery("数値", new { query = 12 });
        await BadQuery("nullの値", new Dictionary<string, object?> { ["query"] = null });
        await BadQuery("余分な項目", new { query = "ab", extra = 1 });
        await BadQuery("項目なし", new { });
        Check((await m3.Send(HttpMethod.Post, CandPath(E3) + "?query=ab", "{\"query\":\"ab\"}")).Code == 400, "候補検索：クエリ文字列は400");
        Check((await m3.Post(CandPath(E3), new { query = new string('あ', 50) })).Code == 200 && (await m3.Post(CandPath(E3), new { query = "ab" })).Code == 200, "候補検索：2字・50字は許可");
        Check(Diff(cnt, await Counts(h)) == "" && adm3 == await AdminFp(h, E3), "候補検索は何も書かない");
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("event-admin-a-mailtarget"), "ログへメール・入力値を出さない");
        Check((await m3.Send(HttpMethod.Post, CandPath(E3), "{\"query\":\"ab\"}", csrfHeader: false)).Code == 400 && (await m3.Send(HttpMethod.Post, CandPath(E3), "{\"query\":\"ab\"}", origin: "https://evil.invalid")).Code == 403
              && (await m3.Send(HttpMethod.Post, CandPath(E3), "{\"query\":\"ab\"}", contentType: "text/plain")).Code == 415 && (await m3.Get(CandPath(E3))).Code == 405, "候補検索もCSRF・Origin・Content-Type・methodの境界を通る");
        Check((await m3.Http.PostAsync(CandPath(E3), null)).Headers.CacheControl?.NoStore == true, "候補検索の応答（拒否も）はno-store");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------
        var cbnd = await Counts(h); var fpb = await AdminFp(h, E1);
        var vb = Ver(await Ed(m, E1));
        string Json() => JsonSerializer.Serialize(Req(vb, [manager.Id, cc.Id]));
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventAdminAssignEndpoints.BodyLimit + 1))).Code == 413, "本文上限（8KiB）超は413");
        Check((await m.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code == 405 && (await m.Send(HttpMethod.Put, Path(E1), Json())).Code == 405, "POST以外は405");
        Check(Diff(cbnd, await Counts(h)) == "" && fpb == await AdminFp(h, E1), "境界で拒否された要求は何も書かない");
        Check((await m.Http.PostAsync(Path(E1), null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // ---- 冪等prefixの非衝突・監査の内容 ---------------------------------------------------------------------
        var qEd = await m.Get($"/api/ui/events/{E1}/questions/editor");
        var qSave = await m.Post($"/api/ui/events/{E1}/questions", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = qEd.Json().GetProperty("questionVersion").GetString(), ["deleted"] = Array.Empty<string>(),
            ["questions"] = new[] { new Dictionary<string, object?> { ["id"] = null, ["text"] = "prefix確認", ["type"] = "YesNo", ["required"] = false, ["disabled"] = false, ["public"] = false, ["publicText"] = false } }
        });
        Check(qSave.Code == 200, "（前提）設問保存（別prefix）が成功 " + qSave.Body);
        // ---- N04第3段階：長大な表示名・表示名なし・Detailに出してはならない値 ------------------------------------------------------
        {
            var longUser = await h.SeedUser("a-long", new string('あ', 100)); var blankUser = await h.SeedUser("a-blank");
            await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == blankUser.Id)).DisplayName = "  "; await d.SaveChangesAsync(); });
            var edN = await Ed(a, E1);
            var addNames = await a.Post(Path(E1), Req(Ver(edN), [.. Ids(edN), longUser.Id, blankUser.Id]));
            Check(addNames.Code == 200, "（前提）長大な表示名・表示名なしの利用者を追加 " + addNames.Body);
            var nameDetails = await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.EntityId == E1 + "/" + longUser.Id || x.EntityId == E1 + "/" + blankUser.Id).ToListAsync()).Select(x => x.Detail).ToList());
            Check(nameDetails.Count == 2 && nameDetails.Contains("追加：" + new string('あ', 40) + "…") && nameDetails.Contains("追加：（表示名なし）"), "表示名は40字で切り詰め、空は「（表示名なし）」：" + string.Join(",", nameDetails));
            var apiAudit = await a.Get($"/api/ui/events/{E1}/audit");
            var apiDetails = apiAudit.Json().GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("detail").GetString()).ToList();
            Check(apiAudit.Code == 200 && apiDetails.Contains("追加：検査 アルファ") && apiDetails.Contains("追加：（表示名なし）") && !apiAudit.Body.Contains("example.invalid"), "GET .../audit が detail（追加・解除）を返す（メールなし）");
            var detailAll = await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("eva:")).ToListAsync()).Select(x => x.Detail ?? "").ToList());
            var emails = await h.Db(d => d.Users.AsNoTracking().Select(u => u.Email!).ToListAsync());
            var userIds = await h.Db(d => d.Users.AsNoTracking().Select(u => u.Id).ToListAsync());
            Check(detailAll.All(t => t.Length is >= 1 and <= 1000) && detailAll.All(t => !emails.Any(t.Contains) && !userIds.Any(t.Contains) && !t.Contains('@')), "Detail に メール・利用者ID・内部IDが出ない（全行1〜1000字）");
        }
        await h.Db(async d =>
        {
            var audits = await d.Audits.AsNoTracking().ToListAsync();
            var eva = audits.Where(x => x.Id.StartsWith("eva:")).ToList();
            Check(eva.Count > 0 && eva.All(x => x.Action is "EventAdminGranted" or "EventAdminRevoked") && audits.Where(x => !x.Id.StartsWith("eva:")).All(x => !x.Action.StartsWith("EventAdmin")), "eva: の監査は EventAdminGranted／Revoked だけで、他のprefixの監査と混ざらない");
            Check(audits.Where(x => x.Id.StartsWith("evq:")).Any() && !audits.Where(x => x.Id.StartsWith("evq:")).Any(x => x.Id.StartsWith("eva:")), "設問の evq: と eva: は衝突しない");
            Check(audits.Where(x => x.Id.StartsWith("eva:")).All(x => { var cols = JsonSerializer.Serialize(new { x.Id, x.ActorId, x.Action, x.EntityId, x.At }); return !cols.Contains("example.invalid") && !cols.Contains("検査") && !cols.Contains("合成"); }), "Detail以外の列へメール・表示名を書かない");
        });
        foreach (var needle in new[] { "example.invalid", "検査 アルファ", Sentinel }) Check(!h.Logs.Text.Contains(needle), "ログへメール・表示名・入力値を出さない");
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.AdminAssignUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("al-limit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path("lim-e"), Req(v, [mgr.Id]))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath("lim-e"))).Code == 200 && (await c.Post(CandPath("lim-e"), new { query = "検査" })).Code == 200, "保存の制限は編集用読取・候補検索を巻き込まない");
            var mgr2 = await limited.SeedUser("al-limit2"); await SeedEvent(limited, "lim-e2", mgr2);
            var (c2, _) = await limited.Login(mgr2);
            Check((await c2.Post(Path("lim-e2"), Req(Ver(await Ed(c2, "lim-e2")), [mgr2.Id]))).Code == 200, "ユーザー別の制限は他の利用者へ及ばない");
        }
        await using (var limited = await Harness.StartAsync(o => o.AdminCandidateUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("al-cand"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(CandPath("lim-e"), new { query = "検査" })).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "候補検索のユーザー別の流量制限（4回目から429）");
            var v = Ver(await Ed(c, "lim-e"));
            Check((await c.Post(Path("lim-e"), Req(v, [mgr.Id]))).Code == 200, "候補検索の制限は保存を巻き込まない");
            var mgr2 = await limited.SeedUser("al-cand2"); await SeedEvent(limited, "lim-e2", mgr2);
            var (c2, _) = await limited.Login(mgr2);
            Check((await c2.Post(CandPath("lim-e2"), new { query = "検査" })).Code == 200, "候補検索の制限は他の利用者へ及ばない");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("al-ip"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(CandPath("lim-e"), new { query = "検査" })).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の候補検索の流量制限（3回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("al-ip2"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("lim-e"), Req(v, [mgr.Id]))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
