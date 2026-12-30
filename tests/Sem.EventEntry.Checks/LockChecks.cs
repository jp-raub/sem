using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// パート参加の仮申し込み（5分のロック。POST /api/ui/events/{id}/entry-locks・entry-lock-release）の検査。実HTTP経路・合成DB・偽の時計。
/// 取得（期限＝押した時刻＋5分・サーバー時刻の返却）・押した時点の判定（曲数・兼務・人数）・他の人のロック（取得も登録も不可・詳細に「手続き中」）・
/// 期限切れ（取得し直せる・ロックを確認する登録は拒否）・本登録でロックが消える・手放し・入力検査を確かめる。
/// </summary>
static class LockChecks
{
    static string LPath(string e) => $"/api/ui/events/{e}/entry-locks";
    static Task<Resp> Lock(Client c, string e, string phase, params string[] slots) =>
        c.Post(LPath(e), new Dictionary<string, object?> { ["phaseId"] = e + ":" + phase, ["slotIds"] = slots });
    static Task<Resp> Release(Client c, string e) => c.Post($"/api/ui/events/{e}/entry-lock-release", new Dictionary<string, object?>());
    static Task<Resp> RegLocked(Client c, string e, string phase, string[] slots) =>
        c.Post(Path(e), new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["phaseId"] = e + ":" + phase, ["slotIds"] = slots, ["requireLock"] = true });
    static async Task<int> Rows(Harness h, string e) => await h.Db(async d => await d.EventSlotLocks.CountAsync(x => x.EventId == e));
    static JsonElement SlotOf(Resp detail, string slotId) => detail.Json().GetProperty("slots").EnumerateArray().Single(x => x.GetProperty("id").GetString() == slotId);

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        ReleaseChecks.Unlimit(h);
        var ua = await h.SeedUser("lk-a", "合成 アルファ"); var ub = await h.SeedUser("lk-b", "合成 ブラボー");
        const string E = "lk1", EC = "lk-cap";
        await SeedEvent(h, E, active: "c1");
        await SeedEvent(h, EC, capacity: 1, active: "cu");
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub);
        foreach (var x in new[] { a, b }) await x.Csrf();
        string S(string song, string def) => Sl(E, song, def);
        var s1vo = S("s1", "vo"); var s1dr = S("s1", "dr"); var s2dr = S("s2", "dr"); var s3vo = S("s3", "vo");

        // ---- 取得：期限は押した時刻の5分後。サーバーの現在時刻を返す ----
        var r1 = await Lock(a, E, "c1", S("s1", "vo"));
        var j1 = r1.Json();
        Check(r1.Code == 200 && NoStore(r1) && j1.GetProperty("slotIds").GetArrayLength() == 1 && j1.GetProperty("minutes").GetInt32() == EventEntryLocks.Minutes && EventEntryLocks.Minutes == 5, "仮申し込みが成功し、期限は5分（200・no-store）");
        var exp1 = DateTimeOffset.Parse(j1.GetProperty("expiresAt").GetString()!); var now1 = DateTimeOffset.Parse(j1.GetProperty("serverNow").GetString()!);
        Check(exp1 - now1 == TimeSpan.FromMinutes(5), "期限＝サーバー時刻＋5分");
        Check(await Rows(h, E) == 1 && await h.Db(async d => await d.SongParts.AnyAsync(x => x.Id == s1vo && x.AssignedUserId != null)) == false, "ロックの行が1件でき、枠はまだ誰のものにもならない");

        // ---- 他の人：取得も登録もできない。詳細には「手続き中」 ----
        var rb = await Lock(b, E, "c1", S("s1", "vo"));
        Check(rb.Code == 409 && Code(rb) == "slotUnavailable" && rb.Json().GetProperty("results")[0].GetProperty("status").GetString() == "locked", "他の人が手続き中の枠は仮申し込みできない（409 slotUnavailable・locked）");
        var reg = await Reg(b, E, "c1", [S("s1", "vo")]);
        Check(reg.Code == 200 && St(reg).SequenceEqual(["locked"]) && await h.Db(async d => await d.SongParts.AnyAsync(x => x.Id == s1vo && x.AssignedUserId != null)) == false, "他の人が手続き中の枠はロックなしの登録でも locked（登録されない）");
        var detB = await b.Get($"/api/ui/events/{E}"); var detA = await a.Get($"/api/ui/events/{E}");
        Check(SlotOf(detB, S("s1", "vo")).GetProperty("locked").GetBoolean() && detB.Json().GetProperty("entryLock").ValueKind == JsonValueKind.Null, "他の人の詳細：その枠は locked・自分のロックは無し");
        Check(!SlotOf(detA, S("s1", "vo")).GetProperty("locked").GetBoolean() && detA.Json().GetProperty("entryLock").GetProperty("slotIds")[0].GetString() == S("s1", "vo") && detA.Json().GetProperty("entryLock").GetProperty("expiresAt").GetString() == j1.GetProperty("expiresAt").GetString(), "本人の詳細：自分の分は locked にならず、entryLock に枠と期限が入る");
        Check(detA.Json().GetProperty("entryLock").TryGetProperty("serverNow", out _), "entryLock にサーバー時刻が入る（残り時間は期限との差で計算）");
        Check((await Lock(b, E, "c1", S("s2", "vo"))).Code == 200, "別の枠は他の人が仮申し込みできる");

        // ---- 本人の再取得は前のロックを置き換える ----
        Check((await Lock(a, E, "c1", S("s3", "vo"))).Code == 200 && await h.Db(async d => await d.EventSlotLocks.Where(x => x.UserId == ua.Id).Select(x => x.SlotId).ToListAsync()) is [var only] && only == s3vo, "本人が取り直すと、前のロックは手放されて新しい枠だけが残る");
        Check((await Lock(b, E, "c1", S("s1", "vo"))).Code == 200, "手放された枠は他の人が取れる");
        Check((await Release(b, E)).Json().GetProperty("status").GetString() == "released" && (await Release(b, E)).Json().GetProperty("status").GetString() == "none", "手放しは冪等（1回目 released・2回目 none）");

        // ---- 押した時点の判定：曲数・兼務 ----
        var pick = await Lock(a, E, "c1", S("s1", "vo"), S("s2", "vo"), S("s4", "vo"));
        Check(pick.Code == 409 && Code(pick) == "pickLimit", "曲数の上限を超える選択は仮申し込みの時点で拒否（409 pickLimit）");
        var compat = await Lock(a, E, "c1", S("s1", "gt"), S("s1", "dr"));
        Check(compat.Code == 409 && Code(compat) == "compatibility", "兼務できない組み合わせは仮申し込みの時点で拒否（409 compatibility）");
        Check(await h.Db(async d => await d.EventSlotLocks.Where(x => x.UserId == ua.Id).Select(x => x.SlotId).ToListAsync()) is [var kept] && kept == s3vo, "拒否された仮申し込みは何も書かない（前のロックも残る）");
        Check((await Lock(a, E, "c1", S("s1", "vo"), S("s1", "gt"))).Code == 200, "声1つと楽器1つの兼務は仮申し込みできる");

        // ---- 押した時点の判定：参加人数の上限 ----
        var ucap = await h.SeedUser("lk-c", "合成 チャーリー"); var (cc, _) = await h.Login(ucap); await cc.Csrf();
        Check((await Reg(b, EC, "cu", [Sl(EC, "s1", "vo")])).Code == 200, "上限1のイベントで、先に1人が登録");
        var cap = await Lock(cc, EC, "cu", Sl(EC, "s2", "vo"));
        Check(cap.Code == 409 && Code(cap) == "capacity" && await Rows(h, EC) == 0, "人数が上限に達していれば仮申し込みの時点で拒否（409 capacity）");

        // ---- 期限切れ ----
        await Release(a, E);
        Check((await Lock(a, E, "c1", S("s1", "dr"))).Code == 200, "（準備）本人が仮申し込み");
        h.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        var detExpired = await b.Get($"/api/ui/events/{E}");
        Check(!SlotOf(detExpired, S("s1", "dr")).GetProperty("locked").GetBoolean(), "期限が切れた枠は、詳細で locked でなくなる");
        var late = await RegLocked(a, E, "c1", [S("s1", "dr")]);
        Check(late.Code == 409 && Code(late) == "lockExpired" && await h.Db(async d => await d.SongParts.AnyAsync(x => x.Id == s1dr && x.AssignedUserId != null)) == false, "期限切れのロックを確認する登録は拒否（409 lockExpired・登録されない）");
        Check((await Lock(b, E, "c1", S("s1", "dr"))).Code == 200, "期限が切れた枠は他の人が取れる（期限切れの行は消える）");
        Check(await h.Db(async d => await d.EventSlotLocks.CountAsync(x => x.SlotId == s1dr && x.UserId == ua.Id)) == 0, "期限切れの本人の行は残らない");

        // ---- ロックを確認する登録：成功するとロックが消える ----
        Check((await Release(b, E)).Code == 200, "（準備）手放し");
        Check((await Lock(a, E, "c1", S("s2", "dr"))).Code == 200, "（準備）本人が仮申し込み");
        var ok = await RegLocked(a, E, "c1", [S("s2", "dr")]);
        Check(ok.Code == 200 && St(ok).SequenceEqual(["registered"]), "本人の有効なロックがあれば、ロックを確認する登録が成功する");
        Check(await h.Db(async d => await d.EventSlotLocks.CountAsync(x => x.UserId == ua.Id)) == 0, "登録できたらロックは消える");
        var noLock = await RegLocked(b, E, "c1", [S("s5", "vo")]);
        Check(noLock.Code == 409 && Code(noLock) == "lockExpired", "ロックを取らずに、ロックを確認する登録をすると拒否（409 lockExpired）");
        Check((await Reg(b, E, "c1", [S("s5", "vo")])).Code == 200, "ロックを確認しない従来の登録は、そのまま成功する");

        // ---- 入力検査 ----
        Check((await a.Post(LPath(E), new Dictionary<string, object?> { ["phaseId"] = E + ":c1", ["slotIds"] = new[] { S("s1", "vo") }, ["extra"] = 1 })).Code == 400, "余分な項目は400");
        Check((await a.Post(LPath(E), new Dictionary<string, object?> { ["phaseId"] = E + ":c1", ["slotIds"] = Array.Empty<string>() })).Code == 400, "枠が0件は400");
        Check((await a.Post(LPath(E), new Dictionary<string, object?> { ["phaseId"] = E + ":c0", ["slotIds"] = new[] { S("s1", "vo") } })).Code == 409, "受付中でないフェーズの指定は409");
        Check((await a.Post($"/api/ui/events/{E}/entry-lock-release", new Dictionary<string, object?> { ["x"] = 1 })).Code == 400, "手放しの本文は {} だけ（余分な項目は400）");
        Check((await a.Post($"/api/ui/events/none/entry-locks", new Dictionary<string, object?> { ["phaseId"] = "none:c1", ["slotIds"] = new[] { "none:s1-vo" } })).Code == 404, "存在しないイベントは404");
        var anon = h.NewClient(); await anon.Csrf();
        Check((await Lock(anon, E, "c1", S("s1", "vo"))).Code is 401 or 403, "未ログインは拒否");
    }
}
