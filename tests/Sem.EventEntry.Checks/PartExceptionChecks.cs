using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 兼務の例外の申請（/api/ui/events/{id}/part-exception-requests。F06・QRQ19）の検査。実HTTP経路・合成DB・偽の時計。
/// 申請では登録が変わらず枠も確保しないこと、承認で外れるのは兼務の判定だけであること（曲数・フェーズ・先着は外れない）、自分の申請を判断できないことを確かめる。
/// </summary>
static class PartExceptionChecks
{
    const string E = "pe1";
    static string Path(string? id = null, string? action = null) => $"/api/ui/events/{E}/part-exception-requests" + (id is null ? "" : "/" + id + "/" + action);
    static string S(string song, string def) => Sl(E, song, def);
    static Task<Resp> Ask(Client c, string slot, string? op = null, string phase = "cu", string reason = "合成の申請理由です") =>
        c.Post(Path(), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = E + ":" + phase, ["slotId"] = slot, ["reason"] = reason });
    static Task<Resp> Decide(Client c, string id, bool approve, string? reason = null) =>
        c.Post(Path(id, "decision"), reason is null ? new() { ["approve"] = approve } : new Dictionary<string, object?> { ["approve"] = approve, ["reason"] = reason });
    static string Id(Resp r) => r.Json().GetProperty("id").GetString()!;
    static string? Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString() : null;
    static Task<string?> Owner(Harness h, string slot) => h.Db(d => d.SongParts.AsNoTracking().Where(x => x.Id == slot).Select(x => x.AssignedUserId).SingleAsync());
    static Task<string> Row(Harness h, string id) => h.Db(async d => { var x = await d.PartExceptionRequests.AsNoTracking().SingleAsync(q => q.Id == id); return x.Status + "|" + x.Reason + "|" + x.DecidedBy; });
    static async Task<JsonElement[]> List(Client c) => (await c.Get(Path())).Json().GetProperty("requests").EnumerateArray().ToArray();
    // 登録に関わる行と申請・記録・通知の全体（何も書かないことの確認用）
    static async Task<string> All(Harness h) => await State(h) + await h.Db(async d => JsonSerializer.Serialize(new { q = await d.PartExceptionRequests.AsNoTracking().OrderBy(x => x.Id).ToListAsync(), r = await d.ApprovalRecords.CountAsync(), m = await d.Messages.CountAsync(), n = await d.AdminNotificationDeliveries.CountAsync() }));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.SelfReleaseUserPermitLimit = 100000; o.IpPermitLimit = 100000; });
        Unlimit(h);
        var ua = await h.SeedUser("pe-a", "合成 アルファ"); var ub = await h.SeedUser("pe-b", "合成 ブラボー"); var mgr = await h.SeedUser("pe-mgr", "合成 担当管理者"); var root = await h.SeedUser("pe-root", "合成 全体管理者", admin: true);
        await SeedEvent(h, E, songs: 6, admins: mgr);
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (m, _) = await h.Login(mgr); var (g, _) = await h.Login(root);
        foreach (var x in new[] { a, b, m, g }) await x.Csrf();
        var cu = E + ":cu";
        await Assign(h, S("s1", "gt"), ua, cu); await Assign(h, S("s2", "gt"), ub, cu);

        // ---- 申請できない場合（何も書かない） ----
        var s0 = await All(h);
        Check((await Ask(anon, S("s1", "dr"))).Code == 401 && (await anon.Get(Path())).Code == 401, "未認証は401");
        foreach (var (json, code) in new[] { ("{}", "body"), ("[]", "body"),
            ($$"""{"operationId":"{{Guid.NewGuid()}}","phaseId":"{{cu}}","slotId":"{{S("s1", "dr")}}","reason":"合成の理由","extra":1}""", "body"), ($$"""{"operationId":"{{Guid.NewGuid()}}","phaseId":"{{cu}}","slotId":"","reason":"合成の理由"}""", "slotId"),
            ($$"""{"operationId":"{{Guid.NewGuid()}}","phaseId":"{{cu}}","slotId":"x","reason":"短い"}""", "reason") })
        {
            var bad = await a.Send(HttpMethod.Post, Path(), json);
            Check(bad.Code == 400 && Code(bad) == code, "入力検査（" + code + "）は400");
        }
        Check(Code(await Ask(a, S("s1", "vo"))) == "notNeeded" && Code(await Ask(a, S("s3", "gt"))) == "notNeeded", "通常の登録でできる組み合わせ（声＋楽器・その曲の1つ目）は申請できない");
        Check(Code(await Ask(a, S("s2", "gt"))) == "slotUnavailable" && Code(await Ask(a, S("s1", "gt"))) == "slotUnavailable" && Code(await Ask(a, "no-such-slot")) == "slotUnavailable", "他の人の枠・自分の枠・存在しない枠は申請できない");
        Check(Code(await Ask(a, S("s1", "dr"), phase: "c1")) == "phaseChanged", "画面のフェーズが古ければ phaseChanged");
        Check(s0 == await All(h), "申請できないときは何も書かない");

        // ---- 申請：登録は変わらず、枠も確保しない ----
        var op = Guid.NewGuid().ToString(); var reg0 = await State(h);
        var r1 = await Ask(a, S("s1", "dr"), op); var id1 = Id(r1);
        Check(r1.Code == 200 && NoStore(r1) && r1.Json().GetProperty("status").GetString() == "Pending" && AdminApprovalLink.IsRef("partException/" + id1) && reg0 == await State(h) && await Owner(h, S("s1", "dr")) is null, "申請しただけでは登録・操作記録・監査は変わらず、枠も確保しない");
        var s1 = await All(h);
        Check(Id(await Ask(a, S("s1", "dr"), op)) == id1 && Code(await Ask(a, S("s3", "dr"), op)) == "operationId" && Code(await Ask(a, S("s1", "dr"))) is "requestPending" && s1 == await All(h), "同じ操作の再送は同じ申請・別内容の再利用は409・同じ枠の二重申請は409 requestPending");
        var inbox = await h.Db(d => d.Messages.AsNoTracking().Where(x => x.Title == "兼務の例外の申請が届きました").Select(x => x.UserId).OrderBy(x => x).ToListAsync());
        Check(inbox.SequenceEqual(new[] { mgr.Id, root.Id }.Order(StringComparer.Ordinal)) && !await h.Db(d => d.Messages.AnyAsync(x => x.Body.Contains("合成の申請理由"))), "申請は担当管理者と全体管理者へ1通ずつ（理由は載せない）");
        var la = await List(a); var lb = await List(b); var lm = await List(m);
        Check(la.Length == 1 && la[0].GetProperty("mine").GetBoolean() && la[0].GetProperty("reason").ValueKind == JsonValueKind.Null && lb.Length == 0, "一覧：本人は自分の分だけ（理由なし）・ほかの参加者には見えない");
        Check(lm.Length == 1 && !lm[0].GetProperty("mine").GetBoolean() && lm[0].GetProperty("reason").GetString() == "合成の申請理由です" && lm[0].GetProperty("displayName").GetString() == "合成 アルファ" && lm[0].GetProperty("partName").GetString() is { Length: > 0 }, "一覧：担当管理者は理由・名前・パートを見られる");
        Check((await Decide(a, id1, true)).Code == 404 && (await Decide(b, id1, true)).Code == 404 && Code(await b.Post(Path(id1, "cancel"), new())) == "notPending" && s1 == await All(h), "一般の参加者は判断できない・他人の申請は取り下げられない");

        // ---- 承認：兼務の判定だけを外して登録 ----
        var mails0 = (await ProxyRegisterChecks.Mails(h)).Count(x => x.UserId == ua.Id);
        var ok = await Decide(m, id1, true, "合成の判断理由");
        Check(ok.Code == 200 && ok.Json().GetProperty("status").GetString() == "Approved" && await Owner(h, S("s1", "dr")) == ua.Id && await Owner(h, S("s1", "gt")) == ua.Id, "担当管理者が承認すると登録される（元の登録はそのまま）");
        Check(await Row(h, id1) == "Approved||" + mgr.Id && Code(await Decide(g, id1, false)) == "notPending", "判断すると理由を消去し、二重の判断は409");
        var rec = await h.Db(d => d.ApprovalRecords.AsNoTracking().SingleAsync(x => x.RequestId == id1));
        Check(rec.Kind == "PartException" && rec.Result == "Approved" && rec.ApplicantReason == "合成の申請理由です" && rec.DecisionReason == "合成の判断理由" && rec.Summary.Contains("兼務の例外"), "判断の記録に種類・申請理由・判断理由を残す");
        var opRow = (await ProxyRegisterChecks.Ops(h)).Single(x => x.SubjectId == ua.Id);
        var aud = (await ProxyRegisterChecks.Audits(h)).Single(x => x.Id.StartsWith(opRow.Id + "#", StringComparison.Ordinal));
        Check(opRow.ActorId == mgr.Id && opRow.Reason == EventEntryService.PartExceptionApprovedReason && aud.Detail!.Contains("兼務の例外") && !aud.Detail.Contains("合成の申請理由"), "操作記録と監査は承認した管理者の操作として残る（申請の自由記述は写さない）");
        Check((await ProxyRegisterChecks.Mails(h)).Count(x => x.UserId == ua.Id) == mails0 + 1 && await h.Db(d => d.Messages.CountAsync(x => x.UserId == ua.Id)) == 1, "本人への通知は登録の確定の1回だけ");

        // ---- 却下・取り下げ ----
        var id2 = Id(await Ask(b, S("s2", "dr"))); var before2 = await State(h);
        Check((await Decide(g, id2, false)).Code == 200 && before2 == await State(h) && await Row(h, id2) == "Rejected||" + root.Id && await h.Db(d => d.Messages.CountAsync(x => x.UserId == ub.Id && x.Title.EndsWith("の兼務の例外の申請が却下されました") && x.Title.StartsWith("「"))) == 1, "却下すると登録は変わらず、本人の受信箱へ1通");
        var id3 = Id(await Ask(b, S("s2", "dr")));
        Check((await b.Post(Path(id3, "cancel"), new())).Code == 200 && await Row(h, id3) == "Cancelled||" && Code(await Decide(m, id3, true)) == "notPending" && before2 == await State(h), "却下のあとも申請し直せる・本人が取り下げられ、取り下げた申請は承認できない");

        // ---- 自分の申請は判断できない（担当管理者・全体管理者） ----
        await Assign(h, S("s3", "gt"), mgr, cu); await Assign(h, S("s4", "gt"), root, cu);
        var im = Id(await Ask(m, S("s3", "dr"))); var ir = Id(await Ask(g, S("s4", "dr"))); var own0 = await All(h);
        foreach (var approve in new[] { true, false })
            Check(Code(await Decide(m, im, approve)) == "selfDecision" && Code(await Decide(g, ir, approve)) == "selfDecision", "管理者は自分の申請を" + (approve ? "承認" : "却下") + "できない");
        Check(own0 == await All(h) && (await Decide(g, im, true)).Code == 200 && await Owner(h, S("s3", "dr")) == mgr.Id, "ほかの管理者は承認できる");

        // ---- 承認の時点の条件：先着・手続き中・曲数・フェーズ（何も書かず、確認待ちのまま） ----
        var id4 = Id(await Ask(b, S("s2", "dr")));
        await Assign(h, S("s2", "dr"), ua, cu); var t0 = await All(h);
        Check(Code(await Decide(m, id4, true)) == "slotUnavailable" && t0 == await All(h) && (await Row(h, id4)).StartsWith("Pending"), "申請中に他の人が登録した枠は承認できない（申請は確認待ちのまま）");
        Check((await Decide(m, id4, false)).Code == 200, "承認できない申請も却下できる");
        await Assign(h, S("s5", "gt"), ub, cu); var id5 = Id(await Ask(b, S("s5", "dr")));
        await Activate(h, E, "view"); var v0 = await All(h);
        Check(Code(await Decide(m, id5, true)) == "phaseClosed" && v0 == await All(h), "受付期間外は承認できない");
        await Activate(h, E, "c1"); // 上限2曲の別フェーズ
        await Assign(h, S("s4", "vo"), ub, E + ":c1"); await Assign(h, S("s6", "vo"), ub, E + ":c1"); var c0 = await All(h);
        Check(Code(await Decide(m, id5, true)) == "pickLimit" && Code(await Ask(b, S("s5", "dr"), phase: "c1")) == "pickLimit" && c0 == await All(h), "例外でも、いまのフェーズの曲数の上限を超える申請・承認はできない");
        await Activate(h, E, "cu");
        var both = await Task.WhenAll(Decide(m, id5, true), Decide(g, id5, true));
        Check(both.Count(x => x.Code == 200) == 1 && both.Count(x => x.Code == 409) == 1 && await Owner(h, S("s5", "dr")) == ub.Id && await h.Db(d => d.ApprovalRecords.CountAsync(x => x.RequestId == id5)) == 1, "同時に判断しても1回だけ確定する");
    }
}
