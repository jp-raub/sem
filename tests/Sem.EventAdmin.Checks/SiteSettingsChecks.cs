#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// サイト設定API（GET /api/ui/site-settings/editor・POST /api/ui/site-settings・GET /api/ui/site。WP22 PR③。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。
/// </summary>
static class SiteSettingsChecks
{
    const string Editor = "/api/ui/site-settings/editor", Save = "/api/ui/site-settings", Site = "/api/ui/site", Create = "/api/ui/events", CreationEditor = "/api/ui/event-creation/editor";
    const string Sentinel = "SENTINEL-SITE-SETTINGS-7b21";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Req(long expected, string name, string description, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = expected, ["name"] = name, ["description"] = description };
    static string Str(JsonElement e, string key) => e.GetProperty(key).GetString()!;
    static long Ver(JsonElement e) => e.GetProperty("version").GetInt64();

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunRetentionAsync();
        await RunDigestHourAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "ss-admin"); var admin2 = await RoleChecks.Admin(h, "ss-admin2");
        var general = await h.SeedUser("ss-general"); var manager = await h.SeedUser("ss-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);

        // 既存イベントと、その監査ログ（イベント別の監査にサイト設定の変更が混ざらないことの確認用）。
        var presets = (await ca.Get(CreationEditor)).Json();
        var created = await ca.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "サイト設定検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）既存イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var auditBefore = (await ca.Get($"/api/ui/events/{eventId}/audit")).Body;

        // ---- 認可：未認証・限定Cookie・失効・停止・一般・担当。拒否では何も書かない -------------------------------------------------
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Get(Editor)).Code == 401 && (await anon.Get(Site)).Code == 401, "未認証は編集用・公開用の読取とも401（ログイン前に返さない）");
        Check((await anon.Post(Save, Req(0, "未認証", ""))).Code == 401, "未認証の保存は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Editor)).Code == 403 && (await limited.Get(Site)).Code == 403 && (await limited.Post(Save, Req(0, "限定", ""))).Code == 403, $"限定Cookie（{scheme}）は読取・保存とも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "ss-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Editor)).Code == 401 && (await revoked.Get(Site)).Code == 401 && (await revoked.Post(Save, Req(0, "失効", ""))).Code == 401, "失効後は401");
        snapshot = await RoleChecks.All(h);
        var stamped = await RoleChecks.Admin(h, "ss-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Get(Editor)).Code == 401 && (await stampedClient.Post(Save, Req(0, "古い", ""))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await RoleChecks.Admin(h, "ss-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Get(Editor)).Code == 401 && (await disabledClient.Get(Site)).Code == 401 && (await disabledClient.Post(Save, Req(0, "停止", ""))).Code == 401, "停止中の利用者は401");
        var demoted = await RoleChecks.Admin(h, "ss-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Get(Editor)).Code == 403 && (await demotedClient.Post(Save, Req(0, "降格", ""))).Code == 403, "権限が外れた後は（古いclaimがあっても）403");
        snapshot = await RoleChecks.All(h); // ここまでの前提操作の後
        foreach (var (who, c) in new[] { ("一般", cg), ("担当管理者", cm) })
        {
            Check((await c.Get(Editor)).Code == 403, $"{who}は編集用の読取が403");
            Check((await c.Post(Save, Req(0, "不正", ""))).Code == 403 && (await c.Post(Save, new { bad = 1 })).Code == 403 && (await c.Send(HttpMethod.Post, Save, "{}")).Code == 403, $"{who}は保存が403（入力検査の結果（400）を返さない）");
            Check((await c.Get(Site)).Code == 200, $"{who}も公開用の読取は200");
        }
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- GETの解決順：行なし（SiteStatesなし → "SESSION ROOM"）→ 行なし（SiteStatesあり）→ ServiceSettingsあり -------------------------
        var e0 = (await ca.Get(Editor)); var p0 = await cg.Get(Site);
        Check(e0.Code == 200 && Str(e0.Json(), "name") == "SESSION ROOM" && Str(e0.Json(), "description") == "" && Ver(e0.Json()) == 0, "行なしでSiteStatesもなければ \"SESSION ROOM\"・説明は空・版0");
        Check(p0.Code == 200 && Str(p0.Json(), "name") == "SESSION ROOM" && p0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["description", "name"]), "公開用はname・descriptionだけ（版を返さない）");
        Check(e0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["dailyDigestHourJst", "dailyDigestMinuteJst", "deliveryRetentionDays", "description", "name", "version"]) && e0.Json().GetProperty("deliveryRetentionDays").GetInt32() == 90 && e0.Json().GetProperty("dailyDigestHourJst").GetInt32() == 8, "編集用のキーはdailyDigestHourJst（既定8）・deliveryRetentionDays（既定90）・name・description・version");
        const string shell = "<title>Session Room — UI Mock</title><b>♬ <span>SESSION ROOM<small>説明</small></span></b>";
        Check(ServiceName.Brand(shell, "<b>A&B</b>") == "<title>&lt;b&gt;A&amp;B&lt;/b&gt;</title><b>♬ <span>&lt;b&gt;A&amp;B&lt;/b&gt;<small>説明</small></span></b>", "最初のHTMLへ入れるサービス名は必ずエンコードする");
        Check(ServiceName.Brand(shell, null) == "<title>Session Room</title><b>♬ <span>SESSION ROOM<small>説明</small></span></b>", "サービス名が無ければ固定の既定のまま");
        await h.Db(async d => { d.SiteStates.Add(new SiteState { Id = 1, Name = "合成旧サイト名" }); await d.SaveChangesAsync(); });
        var e1 = await ca.Get(Editor);
        Check(Str(e1.Json(), "name") == "合成旧サイト名" && Ver(e1.Json()) == 0 && Str((await cg.Get(Site)).Json(), "name") == "合成旧サイト名", "行なしならSiteStatesの名前（版0・説明は空）");
        var accountSiteBefore = await RoleChecks.Fp(h, "SiteStates");
        Check((await ca.Get(Editor + "?x=1")).Code == 400 && (await cg.Get(Site + "?x=1")).Code == 400, "GETのクエリ文字列は400");
        Check((await ca.Get(Editor)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && (await cg.Get(Site)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETはno-store");

        // ---- 境界値：名前1〜60字・説明0〜80字（trim後）。拒否では何も書かない ----------------------------------------------------
        snapshot = await RoleChecks.All(h);
        async Task<Resp> Try(string name, string description, long expected = 0) => await ca.Post(Save, Req(expected, name, description));
        var bad = new (string Label, Resp R, string Expect)[]
        {
            ("名前61字", await Try(new string('あ', 61), ""), "name"), ("名前が空", await Try("", ""), "name"), ("名前が半角空白だけ", await Try("   ", ""), "name"),
            ("名前が全角空白だけ", await Try("\u3000\u3000", ""), "name"), ("名前に制御文字", await Try("名前\u0007", ""), "name"), ("名前に改行", await Try("名前\n名前", ""), "name"),
            ("名前にゼロ幅文字", await Try("名\u200B前", ""), "name"), ("説明81字", await Try("名前", new string('い', 81)), "description"), ("説明に制御文字", await Try("名前", "説明\u0001"), "description"),
            ("説明に改行", await Try("名前", "一行目\n二行目"), "description"), ("emoji61字", await Try(string.Concat(Enumerable.Repeat("😀", 61)), ""), "name"),
            ("名前にURL", await Try("https://example.invalid", ""), "name"), ("名前に差し込みの記号", await Try("{{service_name}}", ""), "name"),
            ("名前が文字列でない", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":1,\"description\":\"\"}"), "name"),
            ("説明がnull", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"名前\",\"description\":null}"), "description"),
            ("operationIdが不正", await ca.Post(Save, Req(0, "名前", "", "not-a-guid")), "operationId"), ("operationIdが空GUID", await ca.Post(Save, Req(0, "名前", "", Guid.Empty.ToString())), "operationId"),
            ("expectedVersionが負", await ca.Post(Save, Req(-1, "名前", "")), "expectedVersion"),
            ("expectedVersionが文字列", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":\"0\",\"name\":\"名前\",\"description\":\"\"}"), "expectedVersion"),
            ("expectedVersionが小数", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0.5,\"name\":\"名前\",\"description\":\"\"}"), "expectedVersion"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"名前\",\"description\":\"\",\"x\":1}"), "body"),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"名前\"}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"名前\",\"name\":\"名前\",\"description\":\"\"}"), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Save, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Save, "{"), "body"),
            ("名前に孤立サロゲート", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"\\ud800\",\"description\":\"\"}"), "body"),
            ("説明に孤立サロゲート", await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"名前\",\"description\":\"\\udc00x\"}"), "body")
        };
        foreach (var (label, r, expect) in bad)
            Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad.All(x => !x.R.Body.Contains("名前") && !x.R.Body.Contains("説明")), "400の応答へ入力値を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 版：行なし→版1（INSERT）。期待版が合わなければ409 siteVersion（currentVersion付き）---------------------------------------
        var stale0 = await ca.Post(Save, Req(3, "名前", ""));
        Check(stale0.Code == 409 && Code(stale0) == "siteVersion" && stale0.Json().GetProperty("currentVersion").GetInt64() == 0 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "行なしで expectedVersion が0以外は409 siteVersion（currentVersion 0・何も書かない）");
        var name60 = new string('あ', 60); var desc80 = new string('い', 80);
        snapshot = await RoleChecks.All(h);
        var first = await ca.Post(Save, Req(0, "  " + name60 + "  ", "  " + desc80 + "  ")); // 前後の空白は除く。ちょうど60字・80字は可
        Check(first.Code == 200 && Str(first.Json(), "name") == name60 && Str(first.Json(), "description") == desc80 && Ver(first.Json()) == 1, "行なしは版1でINSERT（ちょうど60字・80字・前後の空白はtrim）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,ServiceSettings", "INSERTで変わる表はServiceSettingsとAuditsだけ（SiteStatesは書かない）。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        Check(await RoleChecks.Fp(h, "SiteStates") == accountSiteBefore, "SiteStatesは不変");
        var emoji60 = string.Concat(Enumerable.Repeat("😀", 60));
        snapshot = await RoleChecks.All(h);
        var second = await ca.Post(Save, Req(1, emoji60, "")); // 絵文字60文字（UTF-16で120）は可。説明は空も可
        Check(second.Code == 200 && Str(second.Json(), "name") == emoji60 && Str(second.Json(), "description") == "" && Ver(second.Json()) == 2, "更新で版+1（絵文字60字・空の説明）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,ServiceSettings", "UPDATEで変わる表はServiceSettingsとAuditsだけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        // 操作履歴の状態データ：最初の保存（INSERT）は操作前なし・操作後あり、次の保存（UPDATE）は操作前に前の値・操作後に新しい値（名前・説明・2つの設定値だけ。メール・秘密は入れない）
        var stateRows = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("sst:")).OrderBy(x => x.At).ThenBy(x => x.Id).Select(x => new { x.BeforeState, x.AfterState }).ToListAsync());
        var firstState = stateRows.Single(x => x.BeforeState is null);
        var secondState = stateRows.Single(x => x.BeforeState is not null);
        string Field(string? json, string key) => Sem.Web.Runtime.AuditState.Parse(json)?.FirstOrDefault(x => x.Key == key).Value ?? "(なし)";
        Check(Field(firstState.AfterState, "サービス名") == name60 && Field(secondState.BeforeState, "サービス名") == name60 && Field(secondState.AfterState, "サービス名") == emoji60 && Field(secondState.AfterState, "配信記録の保持日数") == "90" && !secondState.AfterState!.Contains("@"),
            "サイト設定の状態データ：初回は操作前なし、更新は操作前に前の名前・操作後に新しい名前（絵文字は \\u 表記でも解析で一致）");
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Save, Req(1, "古い版", "古い"));
        Check(stale.Code == 409 && Code(stale) == "siteVersion" && stale.Json().GetProperty("currentVersion").GetInt64() == 2 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "古い版は409 siteVersion（currentVersion 2・何も書かない）");
        Check((await ca.Post(Save, Req(0, "古い版", ""))).Code == 409 && (await ca.Post(Save, Req(9, "先の版", ""))).Code == 409, "行があるとき expectedVersion 0 や先の版も409 siteVersion");
        Check(!stale.Body.Contains("古い版") && !stale.Body.Contains(emoji60), "409の応答へ入力値・保存値を出さない");
        var editorAfter = await ca.Get(Editor);
        Check(Str(editorAfter.Json(), "name") == emoji60 && Ver(editorAfter.Json()) == 2, "編集用の読取は保存後の値と版");
        Check(Str((await cg.Get(Site)).Json(), "name") == emoji60 && Str((await cm.Get(Site)).Json(), "name") == emoji60 && Str((await ca.Get(Site)).Json(), "description") == "", "一般・担当・管理者の公開用の読取に保存後の値が出る");

        // ---- 冪等：同じ操作番号・同じ内容の再送は200で現在の状態、内容違いは409 operationId。操作番号は操作者ごと ------------------------
        var op = Guid.NewGuid().ToString();
        var s1 = await ca.Post(Save, Req(2, "冪等検査", "説明A", op));
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Save, Req(2, "冪等検査", "説明A", op));
        Check(s1.Code == 200 && Ver(s1.Json()) == 3 && replay.Code == 200 && replay.Body == s1.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は200で同じ状態（版を進めず監査を増やさない）");
        var different = await ca.Post(Save, Req(2, "違う名前Z", "説明A", op));
        Check(different.Code == 409 && Code(different) == "operationId" && !different.Body.Contains("違う名前Z") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で内容違いは409 operationId");
        var (cb, _) = await h.Login(admin2);
        var otherActor = await cb.Post(Save, Req(3, "別の管理者", "説明B", op));
        Check(otherActor.Code == 200 && Ver(otherActor.Json()) == 4, "操作番号は操作者ごとに独立（別の管理者が同じ番号を使っても衝突しない）");
        var replayLater = await ca.Post(Save, Req(2, "冪等検査", "説明A", op)); // 他の人が更新した後の再送：再適用せず現在の状態
        Check(replayLater.Code == 200 && Str(replayLater.Json(), "name") == "別の管理者" && Ver(replayLater.Json()) == 4, "再送は再適用せず現在の状態を返す");

        // ---- 並行：同じ期待版で20並列 → 成功1件・残りは409 siteVersion ----------------------------------------------------------------
        var versionBefore = Ver((await ca.Get(Editor)).Json());
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : cb).Post(Save, Req(versionBefore, "並行" + i, "並行説明" + i))));
        var versionAfter = Ver((await ca.Get(Editor)).Json());
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "siteVersion") == 19 && versionAfter == versionBefore + 1,
            "20並列で成功1件・残り19件は409 siteVersion・版は+1だけ。実際：" + string.Join(",", results.Select(r => r.Code)));
        var raceAudits = await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.Action == "SiteSettingsUpdated"));
        Check(raceAudits == await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.Id.StartsWith("sst:"))) && raceAudits == (int)versionAfter, "監査は成功した保存の数だけ（版の数と一致）");

        // ---- 監査：名前・説明を書かず、イベント別の監査ログへ混ざらない ----------------------------------------------------------------
        var rows = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("sst:")).ToListAsync());
        var text = string.Join("\n", rows.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(rows.Count > 0 && rows.All(x => x.Action == "SiteSettingsUpdated" && x.EntityId == "site") && !text.Contains("冪等検査") && !text.Contains("説明A") && !text.Contains("別の管理者") && !text.Contains("並行") && !text.Contains(name60) && !text.Contains("合成"), "監査に名前・説明を書かない（SiteSettingsUpdated・EntityId=site）");
        var (ca2, _) = await h.Login(admin);
        Check((await ca2.Get($"/api/ui/events/{eventId}/audit")).Body == auditBefore, "イベント別の監査ログにサイト設定の変更が混ざらない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・ログ ----------------------------------------------
        var (cd, _) = await h.Login(admin);
        string Json() => JsonSerializer.Serialize(Req(Ver((cd.Get(Editor).GetAwaiter().GetResult()).Json()), "境界", ""));
        snapshot = await RoleChecks.All(h);
        Check((await cd.Send(HttpMethod.Post, Save, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await cd.Send(HttpMethod.Post, Save + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(SiteSettingsEditEndpoints.BodyLimit == 4 * 1024 && (await cd.Send(HttpMethod.Post, Save, new string('x', SiteSettingsEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（4KiB）超は413");
        Check((await cd.Send(HttpMethod.Put, Save, Json())).Code == 405 && (await cd.Send(HttpMethod.Delete, Save, sendOrigin: true)).Code == 405 && (await cd.Send(HttpMethod.Post, Editor, Json())).Code == 405 && (await cd.Send(HttpMethod.Post, Site, Json())).Code == 405, "許可されないmethodは405");
        Check((await cd.Http.PostAsync(Save, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("synthetic-failure") && !h.Logs.Text.Contains("冪等検査"), "ログへ入力値を出さない");
        Check(await RoleChecks.Fp(h, "SiteStates") == accountSiteBefore, "ここまでSiteStatesは不変");
        Check((await ca.Post(Save, Req(Ver((await ca.Get(Editor)).Json()), Sentinel, ""))).Code == 200 && !h.Logs.Text.Contains(Sentinel), "保存した値をログへ出さない");

        // demoに存在しないこと（登録は MapSemEventCreation 経由だけ・Program.cs に現れない）は静的検査（scripts/authentication-source-checks.py）で確認する。
    }

    // 送信記録の保持日数（deliveryRetentionDays）。権限・範囲・版・冪等・旧本文互換・監査（値変更時のみ・値は書かない）・公開GETに出ない。
    static async Task RunRetentionAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "sd-admin"); var general = await h.SeedUser("sd-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var anon = h.NewClient();
        Dictionary<string, object?> R(long expected, object? days, string? op = null) { var r = Req(expected, "保持検査", "", op); r["deliveryRetentionDays"] = days; return r; }
        static int Days(Resp r) => r.Json().GetProperty("deliveryRetentionDays").GetInt32();
        async Task<int> Stored() => await h.Db(d => d.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.DeliveryRetentionDays).SingleAsync());
        async Task<List<string>> RetentionAudits() => await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "DeliveryRetentionChanged").Select(x => x.Id).ToListAsync());
        async Task<int> AllAudits() => await h.Db(d => d.Audits.AsNoTracking().CountAsync());

        // 権限：未認証401・一般403は入力検査（400）より先。何も書かない。
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Save, R(0, 30))).Code == 401 && (await cg.Post(Save, R(0, 30))).Code == 403 && (await cg.Post(Save, R(0, "x"))).Code == 403, "未認証401・一般403（保持日数の入力検査より先）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "権限で拒否したら何も書かない");

        // 範囲・型：-2・小数・指数・文字列・null・真偽・int超過は400 deliveryRetentionDays。入力を反響しない。何も書かない。
        var badValues = new (string Label, string Json)[] { ("-2", "-2"), ("小数", "1.5"), ("小数の整数値", "30.0"), ("指数", "1e2"), ("文字列", "\"30\""), ("null", "null"), ("真偽", "true"), ("int超過", "2147483648"), ("非常に大きい", "99999999999999999999"), ("配列", "[30]") };
        foreach (var (label, json) in badValues)
        {
            var r = await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"保持検査\",\"description\":\"\",\"deliveryRetentionDays\":" + json + "}");
            Check(r.Code == 400 && Code(r) == "deliveryRetentionDays" && (json.Length < 4 || !r.Body.Contains(json.Trim('"'))), $"保持日数 {label} は400 deliveryRetentionDays（入力を反響しない）。実際：{r.Code} {Code(r)}");
        }
        var dup = await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"保持検査\",\"description\":\"\",\"deliveryRetentionDays\":1,\"deliveryRetentionDays\":2}");
        Check(dup.Code == 400 && Code(dup) == "body", "保持日数の重複は400 body");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "範囲外・型違いでは何も書かない");

        // 旧本文（項目なし）：行なしは既定90でINSERT。保持日数の監査は出ない。
        var legacy = await ca.Post(Save, Req(0, "旧本文", ""));
        Check(legacy.Code == 200 && Days(legacy) == 90 && await Stored() == 90 && (await RetentionAudits()).Count == 0, "旧本文（項目なし）は既定90のまま・保持日数の監査なし");

        // 値の変更：監査は値が変わったときだけ（同じコミット）。値は書かない。
        var auditsBefore = await AllAudits();
        var setUnlimited = await ca.Post(Save, R(1, -1));
        Check(setUnlimited.Code == 200 && Days(setUnlimited) == -1 && Ver(setUnlimited.Json()) == 2 && await Stored() == -1, "-1（無制限）を保存できる");
        Check(await AllAudits() == auditsBefore + 2 && (await RetentionAudits()).Count == 1, "値が変わると SiteSettingsUpdated と DeliveryRetentionChanged の2件");
        var same = await ca.Post(Save, R(2, -1));
        Check(same.Code == 200 && Ver(same.Json()) == 3 && (await RetentionAudits()).Count == 1, "同じ値なら版は進むが DeliveryRetentionChanged は増えない");
        foreach (var (v, expect) in new[] { (0, 4L), (1, 5L), (2147483647, 6L) })
        {
            var r = await ca.Post(Save, R(expect - 1, v));
            Check(r.Code == 200 && Days(r) == v && await Stored() == v, $"保持日数 {v} を保存できる（0＝残さない・int.MaxValue）");
        }
        Check((await RetentionAudits()).Count == 4, "値が変わった回数（-1,0,1,int.MaxValue）だけ DeliveryRetentionChanged");
        var legacyKeep = await ca.Post(Save, Req(6, "旧本文2", "説明"));
        Check(legacyKeep.Code == 200 && Days(legacyKeep) == int.MaxValue && await Stored() == int.MaxValue && (await RetentionAudits()).Count == 4, "旧本文は現在値を保つ（上書きしない・監査も増えない）");

        // 読取：編集用は値を返し、公開用は返さない。
        var editor = await ca.Get(Editor); var pub = await cg.Get(Site);
        Check(editor.Code == 200 && Days(editor) == int.MaxValue && pub.Code == 200 && !pub.Body.Contains("etention") && pub.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["description", "name"]), "編集用は保持日数を返し、公開用 /api/ui/site は返さない");
        Check((await cg.Get(Editor)).Code == 403, "一般は編集用の読取が403（値を見せない）");

        // 版競合：古い版は409 siteVersion。値も監査も変わらない。
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Save, R(1, 7));
        Check(stale.Code == 409 && Code(stale) == "siteVersion" && await Stored() == int.MaxValue && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "古い版の保存は409 siteVersion・値は変わらない");

        // 冪等：同じ操作番号・同じ内容の再送は200で再適用なし。値だけ違えば409 operationId。
        var op = Guid.NewGuid().ToString();
        var first = await ca.Post(Save, R(7, 30, op));
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Save, R(7, 30, op));
        Check(first.Code == 200 && replay.Code == 200 && replay.Body == first.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ値の再送は200で同じ状態・何も書かない");
        var otherValue = await ca.Post(Save, R(7, 31, op));
        var withoutField = await ca.Post(Save, Req(7, "保持検査", "", op));
        Check(otherValue.Code == 409 && Code(otherValue) == "operationId" && withoutField.Code == 409 && Code(withoutField) == "operationId" && await Stored() == 30 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で値違い・項目有無違いは409 operationId・値は変わらない");

        // 監査に値を書かない・冪等照合の範囲（sst:）と衝突しない。
        var rows = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "DeliveryRetentionChanged" || x.Action == "SiteSettingsUpdated").ToListAsync());
        var retentionRows = rows.Where(x => x.Action == "DeliveryRetentionChanged").ToList();
        var text = string.Join("\n", retentionRows.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(retentionRows.Count == 5 && retentionRows.All(x => x.EntityId == "site" && x.ActorId == admin.Id && x.Id.StartsWith("ssr:") && !x.Id.StartsWith("sst:")) && !text.Contains("2147483647"), "DeliveryRetentionChanged は EntityId=site・Idは ssr: で、値を含まない（5回の変更）");
        Check(rows.Count(x => x.Action == "SiteSettingsUpdated") == (int)Ver((await ca.Get(Editor)).Json()), "SiteSettingsUpdated は保存の数（版）と一致");
    }

    // 日次ダイジェストの送信時刻（dailyDigestHourJst。T50）。権限・範囲・型・旧本文互換・値変更時のみの監査（値は書かない）・公開GETに出ない。
    static async Task RunDigestHourAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "sh-admin"); var general = await h.SeedUser("sh-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var anon = h.NewClient();
        Dictionary<string, object?> R(long expected, object? hour, string? op = null) { var r = Req(expected, "送信時刻検査", "", op); r["dailyDigestHourJst"] = hour; return r; }
        static int Hour(Resp r) => r.Json().GetProperty("dailyDigestHourJst").GetInt32();
        async Task<int> Stored() => await h.Db(d => d.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.DailyDigestHourJst).SingleAsync());
        async Task<List<string>> HourAudits() => await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "DailyDigestHourChanged").Select(x => x.Id).ToListAsync());

        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Save, R(0, 9))).Code == 401 && (await cg.Post(Save, R(0, 9))).Code == 403 && (await cg.Post(Save, R(0, "x"))).Code == 403, "未認証401・一般403（送信時刻の入力検査より先）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "権限で拒否したら何も書かない");

        var bad = new (string Label, string Json)[] { ("-1", "-1"), ("24", "24"), ("小数", "9.5"), ("小数の整数値", "9.0"), ("指数", "1e1"), ("文字列", "\"9\""), ("null", "null"), ("真偽", "true") };
        foreach (var (label, json) in bad)
        {
            var r = await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"name\":\"送信時刻検査\",\"description\":\"\",\"dailyDigestHourJst\":" + json + "}");
            Check(r.Code == 400 && Code(r) == "dailyDigestHourJst" && (json.Length < 3 || !r.Body.Contains(json.Trim('"'))), $"送信時刻 {label} は400 dailyDigestHourJst（入力を反響しない）。実際：{r.Code}");
        }
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "不正な送信時刻では何も書かない");

        // 旧本文（項目なし）：行なしは既定8でINSERT。送信時刻の監査は出ない。
        var legacy = await ca.Post(Save, Req(0, "送信時刻検査", ""));
        Check(legacy.Code == 200 && Hour(legacy) == 8 && await Stored() == 8 && (await HourAudits()).Count == 0, "旧本文（項目なし）は既定8のまま・送信時刻の監査なし");
        var first = await ca.Post(Save, R(1, 9));
        Check(first.Code == 200 && Hour(first) == 9 && await Stored() == 9 && (await HourAudits()).Count == 1, "9時に変えると保存され、DailyDigestHourChanged が1件");
        var same = await ca.Post(Save, R(2, 9));
        Check(same.Code == 200 && Hour(same) == 9 && (await HourAudits()).Count == 1, "同じ値なら版は進むが DailyDigestHourChanged は増えない");
        var keep = await ca.Post(Save, Req(3, "送信時刻検査", ""));
        Check(keep.Code == 200 && Hour(keep) == 9 && await Stored() == 9, "項目のない本文は現在値（9）を保つ");
        foreach (var v in new[] { 0, 23, 8 })
        {
            var cur = Ver((await ca.Get(Editor)).Json());
            var r = await ca.Post(Save, R(cur, v));
            Check(r.Code == 200 && Hour(r) == v && await Stored() == v, $"送信時刻 {v} を保存できる");
        }
        Check((await HourAudits()).Count == 4, "値が変わった回数（9,0,23,8）だけ DailyDigestHourChanged");
        var editor = await ca.Get(Editor); var pub = await ca.Get("/api/ui/site");

        // 分（dailyDigestMinuteJst）。時とセットで送る。0〜59、型は整数のみ。分だけ変えても監査が1件。
        Dictionary<string, object?> RM(long expected, object? hour, object? minute) { var q = R(expected, hour); q["dailyDigestMinuteJst"] = minute; return q; }
        foreach (var (label, json) in new (string, string)[] { ("-1", "-1"), ("60", "60"), ("小数", "30.5"), ("文字列", "\"30\""), ("null", "null") })
        {
            var cur = Ver((await ca.Get(Editor)).Json());
            var r = await ca.Send(HttpMethod.Post, Save, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":" + cur + ",\"name\":\"送信時刻検査\",\"description\":\"\",\"dailyDigestHourJst\":8,\"dailyDigestMinuteJst\":" + json + "}");
            Check(r.Code == 400 && Code(r) == "dailyDigestMinuteJst", $"送信の分 {label} は400 dailyDigestMinuteJst。実際：{r.Code}");
        }
        var onlyMinute = Req(Ver((await ca.Get(Editor)).Json()), "送信時刻検査", ""); onlyMinute["dailyDigestMinuteJst"] = 15;
        Check((await ca.Post(Save, onlyMinute)).Code == 400, "分だけの本文（時なし）は400");
        var hourBefore = (await HourAudits()).Count;
        var m30 = await ca.Post(Save, RM(Ver((await ca.Get(Editor)).Json()), 8, 30));
        var minuteStored = await h.Db(d => d.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.DailyDigestMinuteJst).SingleAsync());
        Check(m30.Code == 200 && m30.Json().GetProperty("dailyDigestMinuteJst").GetInt32() == 30 && minuteStored == 30 && (await HourAudits()).Count == hourBefore + 1, "8:30にすると分も保存され、DailyDigestHourChanged が1件増える");
        var keepMin = await ca.Post(Save, R(Ver((await ca.Get(Editor)).Json()), 8));
        Check(keepMin.Code == 200 && keepMin.Json().GetProperty("dailyDigestMinuteJst").GetInt32() == 30, "分のない本文（時だけ）は現在の分（30）を保つ");
        var back = await ca.Post(Save, RM(Ver((await ca.Get(Editor)).Json()), 8, 0));
        Check(back.Code == 200 && back.Json().GetProperty("dailyDigestMinuteJst").GetInt32() == 0, "8:00に戻せる");
        editor = await ca.Get(Editor); pub = await ca.Get("/api/ui/site");
        Check(editor.Code == 200 && Hour(editor) == 8 && !pub.Body.Contains("Digest"), "編集用GETに出て、公開のサイト情報には出ない");
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "DailyDigestHourChanged").ToListAsync());
        Check(audits.All(x => x.EntityId == "site" && x.ActorId == admin.Id && x.Id.StartsWith("ssh:") && !x.Id.StartsWith("sst:") && x.Detail is null), "監査は操作の事実だけ（値は書かない）");
    }

    // 途中失敗の巻き戻し（トリガー注入）。行なし（INSERT）と行あり（UPDATE）の両方。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "sr-admin"); var (c, _) = await h.Login(admin);
        async Task<Resp> Post(long expected, string name) => await c.Post(Save, Req(expected, name, "巻き戻し検査"));
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));

        foreach (var (table, kind, name) in new[] { ("Audits", "INSERT", "s_fail_audit_insert"), ("ServiceSettings", "INSERT", "s_fail_site_insert") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await Post(0, "失敗");
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行なしで{table}の{kind}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await Drop(name);
        }
        Check((await Post(0, "成功")).Code == 200, "失敗は記録を残さず、同じ操作を保存し直せる");
        foreach (var (table, kind, name) in new[] { ("Audits", "INSERT", "s_fail_audit_update"), ("ServiceSettings", "UPDATE", "s_fail_site_update") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await Post(1, "失敗2");
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行ありで{table}の{kind}が失敗すると500で全テーブル不変（更新済みの行も巻き戻す）");
            await Drop(name);
        }
        var ok = await Post(1, "成功2");
        Check(ok.Code == 200 && Ver(ok.Json()) == 2, "失敗後に同じ版で保存し直せる（版は1つしか進まない）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.SiteSettingsUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "sl-a"); var b = await RoleChecks.Admin(limited, "sl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Save, Req(i, "流量" + i, ""))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Save, Req(3, "別の利用者", ""))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Save, Req(4, "窓が過ぎた", ""))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().SiteSettingsUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "sl-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Save, Req(i, "IP" + i, ""))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
        // 読取の流量制限（製品の固定窓180/分・AddSemEventReads）。
        await using (var product = await Harness.StartAsync(productReadLimit: true))
        {
            var a = await RoleChecks.Admin(product, "sl-read"); var (c, _) = await product.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 185; i++) codes.Add((await c.Get(Site)).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "公開用の読取は製品の読取流量制限（180回/分）に従う。実際の429の数：" + codes.Count(x => x == 429));
        }
    }
}
