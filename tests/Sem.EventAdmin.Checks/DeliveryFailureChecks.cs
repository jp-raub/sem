#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
using Sem.Web.Core;
using static Checks;

/// <summary>
/// メール・Pushの送信失敗の読取API（GET /api/ui/admin/delivery-failures。読み取りだけ・移行なし）の検査。実HTTP経路・合成DB。
/// 全体管理者だけ（それ以外は404・未認証401）、7種類の失敗／期限切れの件数、直近10件の並びと固定語の理由、宛先・本文・値を出さないこと、読取で何も書かないことを確認する。
/// </summary>
static class DeliveryFailureChecks
{
    const string Route = "/api/ui/admin/delivery-failures";
    const string Sentinel = "SENTINEL-DELIVERY-FAILURE-7c1e";
    const long T = 1_800_000_000;

    static string Hex64(string seed) => (seed + new string('0', 64))[..64];

    static async Task Insert(Harness h, params string[] statements) => await h.Db(async d =>
    {
        await d.Database.OpenConnectionAsync();
        try
        {
            await d.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF"); // 検査用の合成行だけ（宛先・操作記録の実体は不要）
            foreach (var s in statements) await d.Database.ExecuteSqlRawAsync(s);
        }
        finally { await d.Database.CloseConnectionAsync(); }
    });

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "df-admin"); var general = await h.SeedUser("df-general"); var manager = await h.SeedUser("df-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "送信失敗の検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：未認証401・限定Cookie403・一般／担当管理者は404（同じ本文でキーを漏らさない）。拒否では何も書かない ----
        var before = await RoleChecks.All(h);
        Check((await anon.Get(Route)).Code == 401, "未認証は401");
        var limited = h.NewClient();
        Check((await limited.Get($"/test/limited-cookie/enrollment/{admin.Id}")).Code == 200, "（前提）限定Cookie");
        limited.ResetCsrf();
        Check((await limited.Get(Route)).Code == 403, "限定Cookieは403");
        var denied = new[] { await cg.Get(Route), await cm.Get(Route) };
        Check(denied.All(r => r.Code == 404) && denied[0].Body == denied[1].Body && !denied.Any(r => r.Body.Contains("counts") || r.Body.Contains("recent")), "一般・担当管理者（全体管理者でない）は404で、本文は同一・キーを含まない");
        Check((await ca.Get(Route + "?x=1")).Code == 400, "クエリ文字列は400");
        Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "認可の拒否・入力の拒否では何も書かない");

        // ---- 記録が空：7種類すべて0件・直近なし ----
        var empty = await ca.Get(Route);
        Check(empty.Code == 200 && empty.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && empty.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["counts", "recent", "sentRecent"]), "全体管理者は200（no-store・キーはcountsとrecentだけ）");
        var kinds = new[] { "push-manual", "push-event", "mail-business", "mail-digest", "mail-event", "mail-rollback", "mail-manual" };
        Check(empty.Json().GetProperty("counts").EnumerateArray().Select(x => x.GetProperty("kind").GetString()).SequenceEqual(kinds) &&
              empty.Json().GetProperty("counts").EnumerateArray().All(x => x.GetProperty("failed").GetInt32() == 0 && x.GetProperty("expired").GetInt32() == 0 && x.GetProperty("sent").GetInt32() == 0) && empty.Json().GetProperty("recent").GetArrayLength() == 0 && empty.Json().GetProperty("sentRecent").GetArrayLength() == 0, "記録が無ければ7種類すべて0件・直近は空");

        // ---- 失敗・期限切れの記録（合成）----
        string Push(string id, string state, string reason, long expires, long due, string? accepted = null) =>
            $"INSERT INTO \"ManualNotificationPushDeliveries\" (\"Id\",\"RecipientId\",\"DeviceId\",\"BindingFingerprint\",\"ExpiresAt\",\"DueAt\",\"State\",\"Reason\",\"Attempts\",\"ProviderAcceptedAt\") VALUES ('{Hex64(id)}','r-{id}','d-{id}','{Hex64("f" + id)}',{expires},{due},'{state}','{reason}',1,{accepted ?? "NULL"})";
        string EPush(string id, string status, string? error, long due) =>
            $"INSERT INTO \"EventPushDeliveries\" (\"Id\",\"Attempts\",\"DeviceFingerprint\",\"DeviceId\",\"Due\",\"EntryId\",\"EventId\",\"Expires\",\"Kind\",\"RuleVersion\",\"SourceFingerprint\",\"Status\",\"UserId\",\"Error\") VALUES ('{id}',1,'fp','d-{id}','{due}','en-{id}','{eventId}',{due + 600},'PartStart',1,'sf','{status}','u-{Sentinel}',{(error is null ? "NULL" : "'" + error + "'")})";
        string Biz(string id, string status, string? error, long due, string? sentAt = null) =>
            $"INSERT INTO \"BusinessNotifications\" (\"Id\",\"Attempts\",\"CreatedAt\",\"Due\",\"EventId\",\"Kind\",\"ProtectedPayload\",\"Status\",\"UserId\",\"Error\",\"SentAt\") VALUES ('{id}',1,'2026-12-01T00:00:00Z',{due},'{eventId}','Register','{Sentinel}-payload','{status}','u-{Sentinel}',{(error is null ? "NULL" : "'" + error + "'")},{sentAt ?? "NULL"})";
        string Digest(string id, long due, string error) => $"INSERT INTO \"DailyDigestMails\" (\"Id\",\"Day\",\"UserId\",\"Due\",\"Status\",\"Attempts\",\"Error\") VALUES ('{id}','2026-12-01','u-{id}-{Sentinel}',{due},'Failed',1,'{error}')";
        string EMail(string id, long due, string error) => $"INSERT INTO \"EventMailDeliveries\" (\"Id\",\"EventId\",\"EntryId\",\"Kind\",\"UserId\",\"SourceFingerprint\",\"RuleVersion\",\"Due\",\"Expires\",\"Status\",\"Attempts\",\"Error\") VALUES ('{id}','{eventId}','en-{id}','PartStart','u-{Sentinel}','sf',1,{due},{due + 600},'Failed',1,'{error}')";
        string Rollback(string id, long due, string error) => $"INSERT INTO \"EventRollbackMails\" (\"Id\",\"OperationId\",\"EventId\",\"UserId\",\"ChangedAt\",\"Due\",\"Expires\",\"Status\",\"Attempts\",\"Error\") VALUES ('{Hex64(id)}','op','{eventId}','u-{Sentinel}',0,{due},{due + 600},'Failed',1,'{error}')";
        string MMail(string id, long due, string error) => $"INSERT INTO \"ManualNotificationMailDeliveries\" (\"RecipientId\",\"Due\",\"Expires\",\"Status\",\"Attempts\",\"Error\") VALUES ('{id}',{due},{due + 600},'Failed',1,'{error}')";
        await Insert(h,
            Push("a", "Failed", "Permanent", T + 1000, T + 100), Push("b", "Failed", "RetryWindow", T + 1000, T + 90), Push("c", "Expired", "Expired", T + 200, T + 50), Push("d", "Accepted", "Accepted", T + 1000, T + 300, accepted: "1"), Push("e", "Suppressed", "Recipient", T + 1000, T + 300),
            EPush("e1", "Failed", "Gone", T + 110), EPush("e2", "Failed", "RetryLimit", T + 120), EPush("e3", "Failed", "Expired", T + 130), EPush("e4", "Pending", null, T + 400), EPush("e5", "Accepted", null, T + 401).Replace("'Accepted','u-", "'Pending','u-"),
            Biz("b1", "Failed", "Permanent", T + 140), Biz("b2", "Failed", "bad word 123 " + Sentinel, T + 150), Biz("b3", "Sent", null, T + 500, sentAt: "1"), Biz("b4", "Cancelled", "User", T + 501),
            Digest("g1", T + 160, "RetryLimit"), EMail("m1", T + 170, "Payload"), Rollback("r1", T + 180, "Expired"), MMail("n1", T + 190, "Permanent"));
        before = await RoleChecks.All(h);
        var res = await ca.Get(Route);
        var counts = res.Json().GetProperty("counts").EnumerateArray().ToDictionary(x => x.GetProperty("kind").GetString()!, x => $"{x.GetProperty("failed").GetInt32()}/{x.GetProperty("expired").GetInt32()}");
        Check(res.Code == 200 && counts["push-manual"] == "1/2" && counts["push-event"] == "2/1" && counts["mail-business"] == "2/0" && counts["mail-digest"] == "1/0" && counts["mail-event"] == "1/0" && counts["mail-rollback"] == "0/1" && counts["mail-manual"] == "1/0",
            "種類別の件数（失敗／期限切れ）。成功・取消・待ち中・抑止は数えない: " + string.Join(",", counts.Select(x => x.Key + "=" + x.Value)));
        var recent = res.Json().GetProperty("recent").EnumerateArray().ToArray();
        string Line(JsonElement r) => $"{r.GetProperty("at").GetString()}|{r.GetProperty("kind").GetString()}|{r.GetProperty("state").GetString()}|{r.GetProperty("reason").GetString()}";
        string At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        Check(recent.Length == 10 && Line(recent[0]) == $"{At(T + 200)}|push-manual|expired|Expired" && Line(recent[1]) == $"{At(T + 190)}|mail-manual|failed|Permanent" && Line(recent[2]) == $"{At(T + 180)}|mail-rollback|expired|Expired" &&
              Line(recent[5]) == $"{At(T + 150)}|mail-business|failed|Other" && Line(recent[7]) == $"{At(T + 130)}|push-event|expired|Expired" && Line(recent[9]) == $"{At(T + 110)}|push-event|failed|Gone",
            "直近は新しい順に最大10件（時刻・種類・状態・理由）。期限切れは期限の時刻、失敗は最後の予定時刻。固定語でない理由は Other");
        // 成功（Push＝Accepted・メール＝Sent）の件数と直近。成功の時刻は受理・送信の時刻（ここでは両方とも1）。宛先・本文は出さない。
        var sentCounts = res.Json().GetProperty("counts").EnumerateArray().ToDictionary(x => x.GetProperty("kind").GetString()!, x => x.GetProperty("sent").GetInt32());
        var sentRecent = res.Json().GetProperty("sentRecent").EnumerateArray().Select(Line).ToArray();
        Check(sentCounts["push-manual"] == 1 && sentCounts["mail-business"] == 1 && sentCounts.Where(x => x.Key != "push-manual" && x.Key != "mail-business").All(x => x.Value == 0) &&
              sentRecent.SequenceEqual([$"{At(1)}|mail-business|sent|None", $"{At(1)}|push-manual|sent|None"]),
            "成功の件数と直近（時刻・種類・sent・None）。失敗・待ち中・取消・抑止は数えない: " + string.Join(",", sentCounts.Select(x => x.Key + "=" + x.Value)) + " / " + string.Join(",", sentRecent));
        Check(res.Json().GetProperty("sentRecent").EnumerateArray().All(r => r.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["at", "kind", "reason", "state"])), "成功の各件のキーも at・kind・reason・state だけ（宛先・本文なし）");
        Check(res.Json().GetProperty("recent").EnumerateArray().All(r => r.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["at", "kind", "reason", "state"])), "直近の各件のキーは at・kind・reason・state だけ");
        Check(!res.Body.Contains(Sentinel) && !res.Body.Contains("u-") && !res.Body.Contains("payload") && !res.Body.Contains(eventId) && !res.Body.Contains("bad word"), "宛先・利用者・イベント・本文・固定語でない理由を応答へ出さない");
        // 絞り込み（種類・結果・期間・表示件数）。指定ありの応答にだけ matched（条件に合う記録の件数）が付く。件数の表（counts）は絞り込まない。
        var byKind = await ca.Get(Route + "?kind=push-event&limit=20");
        Check(byKind.Code == 200 && byKind.Json().GetProperty("recent").EnumerateArray().Select(Line).All(l => l.Contains("|push-event|")) && byKind.Json().GetProperty("recent").GetArrayLength() == 3 &&
              byKind.Json().GetProperty("sentRecent").GetArrayLength() == 0 && byKind.Json().GetProperty("matched").GetInt32() == 3 && byKind.Json().GetProperty("counts").GetArrayLength() == 7, "種類で絞り込む（履歴だけが変わり、件数の表は全体のまま。matched は条件に合う件数）");
        var byExpired = await ca.Get(Route + "?state=expired");
        Check(byExpired.Json().GetProperty("recent").EnumerateArray().All(r => r.GetProperty("state").GetString() == "expired") && byExpired.Json().GetProperty("sentRecent").GetArrayLength() == 0 && byExpired.Json().GetProperty("matched").GetInt32() == 4, "結果が期限切れの絞り込み");
        var bySent = await ca.Get(Route + "?state=sent");
        Check(bySent.Json().GetProperty("recent").GetArrayLength() == 0 && bySent.Json().GetProperty("sentRecent").GetArrayLength() == 2 && bySent.Json().GetProperty("matched").GetInt32() == 2, "結果が成功の絞り込み");
        var byFuture = await ca.Get(Route + "?from=2999-01-01&to=2999-01-31");
        Check(byFuture.Code == 200 && byFuture.Json().GetProperty("recent").GetArrayLength() == 0 && byFuture.Json().GetProperty("matched").GetInt32() == 0, "期間（日本時間の日付）で絞り込む");
        var big = await ca.Get(Route + "?limit=100");
        Check(big.Code == 200 && big.Json().GetProperty("recent").GetArrayLength() == 12, "表示件数を増やすと、10件を超えて返す");
        Check((await ca.Get(Route + "?state=x")).Code == 400 && (await ca.Get(Route + "?limit=7")).Code == 400 && (await ca.Get(Route + "?kind=x")).Code == 400 && (await ca.Get(Route + "?from=2026-1-1")).Code == 400 &&
              (await ca.Get(Route + "?from=2026-02-01&to=2026-01-01")).Code == 400 && (await ca.Get(Route + "?kind=push-event&kind=mail-event")).Code == 400, "不正な絞り込み（未知の値・範囲外の件数・日付の形式・期間の逆転・重複）は400");
        Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "読取では何も書かない");

        // 並べ替えの安定：同じ時刻なら種類順。11件目以降は落ちる。
        await Insert(h, Digest("g2", T + 190, "Permanent"));
        var tie = (await ca.Get(Route)).Json().GetProperty("recent").EnumerateArray().ToArray();
        Check(tie.Length == 10 && tie[1].GetProperty("kind").GetString() == "mail-digest" && tie[2].GetProperty("kind").GetString() == "mail-manual", "同じ時刻の記録は種類名の順で安定して並ぶ（mail-digest → mail-manual）");
    }
}
