#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>演奏登録API（POST /api/ui/events/{id}/registration。WP15 PR①）の検査。実HTTP経路・合成DB・偽の時計。同時実行は ConcurrencyChecks.cs、流量・本文上限は EntryLimitChecks.cs。</summary>
static class EntryChecks
{
    internal const string Sentinel = "SENTINEL-ENTRY-5c1e";

    internal static string Path(string id) => $"/api/ui/events/{id}/registration";
    internal static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    internal static string Sl(string e, string song, string def) => e + ":" + song + "-" + def;
    internal static string[] St(Resp r) => r.Json().GetProperty("results").EnumerateArray().Select(x => x.GetProperty("status").GetString()!).ToArray();
    internal static string J(params string[] s) => string.Join(",", s);
    internal static bool NoStore(Resp r) => r.Headers.Contains("Cache-Control:no-store");

    /// <summary>
    /// 合成イベント。フェーズ：hidden／view／c1（2曲）／c1b（2曲）／p1（1曲）／cu（無制限）／c0（0＝受付なし）。有効フェーズは active（手動指定）。
    /// 定義：vo（Sing）・gt／dr（Play）・dx（削除済み）。曲 s1..sN は各々 slotDefs の枠を持つ。sx は削除済みの曲（枠 gt あり）。s1 には削除済み定義 dx の枠もある。
    /// </summary>
    internal static async Task SeedEvent(Harness h, string id, int? capacity = null, string active = "cu", int songs = 5, string[]? slotDefs = null, params Seed[] admins)
    {
        slotDefs ??= ["vo", "gt", "dr"];
        await h.Db(async d =>
        {
            EventPhase Ph(string n, string kind, int max, int sort) => new() { Id = id + ":" + n, EventId = id, Kind = kind, Name = n, MaxPicks = max, IsActive = n == active, SortOrder = sort };
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = "合成の登録 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
                ScheduledDate = "2026-12-01T10:00:00.000Z", PhaseKind = "Hidden", ManualPhaseOverride = true, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 7,
                DefaultPrepSeconds = 600, RoundStarts = false, Capacity = capacity,
                Phases = [Ph("hidden", "Hidden", 0, 0), Ph("view", "View", 0, 1), Ph("c1", "Custom", 2, 2), Ph("c1b", "Custom", 2, 3), Ph("p1", "Custom", 1, 4), Ph("cu", "Custom", -1, 5), Ph("c0", "Custom", 0, 6)],
                Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
            });
            await d.SaveChangesAsync();
            EventPartDefinition Def(string n, string name, string cat, int sort, bool deleted = false) =>
                new() { Id = id + ":" + n, EventId = id, Name = name, NormalizedName = name.ToUpperInvariant(), Category = cat, SortOrder = sort, DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };
            d.EventPartDefinitions.AddRange(Def("vo", "ボーカル", "Sing", 0), Def("gt", "ギター", "Play", 1), Def("dr", "ドラム", "Play", 2), Def("dx", "削除済み", "Play", 3, true));
            await d.SaveChangesAsync();
            for (var i = 1; i <= songs; i++) d.Songs.Add(new Song { Id = id + ":s" + i, EventId = id, Title = "合成の曲" + i, Artist = "合成の歌手", PerformanceSeconds = 270, SortOrder = i });
            d.Songs.Add(new Song { Id = id + ":sx", EventId = id, Title = "削除済みの曲", Artist = "", PerformanceSeconds = 100, SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            for (var i = 1; i <= songs; i++) d.TimeParts.Add(new TimePart { Id = id + ":p" + i, EventId = id, Kind = "Song", SongId = id + ":s" + i, SortOrder = i });
            d.TimeParts.Add(new TimePart { Id = id + ":px", EventId = id, Kind = "Song", SongId = id + ":sx", SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            for (var i = 1; i <= songs; i++)
                foreach (var def in slotDefs) d.SongParts.Add(new SongPart { Id = Sl(id, "s" + i, def), EventId = id, SongId = id + ":s" + i, PartDefinitionId = id + ":" + def });
            d.SongParts.Add(new SongPart { Id = Sl(id, "sx", "gt"), EventId = id, SongId = id + ":sx", PartDefinitionId = id + ":gt" });
            d.SongParts.Add(new SongPart { Id = Sl(id, "s1", "dx"), EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":dx" });
            await d.SaveChangesAsync();
        });
    }

    /// <summary>有効フェーズを切り替える（有効は1件だけの一意索引があるため、先に全て無効にする）。</summary>
    internal static async Task Activate(Harness h, string e, string phase) => await h.Db(async d =>
    {
        await d.Phases.Where(p => p.EventId == e && p.IsActive).ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, false));
        await d.Phases.Where(p => p.EventId == e && p.Id == e + ":" + phase).ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, true));
    });

    /// <summary>登録に関わる行を全て元（未登録）へ戻す。</summary>
    internal static async Task Reset(Harness h) => await h.Db(async d =>
    {
        await d.SongParts.Where(x => x.AssignedUserId != null).ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, (string?)null).SetProperty(x => x.PhaseId, (string?)null).SetProperty(x => x.RowVersion, 0L));
        await d.BusinessNotifications.ExecuteDeleteAsync();
        await d.RegistrationMailItems.ExecuteDeleteAsync();
        await d.RegistrationOperations.ExecuteDeleteAsync();
        await d.Audits.ExecuteDeleteAsync();
        await d.EventSpectators.ExecuteDeleteAsync();
        await d.EventParticipantStates.ExecuteDeleteAsync();
    });

    internal static Task<Resp> Reg(Client c, string e, string phase, string[] slots, string? op = null) =>
        c.Post(Path(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = e + ":" + phase, ["slotIds"] = slots });

    internal static Task<Resp> Raw(Client c, string e, string json) => c.Send(HttpMethod.Post, Path(e), json);
    static string RawBody(string phaseJson, string slotsJson, string? op = null) => $"{{\"operationId\":\"{op ?? Guid.NewGuid().ToString()}\",\"phaseId\":{phaseJson},\"slotIds\":{slotsJson}}}";

    /// <summary>登録に関わる全行の指紋（書込みが無いことの検査）。</summary>
    internal static async Task<string> State(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.SongParts.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId, x.RowVersion }).ToListAsync(),
        await d.RegistrationOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventSpectators.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.EventParticipantStates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync() // 登録メールの行も全列（Id・Kind・Status・Attempts・payload）が変わらないこと
    }));

    /// <summary>登録が触れてはならない行（概要・フェーズ・曲・定義・タイムパート・ユーザー）の指紋。</summary>
    static async Task<string> Other(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.SessionEvents.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.Title, x.RowVersion, x.Capacity, x.ScheduledDate }).ToListAsync(),
        await d.Phases.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Songs.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventPartDefinitions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.TimeParts.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Users.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.SecurityStamp, x.Enabled }).ToListAsync()
    }));

    static async Task<(string? User, string? Phase, long Version)> Own(Harness h, string slot) => await h.Db(async d =>
    {
        var s = await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot);
        return (s.AssignedUserId, s.PhaseId, s.RowVersion);
    });

    public static async Task RunAsync(Harness h)
    {
        var pa = await h.SeedUser("pa", "合成 アルファ");
        var pb = await h.SeedUser("pb", "合成 ブラボー");
        var pc = await h.SeedUser("pc", "合成 チャーリー");
        var padmin = await h.SeedUser("padmin", "合成 全体管理者", admin: true);
        var pmgr = await h.SeedUser("pmgr", "合成 担当管理者");
        const string E1 = "en1", E2 = "en2", EH = "en-h", E3 = "en3", E4 = "en4";
        await SeedEvent(h, E1, admins: pmgr);
        await SeedEvent(h, E2);
        await SeedEvent(h, EH, active: "hidden", admins: pmgr);
        var anon = h.NewClient();
        var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb); var (c, _) = await h.Login(pc); var (adm, _) = await h.Login(padmin); var (mgr, _) = await h.Login(pmgr);
        foreach (var x in new[] { a, b, c, adm, mgr }) await x.Csrf();

        // ---- 認証・権限（入力検査より先） ---------------------------------------------------------------------------
        var s0 = await State(h);
        var anonR = await Reg(anon, E1, "cu", [Sl(E1, "s1", "gt")]);
        Check(anonR.Code == 401 && NoStore(anonR), "未認証は401・no-store");
        Check((await Raw(anon, E1, "{}")).Code == 401 && (await Raw(anon, "nonexistent", "{}")).Code == 401, "未認証は入力検査・存在確認より先に401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{pa.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            var lr = await Reg(limited, E1, "cu", [Sl(E1, "s1", "gt")]);
            Check(lr.Code == 403 && NoStore(lr) && (await Raw(limited, E1, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("pdis"); var unc = await h.SeedUser("punc"); var stamp = await h.SeedUser("pstamp"); var rev = await h.SeedUser("prev");
        var (cd, _) = await h.Login(dis); var (cu, _) = await h.Login(unc); var (cs, _) = await h.Login(stamp); var (cr, rvSession) = await h.Login(rev);
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unc.Id)).EmailConfirmed = false;
            (await d.Users.SingleAsync(u => u.Id == stamp.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rev.Id, RevokedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        foreach (var (cl, label) in new[] { (cd, "停止中"), (cu, "メール未確認"), (cs, "SecurityStamp不一致"), (cr, "失効セッション") })
            Check((await Reg(cl, E1, "cu", [Sl(E1, "s1", "gt")])).Code == 401, label + "は401");
        var unknown = await Reg(a, "nonexistent", "cu", [Sl(E1, "s1", "gt")]);
        var hidden = await Reg(a, EH, "hidden", [Sl(EH, "s1", "gt")]);
        var hiddenBadBody = await Raw(a, EH, "{}"); var unknownBadBody = await Raw(a, "nonexistent", "{}");
        Check(unknown.Code == 404 && hidden.Code == 404 && unknown.Body == hidden.Body && unknown.Headers == hidden.Headers && NoStore(unknown), "不明なイベントとHidden非管理者は同じ本文・ヘッダーの404");
        Check(hiddenBadBody.Code == 404 && unknownBadBody.Code == 404 && hiddenBadBody.Body == unknown.Body, "権限・存在の確認は入力検査（400）より先に404");
        var hidAdm = await Reg(adm, EH, "hidden", [Sl(EH, "s1", "gt")]);
        var hidMgr = await Reg(mgr, EH, "hidden", [Sl(EH, "s1", "gt")]);
        Check(hidAdm.Code == 409 && Code(hidAdm) == "phaseClosed" && hidMgr.Code == 409 && Code(hidMgr) == "phaseClosed", "全体管理者はHiddenでも404にならない（受付なしの409）");
        Check(s0 == await State(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査 -----------------------------------------------------------------------------------------
        var okOp = Guid.NewGuid().ToString();
        Check((await a.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない（登録APIはPOSTだけ）");
        Check((await a.Send(HttpMethod.Post, Path(E1) + "?x=1", RawBody("\"x\"", "[\"a\"]"))).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, Path(E1), RawBody("\"x\"", "[\"a\"]"), origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, Path(E1), RawBody("\"x\"", "[\"a\"]"), csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await a.Send(HttpMethod.Post, Path(E1), RawBody("\"x\"", "[\"a\"]"), contentType: "text/plain")).Code == 415, "application/json以外は415");
        Check((await Raw(a, E1, "not json")).Code == 400 && Code(await Raw(a, E1, "not json")) == "body", "JSONでない本文は400 body");
        string In(string raw) { var r = Raw(a, E1, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        Check(In("[]") == "400:body" && In("{}") == "400:body" && In("null") == "400:body", "オブジェクト以外・空は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\",\"phaseId\":\"x\",\"slotIds\":[\"a\"],\"extra\":1}}") == "400:body", "余分な項目は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\",\"slotIds\":[\"a\"]}}") == "400:body", "欠落項目は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\",\"operationId\":\"{okOp}\",\"phaseId\":\"x\",\"slotIds\":[\"a\"]}}") == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null" })
            Check(In($"{{\"operationId\":{opv},\"phaseId\":\"x\",\"slotIds\":[\"a\"]}}") == "400:operationId", "operationId不正は400 operationId " + opv[..Math.Min(6, opv.Length)]);
        foreach (var ph in new[] { "\"\"", "\"" + new string('p', 129) + "\"", "\"a\\u0001b\"", "\"a\\nb\"", "5", "\"\\ud800\"", "null" })
            Check(In(RawBody(ph, "[\"a\"]")) == "400:phaseId", "phaseId不正は400 phaseId " + ph[..Math.Min(8, ph.Length)]);
        Check(In(RawBody("\"x\"", "[]")) == "400:count" && In(RawBody("\"x\"", "[" + string.Join(",", Enumerable.Range(0, 101).Select(i => "\"a" + i + "\"")) + "]")) == "400:count", "slotIdsが0件・101件は400 count");
        foreach (var sl in new[] { "\"x\"", "[1]", "[\"a\",\"a\"]", "[\"\"]", "[\"a\\nb\"]", "[\"a\\u0000b\"]", "[\"\\ud800\"]", "[\"\\udc00x\"]", "[null]", "[\"" + new string('s', 129) + "\"]" })
            Check(In(RawBody("\"x\"", sl)) == "400:slotIds", "slotIds不正は400 slotIds " + sl[..Math.Min(10, sl.Length)]);
        Check(s0 == await State(h), "入力エラーでは何も書かない");
        var maxIds = string.Join(",", Enumerable.Range(0, 100).Select(i => "\"" + Sentinel + "-" + i + "\""));
        var hundred = await Raw(a, E1, RawBody("\"" + E1 + ":cu\"", "[" + maxIds + "]"));
        Check(hundred.Code == 200 && St(hundred).Length == 100 && St(hundred).All(x => x == "unavailable") && hundred.Json().GetProperty("registered").GetInt32() == 0 && s0 == await State(h), "100件（上限）は受け付け、存在しない枠は全てunavailable・何も書かない");

        // ---- フェーズ -----------------------------------------------------------------------------------------------
        await Activate(h, E1, "view");
        var viewR = await Reg(a, E1, "view", [Sl(E1, "s1", "gt")]);
        Check(viewR.Code == 409 && Code(viewR) == "phaseClosed" && NoStore(viewR), "有効フェーズがViewなら409 phaseClosed");
        var staleR = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt")]);
        Check(staleR.Code == 409 && Code(staleR) == "phaseChanged" && staleR.Json().GetProperty("currentPhaseId").GetString() == E1 + ":view", "画面のフェーズと違えば409 phaseChanged（currentPhaseId付き）");
        Check(Code(await Reg(a, E1, "no-such-phase", [Sl(E1, "s1", "gt")])) == "phaseChanged", "存在しないフェーズIDも phaseChanged");
        await Activate(h, E1, "c0");
        var c0R = await Reg(a, E1, "c0", [Sl(E1, "s1", "gt")]);
        Check(c0R.Code == 409 && Code(c0R) == "phaseClosed", "MaxPicks=0のフェーズは409 phaseClosed");
        Check(s0 == await State(h), "フェーズエラーでは何も書かない");
        await Activate(h, E1, "cu");
        var unl = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), Sl(E1, "s2", "gt"), Sl(E1, "s3", "gt"), Sl(E1, "s4", "gt"), Sl(E1, "s5", "gt")]);
        Check(unl.Code == 200 && unl.Json().GetProperty("ownPhaseSongs").GetInt32() == 5 && unl.Json().GetProperty("maxPicks").GetInt32() == -1 && unl.Json().GetProperty("registered").GetInt32() == 5, "MaxPicks=-1は無制限（5曲を登録）");
        await Reset(h);

        // ---- 曲数（MaxPicks）・フェーズごとの独立 -------------------------------------------------------------------------
        await Activate(h, E1, "c1");
        var r1 = await Reg(a, E1, "c1", [Sl(E1, "s1", "vo"), Sl(E1, "s1", "gt")]);
        Check(r1.Code == 200 && J(St(r1)) == "registered,registered" && r1.Json().GetProperty("registered").GetInt32() == 2 && r1.Json().GetProperty("ownPhaseSongs").GetInt32() == 1 &&
              r1.Json().GetProperty("maxPicks").GetInt32() == 2 && !r1.Json().GetProperty("spectatorConverted").GetBoolean() && NoStore(r1), "同じ曲の2枠（声＋楽器）は1曲として数える");
        var own1 = await Own(h, Sl(E1, "s1", "vo"));
        Check(own1 == (pa.Id, E1 + ":c1", 1L) && (await Own(h, Sl(E1, "s1", "gt"))) == (pa.Id, E1 + ":c1", 1L) && (await Own(h, Sl(E1, "s1", "dr"))).User is null, "枠に本人・フェーズ・版+1が入り、他の枠は未登録のまま");
        var before = await State(h);
        var over = await Reg(a, E1, "c1", [Sl(E1, "s2", "gt"), Sl(E1, "s3", "gt"), Sl(E1, "s4", "gt")]);
        Check(over.Code == 409 && Code(over) == "pickLimit" && over.Json().GetProperty("maxPicks").GetInt32() == 2 && over.Json().GetProperty("currentSongs").GetInt32() == 1 && over.Json().GetProperty("requestedSongs").GetInt32() == 3, "保存済み1曲＋3曲で超過は409 pickLimit（maxPicks・currentSongs・requestedSongs）");
        Check(before == await State(h), "曲数超過は全件拒否で、SongParts・操作記録・監査・観覧・参加状態の行内容が不変");
        var r3 = await Reg(a, E1, "c1", [Sl(E1, "s2", "gt")]);
        Check(r3.Code == 200 && r3.Json().GetProperty("ownPhaseSongs").GetInt32() == 2, "上限ちょうど（2曲）は登録できる");
        before = await State(h);
        var r4 = await Reg(a, E1, "c1", [Sl(E1, "s3", "gt")]);
        Check(r4.Code == 409 && Code(r4) == "pickLimit" && r4.Json().GetProperty("currentSongs").GetInt32() == 2 && r4.Json().GetProperty("requestedSongs").GetInt32() == 1 && before == await State(h), "上限に達したあとの新しい曲は409 pickLimit");
        var r5 = await Reg(a, E1, "c1", [Sl(E1, "s2", "vo")]);
        Check(r5.Code == 200 && J(St(r5)) == "registered" && r5.Json().GetProperty("ownPhaseSongs").GetInt32() == 2, "保存済みの曲への兼務追加は曲数を増やさない");
        before = await State(h);
        var r6 = await Reg(a, E1, "c1", [Sl(E1, "s1", "gt"), Sl(E1, "s1", "vo")]);
        Check(r6.Code == 200 && J(St(r6)) == "already,already" && r6.Json().GetProperty("registered").GetInt32() == 0 && before == await State(h), "既に本人の枠はalready（書込みなし）");
        var rb = await Reg(b, E1, "c1", [Sl(E1, "s3", "gt"), Sl(E1, "s4", "gt")]);
        Check(rb.Code == 200 && rb.Json().GetProperty("ownPhaseSongs").GetInt32() == 2, "曲数は利用者ごとに数える");
        await Activate(h, E1, "c1b");
        var rn = await Reg(a, E1, "c1b", [Sl(E1, "s5", "gt"), Sl(E1, "s4", "vo")]);
        Check(rn.Code == 200 && J(St(rn)) == "registered,registered" && rn.Json().GetProperty("ownPhaseSongs").GetInt32() == 2 && (await Own(h, Sl(E1, "s5", "gt"))).Phase == E1 + ":c1b", "別フェーズでは曲数が独立している（前のフェーズの2曲を数えない）");
        before = await State(h);
        var cross = await Reg(a, E1, "c1b", [Sl(E1, "s1", "dr")]);
        Check(cross.Code == 409 && Code(cross) == "compatibility" && J(cross.Json().GetProperty("songIds").EnumerateArray().Select(x => x.GetString()!).ToArray()) == E1 + ":s1" && before == await State(h), "兼務は全フェーズの既存枠と合わせて判定する（別フェーズの2枠＋1枠は409 compatibility）");
        var diffPhase = await Reg(a, E1, "c1b", [Sl(E1, "s2", "dr")]);
        Check(diffPhase.Code == 409 && Code(diffPhase) == "compatibility", "既存の声＋楽器にもう1枠は兼務違反");
        await Reset(h);

        // ---- 兼務 --------------------------------------------------------------------------------------------------
        await Activate(h, E1, "cu");
        before = await State(h);
        var pp = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), Sl(E1, "s1", "dr")]);
        Check(pp.Code == 409 && Code(pp) == "compatibility" && J(pp.Json().GetProperty("songIds").EnumerateArray().Select(x => x.GetString()!).ToArray()) == E1 + ":s1", "楽器2枠（Play＋Play）は409 compatibility（songIds付き）");
        var three = await Reg(a, E1, "cu", [Sl(E1, "s1", "vo"), Sl(E1, "s1", "gt"), Sl(E1, "s1", "dr")]);
        Check(three.Code == 409 && Code(three) == "compatibility", "3枠は409 compatibility");
        var mixed = await Reg(a, E1, "cu", [Sl(E1, "s2", "gt"), Sl(E1, "s1", "gt"), Sl(E1, "s1", "dr"), Sl(E1, "s3", "gt")]);
        Check(mixed.Code == 409 && Code(mixed) == "compatibility" && before == await State(h), "違反が1曲でもあれば全件拒否（他の曲も書かない）");
        var vp = await Reg(a, E1, "cu", [Sl(E1, "s1", "vo"), Sl(E1, "s1", "gt")]);
        Check(vp.Code == 200 && J(St(vp)) == "registered,registered", "声＋楽器の2枠は登録できる");
        await Reset(h);
        Check((await Reg(a, E1, "cu", [Sl(E1, "s3", "gt")])).Code == 200, "（前提）s3の楽器を保有");
        before = await State(h);
        Check(Code(await Reg(a, E1, "cu", [Sl(E1, "s3", "dr")])) == "compatibility" && before == await State(h), "既存の楽器＋別の楽器は兼務違反（既存枠との組合せ）");
        Check(Code(await Reg(a, E1, "cu", [Sl(E1, "s3", "gt"), Sl(E1, "s3", "dr")])) == "compatibility", "既にある枠（already）を含めても既存＋候補で判定する");
        Check(J(St(await Reg(a, E1, "cu", [Sl(E1, "s3", "vo")]))) == "registered", "既存の楽器＋声は登録できる");
        before = await State(h);
        Check(Code(await Reg(a, E1, "cu", [Sl(E1, "s3", "dr")])) == "compatibility" && before == await State(h), "声＋楽器を持つ曲へ更に1枠は兼務違反");
        var dxMix = await Reg(a, E1, "cu", [Sl(E1, "s1", "dx"), Sl(E1, "s1", "gt")]);
        Check(dxMix.Code == 200 && J(St(dxMix)) == "unavailable,registered", "削除済み定義の枠は兼務の数に入らない");
        await Reset(h);

        // ---- 部分成功 ----------------------------------------------------------------------------------------------
        Check((await Reg(b, E1, "cu", [Sl(E1, "s2", "gt")])).Code == 200, "（前提）bがs2の楽器を確保");
        var partial = await Reg(a, E1, "cu", [Sl(E1, "s2", "gt"), Sl(E1, "s1", "gt"), Sl(E1, "s1", "vo"), E1 + ":nope", Sl(E2, "s1", "gt"), Sl(E1, "sx", "gt"), Sl(E1, "s1", "dx"), Sl(E1, "s3", "gt")]);
        Check(partial.Code == 200 && J(St(partial)) == "taken,registered,registered,unavailable,unavailable,unavailable,unavailable,registered" && partial.Json().GetProperty("registered").GetInt32() == 3 &&
              partial.Json().GetProperty("results").EnumerateArray().Select(x => x.GetProperty("slotId").GetString()!).SequenceEqual([Sl(E1, "s2", "gt"), Sl(E1, "s1", "gt"), Sl(E1, "s1", "vo"), E1 + ":nope", Sl(E2, "s1", "gt"), Sl(E1, "sx", "gt"), Sl(E1, "s1", "dx"), Sl(E1, "s3", "gt")]),
              "taken／registered／unavailable（存在しない・他イベント・削除済みの曲・削除済みの定義）を行別に返す（要求の順）");
        Check((await Own(h, Sl(E1, "s2", "gt"))).User == pb.Id && (await Own(h, Sl(E2, "s1", "gt"))).User is null, "他者の枠は奪わず、他イベントの枠は書かない");
        var keys = string.Join(",", partial.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Check(keys == "maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted" && partial.Json().GetProperty("results").EnumerateArray().All(x => x.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["slotId", "status"])), "応答の項目は固定（名前・メール・利用者IDを含まない）");
        Check(!partial.Body.Contains("合成") && !partial.Body.Contains("@") && !partial.Body.Contains(pb.Id) && !partial.Body.Contains(pa.Id), "他者の名前・メール・IDを返さない");
        before = await State(h);
        var zero = await Reg(a, E1, "cu", [Sl(E1, "s2", "gt"), E1 + ":nope"], op: "00000000-0000-4000-8000-000000000001");
        Check(zero.Code == 200 && J(St(zero)) == "taken,unavailable" && zero.Json().GetProperty("registered").GetInt32() == 0 && before == await State(h), "成功0件は200で、何も書かない（操作記録も監査も無し）");
        await h.Db(async d => { await d.SongParts.Where(x => x.Id == Sl(E1, "s2", "gt")).ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, (string?)null).SetProperty(x => x.PhaseId, (string?)null)); });
        var retry = await Reg(a, E1, "cu", [Sl(E1, "s2", "gt"), E1 + ":nope"], op: "00000000-0000-4000-8000-000000000001");
        Check(retry.Code == 200 && J(St(retry)) == "registered,unavailable", "成功0件は操作記録されないので、同じ操作番号の再送は改めて判定される");
        await Reset(h);

        // ---- 人数上限 ----------------------------------------------------------------------------------------------
        var u1 = await h.SeedUser("pu1"); var u2 = await h.SeedUser("pu2"); var u3 = await h.SeedUser("pu3");
        await SeedEvent(h, E3, capacity: 2); await SeedEvent(h, E4, capacity: 0);
        var (c1, _) = await h.Login(u1); var (c2, _) = await h.Login(u2); var (c3, _) = await h.Login(u3);
        foreach (var x in new[] { c1, c2, c3 }) await x.Csrf();
        Check((await Reg(c1, E3, "cu", [Sl(E3, "s1", "gt"), Sl(E3, "s2", "gt")])).Code == 200, "（前提）u1が2枠で演奏者（1人）");
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = E3, UserId = u2.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = u2.Id }); await d.SaveChangesAsync(); });
        before = await State(h);
        var cap = await Reg(c3, E3, "cu", [Sl(E3, "s3", "gt")]);
        Check(cap.Code == 409 && Code(cap) == "capacity" && NoStore(cap) && before == await State(h), "演奏＋観覧で上限に達していれば新しい人は409 capacity（何も書かない）");
        Check(Code(await Reg(c3, E3, "cu", [Sl(E3, "s3", "gt"), Sl(E3, "s3", "dr")])) == "compatibility", "（順序）兼務違反は人数上限より先に判定される");
        var noCand = await Reg(c3, E3, "cu", [E3 + ":nope", Sl(E3, "s1", "gt")]);
        Check(noCand.Code == 200 && J(St(noCand)) == "unavailable,taken" && before == await State(h), "候補が無ければ上限に達していても200（何も書かない）");
        var convOp = Guid.NewGuid().ToString();
        var conv = await Reg(c2, E3, "cu", [Sl(E3, "s3", "gt")], convOp);
        Check(conv.Code == 200 && conv.Json().GetProperty("spectatorConverted").GetBoolean() && J(St(conv)) == "registered", "観覧者は上限でも演奏へ切り替えられる（人数は増えない）・spectatorConverted");
        Check(await h.Db(async d => !await d.EventSpectators.AnyAsync(x => x.EventId == E3 && x.UserId == u2.Id)), "観覧の行が削除される");
        Check((await Reg(c1, E3, "cu", [Sl(E3, "s4", "gt")])).Code == 200, "既に演奏者の本人は上限でも追加登録できる");
        before = await State(h);
        Check(Code(await Reg(c3, E3, "cu", [Sl(E3, "s5", "gt")])) == "capacity" && before == await State(h), "切替後も上限は2人のまま（新しい人は409）");
        var convReplay = await Reg(c2, E3, "cu", [Sl(E3, "s3", "gt")], convOp);
        Check(convReplay.Code == 200 && convReplay.Json().GetProperty("spectatorConverted").GetBoolean() && J(St(convReplay)) == "registered" && before == await State(h), "切替の再送も元の結果（spectatorConverted=true）で何も書かない");
        Check(Code(await Reg(c1, E4, "cu", [Sl(E4, "s1", "gt")])) == "capacity", "人数上限0は誰も新しく登録できない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E3)).Capacity = null; await d.SaveChangesAsync(); });
        Check((await Reg(c3, E3, "cu", [Sl(E3, "s5", "gt")])).Code == 200, "人数上限なし（null）は制限しない");

        // ---- 冪等 ---------------------------------------------------------------------------------------------------
        await Reset(h);
        var op1 = Guid.NewGuid().ToString();
        var i1 = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), E1 + ":nope", Sl(E1, "s2", "gt")], op1);
        var snap = await State(h);
        var i2 = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), E1 + ":nope", Sl(E1, "s2", "gt")], op1);
        Check(i1.Code == 200 && i2.Code == 200 && i1.Body == i2.Body && snap == await State(h), "同じ要求の再送は元の結果だけを返し、何も書かない");
        var i3 = await Reg(a, E1, "cu", [Sl(E1, "s2", "gt"), Sl(E1, "s1", "gt"), E1 + ":nope"], op1);
        Check(i3.Code == 200 && J(St(i3)) == J(St(i1)) && snap == await State(h), "並びが違うだけの同じ内容も元の行別結果");
        var i4 = await Reg(a, E1, "cu", [Sl(E1, "s3", "gt")], op1);
        Check(i4.Code == 409 && Code(i4) == "operationId" && NoStore(i4) && snap == await State(h), "同じ操作番号で別内容は409 operationId（何も書かない）");
        var i5 = await Reg(a, E1, "c1", [Sl(E1, "s1", "gt"), E1 + ":nope", Sl(E1, "s2", "gt")], op1);
        Check(i5.Code == 409 && Code(i5) == "operationId", "同じ操作番号でフェーズが違えば別内容（409）");
        var more = await Reg(a, E1, "cu", [Sl(E1, "s4", "gt")]);
        await Activate(h, E1, "c1");
        var i6 = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), E1 + ":nope", Sl(E1, "s2", "gt")], op1);
        Check(more.Code == 200 && i6.Code == 200 && J(St(i6)) == J(St(i1)) && i6.Json().GetProperty("ownPhaseSongs").GetInt32() == 3, "再送は元の行別結果（集計値は現在値＝元の操作のフェーズの曲数。有効フェーズが変わっても再送は成立）");
        await Activate(h, E1, "cu");
        Check(await h.Db(async d => await d.RegistrationOperations.CountAsync(x => x.EventId == E1)) == 2, "操作記録は成功した要求ごとに1行（再送・拒否では増えない）");
        var ib = await Reg(b, E1, "cu", [Sl(E1, "s5", "gt")], op1);
        Check(ib.Code == 200 && J(St(ib)) == "registered", "操作番号は本人ごとに独立（別の利用者が同じ番号を使える）");
        var i7 = await Reg(a, E2, "cu", [Sl(E2, "s1", "gt")], op1);
        Check(i7.Code == 200 && J(St(i7)) == "registered", "操作番号はイベントごとに独立");
        var opR = Guid.NewGuid().ToString();
        before = await State(h);
        var rej = await Reg(a, E1, "cu", [Sl(E1, "s4", "dr")], opR);
        Check(rej.Code == 409 && Code(rej) == "compatibility" && before == await State(h), "全件拒否（兼務違反）は記録されない");
        var afterRej = await Reg(a, E1, "cu", [Sl(E1, "s3", "gt")], opR);
        Check(afterRej.Code == 200 && J(St(afterRej)) == "registered", "拒否された操作番号は、別の内容でも使える（記録されていない）");
        await Reset(h);

        // ---- 操作記録・監査・版・書込み範囲 ----------------------------------------------------------------------------
        var op = Guid.NewGuid().ToString();
        var other1 = await Other(h);
        var w = await Reg(a, E1, "cu", [Sl(E1, "s1", "vo"), Sl(E1, "s1", "gt"), Sl(E1, "s2", "gt")], op);
        Check(w.Code == 200 && w.Json().GetProperty("registered").GetInt32() == 3 && other1 == await Other(h), "登録は概要・フェーズ・曲・定義・タイムパート・利用者を書き換えない");
        await h.Db(async d =>
        {
            var ops = await d.RegistrationOperations.AsNoTracking().ToListAsync();
            Check(ops.Count == 1 && ops[0].Id.StartsWith("reg:") && ops[0].Id.Length == 36 && ops[0].Kind == "Register" && ops[0].ActorId == pa.Id && ops[0].SubjectId == pa.Id && ops[0].EventId == E1 && ops[0].PhaseId == E1 + ":cu" &&
                  ops[0].Reason == "" && ops[0].RequestHash.Length == 32 && ops[0].RequestHash.All(Uri.IsHexDigit) && DateTimeOffset.TryParse(ops[0].At, out _), "操作記録は1行（Register・本人・イベント・フェーズ・理由なし・要求のハッシュ）");
            using var doc = JsonDocument.Parse(ops[0].ResultJson);
            Check(doc.RootElement.GetArrayLength() == 3 && doc.RootElement.EnumerateArray().All(x => x.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["slotId", "status"])), "操作記録の結果は {slotId,status} の行だけ");
            var audits = await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            Check(audits.Count == 3 && audits.All(x => x.Id.StartsWith(ops[0].Id + "#") && x.Action == "SongPartRegistered" && x.ActorId == pa.Id) &&
                  audits.Select(x => x.EntityId).Order().SequenceEqual(new[] { E1 + ":s1", E1 + ":s1", E1 + ":s2" }), "監査は成功した枠ごとに1行（SongPartRegistered・EntityIdは曲ID・actorは本人）");
            var all = JsonSerializer.Serialize(new object[] { ops, audits });
            foreach (var needle in new[] { "ボーカル", "ギター", "ドラム", "合成の曲", "合成 アルファ", "example.invalid", Sentinel }) Check(!all.Contains(needle), "操作記録・監査へ名前・パート名・メールを書かない: " + needle);
            var st = await d.EventParticipantStates.AsNoTracking().ToListAsync();
            Check(st.Count == 1 && st[0].EventId == E1 && st[0].UserId == pa.Id && st[0].RowVersion == 1, "参加状態が作られる（版1）");
            Check(await d.BusinessNotifications.CountAsync() == 1 && (await d.BusinessNotifications.SingleAsync()) is { } bn && bn.Id == ops[0].Id && bn.Kind == "Register" && bn.UserId == pa.Id && bn.Status == "Pending", "登録メール（BusinessNotifications）は操作記録と同じId・Registerで1通だけ積む（詳細は BusinessMailChecks.cs）");
        });
        Check((await Own(h, Sl(E1, "s1", "vo"))).Version == 1 && (await Own(h, Sl(E1, "s2", "gt"))).Version == 1 && (await Own(h, Sl(E1, "s2", "vo"))).Version == 0, "登録した枠だけ行版が+1");
        Check((await Reg(a, E1, "cu", [Sl(E1, "s3", "gt")])).Code == 200 && await h.Db(async d => (await d.EventParticipantStates.SingleAsync()).RowVersion == 2), "参加状態の行版は登録のたびに+1（成功した要求だけ）");
        Check(EventAuditReader.ActionLabel("SongPartRegistered") == "演奏登録" && EventAuditReader.ActionLabel("SpectatorConverted") == "観覧から演奏へ変更", "監査ログの表示名（演奏登録・観覧から演奏へ変更）");
        var auditView = await mgr.Get($"/api/ui/events/{E1}/audit");
        Check(auditView.Code == 200 && auditView.Json().GetProperty("rows").EnumerateArray().Count(x => x.GetProperty("action").GetString() == "演奏登録") == 4 &&
              !auditView.Body.Contains("その他の操作") && !auditView.Body.Contains("@") , "イベント監査ログ閲覧に「演奏登録」が出る（その他の操作にならない）");
        await Reset(h);
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = pa.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = pa.Id }); await d.SaveChangesAsync(); });
        Check((await Reg(a, E1, "cu", [Sl(E1, "s1", "gt")])).Json().GetProperty("spectatorConverted").GetBoolean() && await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Action == "SpectatorConverted").AllAsync(x => x.EntityId == E1) &&
              await d.Audits.CountAsync(x => x.Action == "SpectatorConverted") == 1 && await d.Audits.CountAsync() == 2), "観覧からの切替は SpectatorConverted を1行（EntityIdはイベントID）");
        await Reset(h);

        // ---- タイムテーブル編集との整合 ---------------------------------------------------------------------------------
        Check((await Reg(a, E1, "cu", [Sl(E1, "s1", "gt")])).Code == 200, "（前提）aがs1のギターを登録");
        var ed = (await mgr.Get($"/api/ui/events/{E1}/timetable/editor")).Json();
        Dictionary<string, object?> TRow(JsonElement r, Func<string[], string[]>? parts = null) => new()
        {
            ["id"] = r.GetProperty("id").GetString(), ["kind"] = "Song", ["title"] = r.GetProperty("title").GetString(), ["artist"] = r.GetProperty("artist").GetString(),
            ["performanceSeconds"] = r.GetProperty("performanceSeconds").GetInt32(), ["prepSeconds"] = r.GetProperty("prepSeconds").ValueKind == JsonValueKind.Null ? null : r.GetProperty("prepSeconds").GetInt32(),
            ["icon"] = r.GetProperty("icon").GetString(), ["parts"] = (parts ?? (x => x))(r.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("definitionId").GetString()!).Distinct().ToArray())
        };
        Dictionary<string, object?> TReq(JsonElement e, IEnumerable<object> rows, IEnumerable<string>? deleted = null)
        {
            var s = e.GetProperty("settings");
            return new()
            {
                ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = e.GetProperty("timetableVersion").GetString(), ["rows"] = rows.ToArray(), ["deleted"] = (deleted ?? []).ToArray(),
                ["settings"] = new Dictionary<string, object?>
                {
                    ["plannedEndAt"] = s.GetProperty("plannedEndAt").GetString(), ["defaultPrepSeconds"] = s.GetProperty("defaultPrepSeconds").GetInt32(), ["clockFormat"] = s.GetProperty("clockFormat").GetString(),
                    ["durationFormat"] = s.GetProperty("durationFormat").GetString(), ["roundStarts"] = s.GetProperty("roundStarts").GetBoolean(), ["songIcon"] = s.GetProperty("songIcon").GetString()
                }
            };
        }
        var rows = ed.GetProperty("rows").EnumerateArray().ToArray();
        var offReg = await mgr.Post($"/api/ui/events/{E1}/timetable", TReq(ed, rows.Select((r, i) => (object)TRow(r, i == 0 ? p => p.Where(x => x != E1 + ":gt").ToArray() : null))));
        Check(offReg.Code == 409 && Code(offReg) == "registered-part" && (await Own(h, Sl(E1, "s1", "gt"))).User == pa.Id, "登録済みの枠のパートOFFは拒否される（枠は残る）");
        var delReg = await mgr.Post($"/api/ui/events/{E1}/timetable", TReq(ed, rows.Skip(1).Select(r => (object)TRow(r)), [rows[0].GetProperty("id").GetString()!]));
        Check(delReg.Code == 409 && Code(delReg) == "registered-song" && (await Own(h, Sl(E1, "s1", "gt"))).User == pa.Id, "登録済みの曲の削除は拒否される");
        var offFree = await mgr.Post($"/api/ui/events/{E1}/timetable", TReq(ed, rows.Select((r, i) => (object)TRow(r, i == 1 ? p => p.Where(x => x != E1 + ":dr").ToArray() : null))));
        Check(offFree.Code == 200 && await h.Db(async d => !await d.SongParts.AnyAsync(x => x.Id == Sl(E1, "s2", "dr"))), "未登録の枠のOFFは成功し、枠が削除される");
        var gone = await Reg(a, E1, "cu", [Sl(E1, "s2", "dr")]);
        Check(gone.Code == 200 && J(St(gone)) == "unavailable", "削除された枠への登録はunavailable");
        await Reset(h);

        // ---- 読取DTO（phaseId・selfState） -------------------------------------------------------------------------------
        async Task<JsonElement> Detail(Client cl, string id) { var r = await cl.Get($"/api/ui/events/{id}"); Check(r.Code == 200, "詳細の読取 " + r.Code); return r.Json(); }
        var d0 = await Detail(c, E1);
        var names = d0.EnumerateObject().Select(p => p.Name).ToArray();
        Check(names[^9] == "phaseId" && names[^8] == "selfState" && names[^7] == "entryQuestions" && names[^6] == "ownAnswers" && names[^5] == "managedSpectators" && names[^4] == "proxyChanges" && names[^3] == "selfReleaseAllowed" && names[^2] == "waitlist" && names[^1] == "entryLock" && names.Contains("ownPhaseSongs") && names.Contains("canComment") && names.Contains("phaseKind") && names.Contains("slots"), "詳細の応答のphaseId・selfStateの後ろに entryQuestions・ownAnswers・managedSpectators・proxyChanges（既存項目は残る）");
        Check(d0.GetProperty("phaseId").GetString() == E1 + ":cu" && d0.GetProperty("selfState").GetString() == "none", "実効フェーズIDと selfState=none");
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = pc.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = pc.Id }); await d.SaveChangesAsync(); });
        Check((await Detail(c, E1)).GetProperty("selfState").GetString() == "spectator" && (await Detail(a, E1)).GetProperty("selfState").GetString() == "none", "観覧者は selfState=spectator（他の利用者は none）");
        var cr2 = await Reg(c, E1, "cu", [Sl(E1, "s1", "gt")]);
        var d1 = await Detail(c, E1);
        Check(d1.GetProperty("selfState").GetString() == "performer" && d1.GetProperty("ownPhaseSongs").GetInt32() == cr2.Json().GetProperty("ownPhaseSongs").GetInt32() && d1.GetProperty("slots").EnumerateArray().Any(x => x.GetProperty("isOwn").GetBoolean()), "登録後は selfState=performer・ownPhaseSongsは登録応答と一致");
        await Activate(h, E1, "c1");
        Check((await Detail(c, E1)).GetProperty("phaseId").GetString() == E1 + ":c1", "phaseId は有効フェーズの切替に追従する");
        await Activate(h, E1, "cu");
        await Reset(h);

        // ---- 途中失敗は全体を巻き戻す・詳細を返さない -----------------------------------------------------------------------
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_entry_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'SongPartRegistered' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        before = await State(h);
        var failed = await Reg(a, E1, "cu", [Sl(E1, "s1", "gt"), Sl(E1, "s2", "gt"), Sentinel]);
        Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains("Audits") && !failed.Body.Contains(Sentinel) && before == await State(h), "途中失敗は500（詳細なし）で、SongParts等を含め全体を巻き戻す");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_entry_audit;"));
        Check((await Reg(a, E1, "cu", [Sl(E1, "s1", "gt")])).Code == 200, "（後始末）失敗の原因を除けば登録できる");
        await Reset(h);

        // ---- 保存データを判定できない場合は422 ---------------------------------------------------------------------------
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E2)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        before = await State(h);
        var bad = await Reg(a, E2, "cu", [Sl(E2, "s2", "gt")]);
        Check(bad.Code == 422 && NoStore(bad) && before == await State(h) && (await a.Get($"/api/ui/events/{E2}")).Code == 422, "保存済みデータが判定不能なら422（詳細の読取と同じ基準）で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E2)).OpensAt = null; await d.SaveChangesAsync(); });

        // ---- ログ ---------------------------------------------------------------------------------------------------
        // 登録のコードは何もログへ出さない（ソース検査でも確認）。強制失敗時のSQLite例外本文はEF Core自身のエラーログで、製品は起動時に全ログプロバイダーを外している（ClearProviders）ため出力先がない。
        foreach (var needle in new[] { "example.invalid", Sentinel, "合成 アルファ" }) Check(!h.Logs.Text.Contains(needle), "ログへメール・表示名・入力値を出さない: " + needle);
    }
}
