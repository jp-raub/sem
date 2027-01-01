using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// WP08-B：本人宛メッセージの既読保存API。合成データ・一時SQLite・loopback HTTPS・偽の時計。実HTTP経路（境界→通常セッション→保存→既存の読取API）を通す。
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); checks++; }
const string Unread = "/api/ui/messages/unread", List = "/api/ui/messages";
const string TitleSentinel = "SENTINEL-TITLE-MSGREAD-7d2a", BodySentinel = "SENTINEL-BODY-MSGREAD-7d2a";
string Read(string id) => $"/api/ui/messages/{Uri.EscapeDataString(id)}/read";

await using var h = await Harness.StartAsync();
var t0 = h.Clock.Now.ToUnixTimeSeconds();

async Task AddMessages(string userId, string prefix, int count, long? readAt = null) => await h.Db(async d =>
{
    for (var n = 1; n <= count; n++)
        d.Messages.Add(new Message { Id = $"{prefix}{n}", UserId = userId, Title = $"{TitleSentinel}-{prefix}{n}", Body = $"{BodySentinel}-{prefix}{n}", Created = 1_900_000_000 + n, ReadAt = readAt });
    await d.SaveChangesAsync();
});
async Task<long?> ReadAt(string id) => await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Id == id).Select(m => m.ReadAt).SingleAsync());
async Task<int> UnreadCount(Client c) => (await c.Get(Unread)).Json().GetProperty("count").GetInt32();
// Messages 以外の全表の内容ハッシュ（表ごと）。既読保存が他の表を変えないことを確認する。
async Task<Dictionary<string, string>> TableHashes(bool includeMessages) => await h.Db(async d =>
{
    var result = new Dictionary<string, string>();
    var connection = (SqliteConnection)d.Database.GetDbConnection();
    await connection.OpenAsync();
    try
    {
        var tables = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) tables.Add(r.GetString(0));
        }
        foreach (var t in tables.Where(t => includeMessages || t != "Messages"))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\"";
            using var r = await cmd.ExecuteReaderAsync();
            var sb = new StringBuilder();
            while (await r.ReadAsync()) { for (var i = 0; i < r.FieldCount; i++) sb.Append(r.IsDBNull(i) ? "∅" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : r.GetValue(i)).Append('\u001f'); sb.Append('\n'); }
            result[t] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
    }
    finally { await connection.CloseAsync(); }
    return result;
});
async Task<string> MessagesDump() => await h.Db(async d => JsonSerializer.Serialize(await d.Messages.AsNoTracking().OrderBy(m => m.Id).ToListAsync()));

// ---- 認証：未認証・限定Cookie・失効 ------------------------------------------------------------
var alice = await h.SeedUser("alice");
var bob = await h.SeedUser("bob");
await AddMessages(alice.Id, "a", 5);
await AddMessages(bob.Id, "b", 3);
await h.Db(async d => { d.Messages.Add(new Message { Id = "a-done", UserId = alice.Id, Title = "既読済み", Body = "既読済み本文", Created = 1_900_000_100, ReadAt = 1234 }); await d.SaveChangesAsync(); });
var initial = await MessagesDump();
var anon = h.NewClient();
Check((await anon.Post(Read("a1"), new { })).Code == 401, "未認証の既読保存は401");
foreach (var kind in new[] { "enrollment", "recovery", "setup" })
{
    var limited = h.NewClient();
    Check((await limited.Get($"/test/limited-cookie/{kind}/{alice.Id}")).Code == 200, "限定Cookie準備 " + kind);
    limited.ResetCsrf();
    Check((await limited.Post(Read("a1"), new { })).Code == 403, "限定Cookie(" + kind + ")の既読保存は403");
}
var carolSeed = await h.SeedUser("carol");
await AddMessages(carolSeed.Id, "c", 1);
var (carol, carolSession) = await h.Login(carolSeed);
Check((await carol.Get(Unread)).Code == 200, "通常セッションは未読数を読める");
await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(carolSession), UserId = carolSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
Check((await carol.Post(Read("c1"), new { })).Code == 401 && await ReadAt("c1") is null, "失効後の既読保存は401で何も書かない");
var dave = await h.SeedUser("dave"); await AddMessages(dave.Id, "d", 1); var (daveClient, _) = await h.Login(dave);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == dave.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
Check((await daveClient.Post(Read("d1"), new { })).Code == 401 && await ReadAt("d1") is null, "SecurityStamp変更後は拒否し何も書かない");
var erin = await h.SeedUser("erin"); await AddMessages(erin.Id, "e", 1); var (erinClient, _) = await h.Login(erin);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == erin.Id); u.Enabled = false; await d.SaveChangesAsync(); });
Check((await erinClient.Post(Read("e1"), new { })).Code == 401 && await ReadAt("e1") is null, "無効化された利用者は拒否");
Check(await ReadAt("a1") is null && await ReadAt("b1") is null, "（前提）拒否された要求で既読は付かない");

// ---- 正常系：未読→既読、既存の読取APIへ反映、他の表は不変 ------------------------------------------------
var (a, _) = await h.Login(alice);
var (b, _) = await h.Login(bob);
Check(await UnreadCount(a) == 5 && await UnreadCount(b) == 3, "（前提）未読数 本人5・他人3");
var others = await TableHashes(false);
var beforeMsgs = await MessagesDump();
var ok = await a.Post(Read("a1"), new { });
Check(ok.Code == 200 && ok.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["read", "unread"]) && ok.Json().GetProperty("read").GetBoolean() && ok.Json().GetProperty("unread").GetInt32() == 4, "初回は200・{read:true, unread:4}だけ");
Check(await ReadAt("a1") == t0, "ReadAtは偽の時計の現在時刻（Unix秒＝Createdと同じ単位）");
Check(await UnreadCount(a) == 4, "既存の未読数APIへ反映（5→4）");
var listed = (await a.Get(List)).Json().GetProperty("messages").EnumerateArray().ToDictionary(m => m.GetProperty("id").GetString()!, m => m.GetProperty("isRead").GetBoolean());
Check(listed["a1"] && !listed["a2"] && listed["a-done"], "一覧DTOの既読表示へ反映（a1既読・a2未読）");
Check((await a.Get(List + "/a1")).Json().GetProperty("isRead").GetBoolean() && !(await a.Get(List + "/a2")).Json().GetProperty("isRead").GetBoolean(), "本文DTOの既読表示へ反映");
Check(others.SequenceEqual(await TableHashes(false)), "Messages以外の全表（Audits含む）は不変");
var afterMsgs = JsonSerializer.Deserialize<JsonElement>(await MessagesDump()).EnumerateArray().ToArray();
var beforeArr = JsonSerializer.Deserialize<JsonElement>(beforeMsgs).EnumerateArray().ToArray();
Check(afterMsgs.Zip(beforeArr).Count(p => p.First.GetRawText() != p.Second.GetRawText()) == 1 && afterMsgs.Single(m => m.GetProperty("Id").GetString() == "a1").GetProperty("Title").GetString() == $"{TitleSentinel}-a1", "変わった行は対象の1件だけで、件名・本文・作成時刻は不変");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "監査（Audits）へは書かない");
Check((await a.Http.PostAsync(Read("a2"), null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");

// ---- 冪等：再送・既読済み・最初の既読時刻を保持 ----------------------------------------------------------
h.Clock.Advance(TimeSpan.FromHours(1));
var again = await a.Post(Read("a1"), new { });
Check(again.Code == 200 && again.Json().GetProperty("unread").GetInt32() == 4 && await ReadAt("a1") == t0, "再送は200で、最初の既読時刻を上書きしない");
var preRead = await a.Post(Read("a-done"), new { });
Check(preRead.Code == 200 && await ReadAt("a-done") == 1234 && preRead.Json().GetProperty("unread").GetInt32() == 4, "既読済みのメッセージも200・時刻不変");

// ---- IDOR・存在しないID・不正ID ------------------------------------------------------------------
var bobBefore = await MessagesDump();
var idor = await a.Post(Read("b1"), new { });
var missing = await a.Post(Read("no-such-message"), new { });
Check(idor.Code == 404 && missing.Code == 404 && idor.Body == missing.Body, "他人宛のIDは存在しないIDと同じ404（本文も同一）");
Check(await ReadAt("b1") is null && await UnreadCount(b) == 3, "他人のReadAt・未読数は変わらない");
foreach (var bad in new[] { new string('x', 129), "A1", "a1 ", "..x", "a1/../b1", "%00", "b1" })
{
    var r = await a.Post(Read(bad), new { });
    Check(r.Code == 404 && r.Body == missing.Body, "不正・別人・大小違いのID「" + (bad.Length > 20 ? "長いID" : bad) + "」は同じ404");
}
var rawDot = await a.Http.PostAsync("/api/ui/messages//read", null);
Check((int)rawDot.StatusCode is 404 or 400 or 405 or 415, "空IDの経路は成立しない");
Check((await b.Post(Read("a3"), new { })).Code == 404 && await ReadAt("a3") is null, "逆方向（他人がa3）も404で不変");
Check(bobBefore == await MessagesDump(), "IDOR試行で他人を含む全メッセージは不変");
var ownBody = (await b.Post(Read("b1"), new { })).Json();
Check(await ReadAt("b1") == t0 + 3600 && ownBody.GetProperty("unread").GetInt32() == 2, "他人の保存は自分の分だけ（bの時刻は保存時の時計）");
Check(await UnreadCount(a) == 4, "他人の既読は本人の未読数に影響しない");

// ---- 同時リクエスト：最初の1件の時刻が保持される ---------------------------------------------------------
var hana = await h.SeedUser("hana"); await AddMessages(hana.Id, "h", 5);
var (hc, _) = await h.Login(hana);
await hc.Csrf();
for (var round = 1; round <= 5; round++)
{
    var id = "h" + round;
    var stamp = h.Clock.Now.ToUnixTimeSeconds();
    var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => hc.Post(Read(id), new { })));
    Check(results.All(r => r.Code == 200) && await ReadAt(id) == stamp, $"同時8件（{round}回目）は全て200で、既読時刻は1つ");
    h.Clock.Advance(TimeSpan.FromMinutes(5));
    Check((await hc.Post(Read(id), new { })).Code == 200 && await ReadAt(id) == stamp, "時計が進んだ後の再送でも最初の時刻を保持");
    Check(await UnreadCount(hc) == 5 - round, "同時要求の後も未読数は1つ分だけ減る（" + (5 - round) + "）");
}

// ---- 未読へ戻す・一括既読の入口が無い --------------------------------------------------------------------
var snap = await MessagesDump();
foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
    Check((int)(await a.Send(method, Read("a1"), "{}")).Code is 404 or 405, method + " は未対応（未読へ戻せない）");
foreach (var path in new[] { "/api/ui/messages/a2/unread", "/api/ui/messages/a2/read/undo", "/api/ui/messages/read-all", "/api/ui/messages/read", "/api/ui/messages", "/api/ui/messages/unread", "/api/ui/messages/a2" })
    Check((int)(await a.Send(HttpMethod.Post, path, "{}")).Code is 404 or 405, "別の書込パスは無い " + path);
Check(snap == await MessagesDump(), "未対応の入口で何も変わらない");

// ---- 境界：CSRF・Origin・クエリ・本文・Content-Type ---------------------------------------------------
Check((await a.Send(HttpMethod.Post, Read("a2"), "{}", csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{}", csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{}", origin: "https://evil.invalid")).Code == 403, "別Originは403");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{}", sendOrigin: false)).Code == 403, "Origin無しは403");
Check((await a.Send(HttpMethod.Post, Read("a2") + "?x=1", "{}")).Code == 400, "クエリ文字列は400");
Check((await a.Send(HttpMethod.Post, Read("a2") + "?userId=" + bob.Id, "{}")).Code == 400, "別ユーザー指定のクエリは400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{}", contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
Check((await a.Send(HttpMethod.Post, Read("a2"), new string('x', 1025))).Code == 413, "本文1KiB超は413");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{")).Code == 400, "不正JSONは400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "")).Code == 400, "空の本文は400（クライアントは{}を送る）");
Check((await a.Send(HttpMethod.Post, Read("a2"), "[]")).Code == 400, "配列ルートは400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{\"userId\":\"" + bob.Id + "\"}")).Code == 400, "本文にuserIdを含めると400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{\"readAt\":1}")).Code == 400, "本文にreadAtを含めると400");
Check((await a.Send(HttpMethod.Post, Read("a2"), "{\"read\":false}")).Code == 400, "本文に未読化の指示を含めると400");
Check((await a.Send(HttpMethod.Get, Read("a2"), sendOrigin: false, csrfHeader: false)).Code == 405, "既読の経路はGETで405");
Check(await ReadAt("a2") is null && snap == await MessagesDump(), "境界で拒否された要求は何も書かない");
var finalOk = await a.Post(Read("a2"), new { });
Check(finalOk.Code == 200 && await ReadAt("a2") == h.Clock.Now.ToUnixTimeSeconds(), "（前提）境界検査後も通常の経路は生きている");

// ---- 削除：受信箱の通知は本人が削除しない限り残る（通知の要件・QNT23の訂正） ---------------------------------------
string Del(string id) => $"/api/ui/messages/{Uri.EscapeDataString(id)}/delete";
await AddMessages(alice.Id, "z", 4);
Check((await anon.Post(Del("z1"), new { })).Code == 401 && await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z1")), "未認証の削除は401で何も消さない");
var delOthers = await TableHashes(false);
var bobRows = await h.Db(d => d.Messages.CountAsync(m => m.UserId == bob.Id));
var delIdor = await a.Post(Del("b2"), new { });
var delMissing = await a.Post(Del("no-such-message"), new { });
Check(delIdor.Code == 404 && delMissing.Code == 404 && delIdor.Body == delMissing.Body && await h.Db(d => d.Messages.AnyAsync(m => m.Id == "b2")), "他人宛・存在しないIDの削除は同じ404で何も消さない");
var zUnread = await UnreadCount(a);
var delOk = await a.Post(Del("z1"), new { });
Check(delOk.Code == 200 && delOk.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["deleted", "unread"]) && delOk.Json().GetProperty("deleted").GetBoolean() && delOk.Json().GetProperty("unread").GetInt32() == zUnread - 1, "本人宛の削除は200で、残りの未読数だけを返す");
Check(!await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z1")) && await h.Db(d => d.Messages.CountAsync(m => m.Id.StartsWith("z"))) == 3, "削除したのは指定の1件だけ");
Check(!delOk.Body.Contains(TitleSentinel) && !delOk.Body.Contains("z1") && !delOk.Body.Contains(bob.Id), "削除の応答に件名・ID・他人の情報を出さない");
Check((await a.Post(Del("z1"), new { })).Code == 404, "同じ削除の再送は404（すでに無い）");
Check((await a.Get(List)).Json().GetProperty("messages").EnumerateArray().All(m => m.GetProperty("id").GetString() != "z1") && (await a.Get(List + "/z1")).Code == 404, "削除した通知は一覧にも本文にも出ない");
Check(await h.Db(d => d.Messages.CountAsync(m => m.UserId == bob.Id)) == bobRows && delOthers.SequenceEqual(await TableHashes(false)), "他人の通知とMessages以外の全表（Audits含む）は不変");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "削除も監査（Audits）へは書かない");
Check((await a.Send(HttpMethod.Post, Del("z2"), "{\"userId\":\"" + bob.Id + "\"}")).Code == 400 && (await a.Send(HttpMethod.Post, Del("z2") + "?x=1", "{}")).Code == 400 && (await a.Send(HttpMethod.Get, Del("z2"), sendOrigin: false, csrfHeader: false)).Code == 405, "削除の境界（別ユーザー指定・クエリ・GET）は既読保存と同じ");
foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
    Check((int)(await a.Send(method, Del("z2"), "{}")).Code is 404 or 405, method + " は削除の経路に未対応");
Check(await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z2")), "拒否された削除は何も消さない");
// 管理者向けの通知で配信が未完了（Pending／Sending）のものは、送信が受信箱の本文を読むため削除させない（409）。
await h.Db(async d =>
{
    d.AdminNotificationDeliveries.Add(new AdminNotificationDelivery { MessageId = "z2", Channel = "Mail", UserId = alice.Id, Kind = "InvitationRequested", Due = 1, Expires = 9_999_999_999, Status = "Pending" });
    d.AdminNotificationDeliveries.Add(new AdminNotificationDelivery { MessageId = "z3", Channel = "Push", UserId = alice.Id, Kind = "InvitationRequested", Due = 1, Expires = 9_999_999_999, Status = "Sent" });
    await d.SaveChangesAsync();
});
Check((await a.Post(Del("z2"), new { })).Code == 409 && await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z2")), "配信が未完了の通知は409で削除しない");
Check((await a.Post(Del("z3"), new { })).Code == 200 && !await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z3")), "配信が済んだ（Sent）通知は削除できる");
await h.Db(d => d.AdminNotificationDeliveries.Where(x => x.MessageId == "z2").ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Cancelled")));
Check((await a.Post(Del("z2"), new { })).Code == 200 && !await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z2")), "配信が取り消された後は削除できる");
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_message_delete BEFORE DELETE ON Messages BEGIN SELECT RAISE(ABORT,'synthetic-delete-failure'); END;"));
var delFailed = await a.Post(Del("z4"), new { });
Check(delFailed.Code == 500 && await h.Db(d => d.Messages.AnyAsync(m => m.Id == "z4")) && !delFailed.Body.Contains("synthetic-delete-failure"), "削除の失敗は500で通知を消さず、詳細を返さない");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_message_delete;"));
Check((await a.Post(Del("z4"), new { })).Code == 200, "失敗後も同じ要求で削除できる");

// ---- ロールバック（トリガー注入） -----------------------------------------------------------------------
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_message_read BEFORE UPDATE ON Messages BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var failBefore = await MessagesDump();
var failed = await a.Post(Read("a3"), new { });
Check(failed.Code == 500 && failBefore == await MessagesDump() && await ReadAt("a3") is null, "更新の失敗は500で既読を変えない");
Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(TitleSentinel) && !failed.Body.Contains("SQLite"), "失敗の応答に例外本文・件名を出さない");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_message_read;"));
Check((await a.Post(Read("a3"), new { })).Code == 200 && await ReadAt("a3") is not null, "失敗後も同じ要求で既読にできる");

// ---- 応答・ログに件名・本文・他人の情報を出さない ------------------------------------------------------------
var leak = await a.Post(Read("a4"), new { });
Check(leak.Code == 200 && !leak.Body.Contains(TitleSentinel) && !leak.Body.Contains(BodySentinel) && !leak.Body.Contains(bob.Id) && !leak.Body.Contains("@example.invalid") && !leak.Body.Contains("a4"), "成功応答に件名・本文・ID・他人の情報を含めない");
Check(!idor.Body.Contains(TitleSentinel) && !idor.Body.Contains("b1") && !idor.Body.Contains(bob.Id), "404応答にも他人の件名・IDを含めない");
var logs = string.Join("\n", h.Logs.Lines.Where(l => !l.Contains("CREATE TRIGGER"))); // 検査自身の注入DDLは除く
Check(!logs.Contains(TitleSentinel) && !logs.Contains(BodySentinel) && !logs.Contains("synthetic-failure"), "ログへ件名・本文・失敗の詳細を出さない");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "最後まで監査（Audits）へ書かない");

// ---- 要確認通知：確認方法 View（表示で既読）・Button（確認ボタン）・None -------------------------------------------
string Confirm(string id) => $"/api/ui/messages/{Uri.EscapeDataString(id)}/confirm";
var gina = await h.SeedUser("gina"); var hank = await h.SeedUser("hank");
await h.Db(async d =>
{
    d.SessionEvents.Add(new SessionEvent { Id = "ev-confirm", Title = "合成イベント", ScheduledDate = "2026-12-20" });
    await d.SaveChangesAsync();
    foreach (var (op, mode) in new[] { ("op-view", "View"), ("op-btn", "Button"), ("op-none", "None") })
        d.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation { Id = op, EventId = "ev-confirm", ActorId = gina.Id, RequestHash = new string('a', 64), PreviewFingerprint = new string('b', 64), Subject = "件名", Body = "本文", RecipientCount = 2, AcceptedAt = t0, ConfirmMode = mode });
    await d.SaveChangesAsync();
    foreach (var (op, user) in new[] { ("op-view", gina.Id), ("op-btn", gina.Id), ("op-none", gina.Id), ("op-btn", hank.Id) })
    {
        var id = (op + "|" + user).PadRight(64, 'x')[..64];
        d.Messages.Add(new Message { Id = id, UserId = user, Title = "要確認" + op, Body = "本文", Created = 1_900_000_000 });
        d.Set<ManualNotificationRecipient>().Add(new ManualNotificationRecipient { Id = id, OperationId = op, EventId = "ev-confirm", UserId = user });
    }
    await d.SaveChangesAsync();
});
string Mid(string op, string user) => (op + "|" + user).PadRight(64, 'x')[..64];
async Task<long?> ConfirmedAt(string op, string user) { var rid = Mid(op, user); return await h.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == rid).Select(r => r.ConfirmedAt).SingleAsync()); }
var (g, _) = await h.Login(gina); var (hk, _) = await h.Login(hank);
var bodyView = (await g.Get(List + "/" + Mid("op-view", gina.Id))).Json();
Check(bodyView.GetProperty("confirm").GetString() == "view" && bodyView.GetProperty("confirmedAt").ValueKind == JsonValueKind.Null, "本文DTO：確認方法viewで未確認（confirmedAt=null）");
Check((await g.Get(List + "/" + Mid("op-none", gina.Id))).Json().GetProperty("confirm").GetString() == "none", "本文DTO：要確認でない通知はnone");
Check((await a.Get(List + "/a1")).Json().GetProperty("confirm").GetString() == "none", "本文DTO：個別通知でない通知もnone");
Check(await ConfirmedAt("op-view", gina.Id) is null, "（前提）本文を読んだだけでは確認済みにならない");
Check((await g.Post(Read(Mid("op-view", gina.Id)), new { })).Code == 200 && await ConfirmedAt("op-view", gina.Id) is not null, "確認方法viewは、既読保存と同時に確認済みになる");
Check(await ConfirmedAt("op-btn", gina.Id) is null, "viewの既読は他の通知を確認済みにしない");
Check((await g.Post(Read(Mid("op-btn", gina.Id)), new { })).Code == 200 && await ConfirmedAt("op-btn", gina.Id) is null, "確認方法buttonは、既読にしただけでは確認済みにならない");
Check((await g.Post(Read(Mid("op-none", gina.Id)), new { })).Code == 200 && await ConfirmedAt("op-none", gina.Id) is null, "確認方法noneは確認済みにならない");
Check((await g.Post(Confirm(Mid("op-none", gina.Id)), new { })).Code == 409 && await ConfirmedAt("op-none", gina.Id) is null, "確認ボタンの対象でない通知は409");
Check((await g.Post(Confirm(Mid("op-view", gina.Id)), new { })).Code == 409, "viewの通知への確認ボタンは409");
Check((await g.Post(Confirm("a1"), new { })).Code == 404, "個別通知でないメッセージは404");
Check((await g.Post(Confirm(Mid("op-btn", hank.Id)), new { })).Code == 404 && await ConfirmedAt("op-btn", hank.Id) is null, "他人宛の確認ボタンは404で何も書かない");
Check((await anon.Post(Confirm(Mid("op-btn", gina.Id)), new { })).Code == 401, "未認証の確認ボタンは401");
var hankBtn = Mid("op-btn", hank.Id);
var unreadBefore = await UnreadCount(hk);
var confirmed = await hk.Post(Confirm(Mid("op-btn", hank.Id)), new { });
Check(confirmed.Code == 200 && confirmed.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["read", "unread"]), "確認ボタンは200で{read,unread}だけ返す");
Check(await ConfirmedAt("op-btn", hank.Id) is not null && await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Id == hankBtn).Select(m => m.ReadAt).SingleAsync()) == await ConfirmedAt("op-btn", hank.Id), "確認ボタンは確認済みと既読を同時に保存する（同じ時刻）");
Check(await UnreadCount(hk) < unreadBefore || unreadBefore == 0, "確認ボタンで未読数が減る（または0のまま）");
var firstConfirmed = await ConfirmedAt("op-btn", hank.Id);
Check((await hk.Post(Confirm(Mid("op-btn", hank.Id)), new { })).Code == 200 && await ConfirmedAt("op-btn", hank.Id) == firstConfirmed, "確認ボタンの再送は冪等（最初の時刻を保つ）");
Check((await hk.Get(List + "/" + Mid("op-btn", hank.Id))).Json().GetProperty("confirmedAt").ValueKind == JsonValueKind.String, "確認後の本文DTOはconfirmedAtを返す");
Check(await ConfirmedAt("op-btn", gina.Id) is null, "他の宛先の確認状況は変わらない");

// ---- 要確認通知③：設問セット・送信時の設問・回答（最後の回答が有効）・回答一覧 -------------------------------------------
const string Sets = "/api/ui/notice-question-sets";
var ivy = await h.SeedUser("ivy"); var jun = await h.SeedUser("jun"); var kim = await h.SeedUser("kim");
await h.Db(async d =>
{
    var gu = await d.Users.SingleAsync(u => u.Id == gina.Id); gu.IsAdmin = true; // 全体管理者
    d.Set<EventAdmin>().Add(new EventAdmin { EventId = "ev-confirm", UserId = ivy.Id, GrantedAt = "2026-12-20T00:00:00Z" }); // 担当管理者（通知作成者）
    await d.SaveChangesAsync();
});
var (gq, _) = await h.Login(gina); var (iv, _) = await h.Login(ivy); var (jn, _) = await h.Login(jun); var (km, _) = await h.Login(kim);
object SetBody(string? id, string name, bool shared) => new { id, name, shared, questions = new object[] { new { text = "参加できますか", type = "YesNo", required = true }, new { text = "備考", type = "Text", required = false } } };
Check((await jn.Post(Sets, SetBody(null, "x", true))).Code == 403 && (await jn.Get(Sets)).Code == 403, "設問セットは通知作成者でないと作成も一覧もできない（403）");
Check((await anon.Post(Sets, SetBody(null, "x", true))).Code == 401, "未認証の設問セット作成は401");
var created = await gq.Post(Sets, SetBody(null, "出欠確認", true));
var setJson = created.Json().GetProperty("set");
var setId = setJson.GetProperty("id").GetString()!;
Check(created.Code == 200 && setJson.GetProperty("questions").GetArrayLength() == 2 && setJson.GetProperty("shared").GetBoolean() && setJson.GetProperty("canEdit").GetBoolean(), "全体管理者が共有セットを作成できる（設問2件）");
var privateSet = (await gq.Post(Sets, SetBody(null, "非共有", false))).Json().GetProperty("set").GetProperty("id").GetString()!;
var ivyList = (await iv.Get(Sets)).Json().GetProperty("sets").EnumerateArray().ToArray();
Check(ivyList.Any(x => x.GetProperty("id").GetString() == setId) && ivyList.All(x => x.GetProperty("id").GetString() != privateSet), "他の通知作成者には共有セットだけ見える（非共有は作成者のみ）");
Check(!ivyList.Single(x => x.GetProperty("id").GetString() == setId).GetProperty("canEdit").GetBoolean(), "共有セットでも担当管理者は編集不可（canEdit=false）");
Check((await iv.Post(Sets, SetBody(setId, "改ざん", true))).Code == 403, "共有セットの他人による更新は403");
Check((await iv.Post(Sets + "/" + setId + "/delete", new { })).Code == 403, "共有セットの他人による削除は403");
Check((await gq.Post(Sets, new { id = setId, name = "出欠確認2", shared = true, questions = new object[] { new { text = "参加できますか", type = "YesNo", required = true } } })).Json().GetProperty("set").GetProperty("questions").GetArrayLength() == 1, "作成者は更新できる（設問を全件置換）");
Check((await gq.Post(Sets, new { id = (string?)null, name = "", shared = true, questions = Array.Empty<object>() })).Code == 400, "名前が空は400");
Check((await gq.Post(Sets, new { id = (string?)null, name = "x", shared = true, questions = new object[] { new { text = "t", type = "Choice", required = true } } })).Code == 400, "設問の種類はYesNo・Textだけ（それ以外は400）");
Check((await gq.Post(Sets, new { id = (string?)null, name = "x", shared = true, questions = Array.Empty<object>(), extra = 1 })).Code == 400, "未知の項目は400");

// 送信時に操作へ固定された設問と、宛先のメッセージ
await h.Db(async d =>
{
    d.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation { Id = "op-q", EventId = "ev-confirm", ActorId = gina.Id, RequestHash = new string('c', 64), PreviewFingerprint = new string('d', 64), Subject = "件名", Body = "本文", RecipientCount = 2, AcceptedAt = t0, ConfirmMode = "Question" });
    await d.SaveChangesAsync();
    d.Set<NoticeOperationQuestion>().AddRange(new NoticeOperationQuestion { Id = "noq:1", OperationId = "op-q", Text = "参加できますか", Type = "YesNo", Required = true, SortOrder = 0 }, new NoticeOperationQuestion { Id = "noq:2", OperationId = "op-q", Text = "備考", Type = "Text", Required = false, SortOrder = 1 });
    foreach (var user in new[] { hank.Id, jun.Id })
    {
        var id = Mid("op-q", user);
        d.Messages.Add(new Message { Id = id, UserId = user, Title = "設問", Body = "本文", Created = 1_900_000_000 });
        d.Set<ManualNotificationRecipient>().Add(new ManualNotificationRecipient { Id = id, OperationId = "op-q", EventId = "ev-confirm", UserId = user });
    }
    await d.SaveChangesAsync();
});
string Ans(string op, string user) => $"/api/ui/messages/{Uri.EscapeDataString(Mid(op, user))}/answers";
var qBody = (await hk.Get(List + "/" + Mid("op-q", hank.Id))).Json();
Check(qBody.GetProperty("confirm").GetString() == "question" && qBody.GetProperty("questions").GetArrayLength() == 2 && qBody.GetProperty("confirmedAt").ValueKind == JsonValueKind.Null, "本文DTO：設問2件つき・未確認");
Check((await hk.Post(Read(Mid("op-q", hank.Id)), new { })).Code == 200 && await ConfirmedAt("op-q", hank.Id) is null, "設問の通知は既読にしても確認済みにならない");
Check((await hk.Post(Confirm(Mid("op-q", hank.Id)), new { })).Code == 409, "設問の通知に確認ボタンは使えない（409）");
var partial = await hk.Post(Ans("op-q", hank.Id), new { answers = new[] { new { questionId = "noq:2", value = "メモ" } } });
Check(partial.Code == 400 && partial.Json().GetProperty("code").GetString() == "required" && await ConfirmedAt("op-q", hank.Id) is null, "必須が未回答なら400（required）で確認済みにならない");
Check((await hk.Get(List + "/" + Mid("op-q", hank.Id))).Json().GetProperty("answers").TryGetProperty("noq:2", out var memo) && memo.GetString() == "メモ", "必須が足りなくても送った分は保存される");
var full = await hk.Post(Ans("op-q", hank.Id), new { answers = new[] { new { questionId = "noq:1", value = "YES" } } });
var firstAt = await ConfirmedAt("op-q", hank.Id);
Check(full.Code == 200 && firstAt is not null && full.Json().GetProperty("confirmedAt").ValueKind == JsonValueKind.String, "必須に回答すると確認済みになる（200）");
Check((await hk.Get(List + "/" + Mid("op-q", hank.Id))).Json().GetProperty("answers").EnumerateObject().Count() == 2, "既に送った備考と今回のYESが両方残る");
h.Clock.Advance(TimeSpan.FromMinutes(5));
var changed = await hk.Post(Ans("op-q", hank.Id), new { answers = new[] { new { questionId = "noq:1", value = "NO" } } });
Check(changed.Code == 200 && await ConfirmedAt("op-q", hank.Id) == firstAt, "回答を直しても確認済みの時刻は最初のまま");
var answerRows = (await hk.Get(List + "/" + Mid("op-q", hank.Id))).Json().GetProperty("answers");
Check(answerRows.GetProperty("noq:1").GetString() == "NO", "最後の回答が有効（YES→NO）");
Check((await hk.Post(Ans("op-q", hank.Id), new { answers = new[] { new { questionId = "noq:99", value = "x" } } })).Code == 400, "この通知にない設問は400");
Check((await hk.Post(Ans("op-q", jun.Id), new { answers = Array.Empty<object>() })).Code == 404 && await ConfirmedAt("op-q", jun.Id) is null, "他人宛への回答は404で何も書かない");
Check((await hk.Post(Ans("op-btn", hank.Id), new { answers = Array.Empty<object>() })).Code == 400 || (await hk.Post(Ans("op-btn", hank.Id), new { answers = Array.Empty<object>() })).Code == 409, "設問でない通知への回答は受け付けない");
Check((await anon.Post(Ans("op-q", hank.Id), new { answers = Array.Empty<object>() })).Code == 401, "未認証の回答は401");
Check((await hk.Post(Ans("op-q", hank.Id), new { answers = new[] { new { questionId = "noq:2", value = "x" }, new { questionId = "noq:2", value = "y" } } })).Code == 400, "同じ設問への重複回答は400");

// 回答一覧（送信者と全体管理者だけ）
const string SheetPath = "/api/ui/events/ev-confirm/notifications/manual/op-q/answers";
var sheet = await gq.Get(SheetPath);
var rows = sheet.Json().GetProperty("recipients").EnumerateArray().ToArray();
Check(sheet.Code == 200 && sheet.Json().GetProperty("confirmedCount").GetInt32() == 1 && rows.Length == 2, "回答一覧：宛先2人、確認済み1人");
Check(rows.Single(r => r.GetProperty("userId").GetString() == jun.Id).GetProperty("confirmedAt").ValueKind == JsonValueKind.Null, "回答一覧：未回答の宛先も未確認として載る（抽出できる）");
Check((await iv.Get(SheetPath)).Code == 404, "回答一覧：送信者でも全体管理者でもない作成者は404");
Check((await jn.Get(SheetPath)).Code == 404 && (await anon.Get(SheetPath)).Code == 401, "回答一覧：受信者は404、未認証は401");
Check((await gq.Get("/api/ui/events/ev-confirm/notifications/manual/op-btn/answers")).Code == 404, "回答一覧：設問つきでない通知は404");
// 削除したセットは一覧から消えるが、送信済みの設問は残る
Check((await gq.Post(Sets + "/" + setId + "/delete", new { })).Code == 200 && (await gq.Get(Sets)).Json().GetProperty("sets").EnumerateArray().All(x => x.GetProperty("id").GetString() != setId), "セットを削除すると一覧から消える");
Check((await hk.Get(List + "/" + Mid("op-q", hank.Id))).Json().GetProperty("questions").GetArrayLength() == 2, "セットを消しても送信済みの通知の設問は残る");
// 操作履歴：作成・変更・削除がそれぞれ1行、だれが・どのセットを・どうしたかだけ残る。拒否（403・400）では残らず、設問の本文も書かない。
var setAudits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.EntityId == "notice-question-set:" + setId).OrderBy(a => a.At).ThenBy(a => a.Action).ToListAsync());
Check(setAudits.Select(a => a.Action).Order().SequenceEqual(new[] { "NoticeQuestionSetCreated", "NoticeQuestionSetDeleted", "NoticeQuestionSetUpdated" }) && setAudits.All(a => a.ActorId == gina.Id && a.Detail != null && a.Detail.Contains("設問セット") && !a.Detail.Contains("参加できますか")),
    "設問セットの作成・変更・削除が操作履歴（監査）に1行ずつ残る（操作者・対象のセット・内容。設問の本文は書かない）。実際：" + string.Join(",", setAudits.Select(a => a.Action)));
Check(!(await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action.StartsWith("NoticeQuestionSet")).Select(a => a.Detail).ToListAsync())).Any(x => x != null && x.Contains("改ざん")), "拒否された操作（他人による共有セットの更新は403）では操作履歴を残さない");

// ---- 要確認通知：送付先の条件（QRC6。既存の宛先表から未確認者・未回答者を引く。migrationなし） ------------------------------------
await h.Db(async d =>
{
    foreach (var u in new[] { gina, hank, jun, kim }) d.Set<EventSpectator>().Add(new EventSpectator { EventId = "ev-confirm", UserId = u.Id, RegisteredAt = "2026-12-20T00:00:00Z", RegisteredBy = u.Id });
    await d.SaveChangesAsync();
});
async Task<string[]?> Aud(ManualAudience? a, bool admin = false) => await h.Db(d => ManualAudience.ResolveAsync(d, "ev-confirm", a, admin, CancellationToken.None));
ManualAudience? Parsed(string json) { using var doc = JsonDocument.Parse(json); return ManualAudience.Parse(doc.RootElement); }
string[] Sorted(params Seed[] u) => u.Select(x => x.Id).Order(StringComparer.Ordinal).ToArray();
Check((await Aud(null))!.SequenceEqual(Sorted(gina, hank, jun, kim)), "送付先：条件なしは参加登録者すべて（従来どおり）");
Check((await Aud(Parsed("{\"role\":\"performer\"}")))!.Length == 0 && (await Aud(Parsed("{\"role\":\"spectator\"}")))!.Length == 4, "送付先：演奏か観覧かで絞れる（演奏者なし・観覧4人）");
Check((await Aud(Parsed("{\"from\":{\"operationId\":\"op-btn\",\"state\":\"unconfirmed\"}}")))!.SequenceEqual(Sorted(gina)), "送付先：指定した通知の未確認者（ボタン確認済みの人は除く）");
Check((await Aud(Parsed("{\"from\":{\"operationId\":\"op-q\",\"state\":\"unanswered\"}}")))!.SequenceEqual(Sorted(jun)), "送付先：指定した設問つき通知の未回答者");
Check((await Aud(Parsed("{\"from\":{\"operationId\":\"op-q\",\"state\":\"unconfirmed\"}}")))!.SequenceEqual(Sorted(jun)), "送付先：設問つき通知の未確認者");
Check(await Aud(Parsed("{\"from\":{\"operationId\":\"op-none\",\"state\":\"unconfirmed\"}}")) is null && await Aud(Parsed("{\"from\":{\"operationId\":\"nope\",\"state\":\"unconfirmed\"}}")) is null, "送付先：要確認でない通知・存在しない通知は使えない");
Check(await Aud(Parsed("{\"from\":{\"operationId\":\"op-btn\",\"state\":\"unanswered\"}}")) is null, "送付先：未回答者は設問つき通知だけ");
Check((await Aud(Parsed("{\"userIds\":[\"" + kim.Id + "\",\"" + hank.Id + "\",\"nobody\"]}")))!.SequenceEqual(Sorted(hank, kim)), "送付先：個別に選ぶ（母集団にいない人は入らない）");
Check((await Aud(Parsed("{\"from\":{\"operationId\":\"op-btn\",\"state\":\"unconfirmed\"},\"userIds\":[\"" + hank.Id + "\"]}")))!.Length == 0, "送付先：条件はAND（未確認者かつ個別選択）");
Check(await Aud(Parsed("{\"scope\":\"all\"}")) is null && (await Aud(Parsed("{\"scope\":\"all\"}"), admin: true))!.Length >= 6, "送付先：全登録ユーザーは全体管理者だけ");
var ev2 = (await Aud(Parsed("{\"scope\":\"all\",\"userIds\":[\"" + ivy.Id + "\"]}"), admin: true))!;
Check(ev2.SequenceEqual(Sorted(ivy)), "送付先：全登録ユーザーからイベント外の人も個別に選べる");
Check(Parsed("{}") is null && Parsed("{\"role\":\"all\"}") is null, "送付先：何も絞らない指定は条件なし（従来と同じ正規形）");
foreach (var bad in new[] { "[]", "{\"x\":1}", "{\"role\":\"x\"}", "{\"scope\":\"all\",\"role\":\"performer\"}", "{\"role\":\"spectator\",\"partIds\":[\"p\"]}", "{\"userIds\":[\"a\",\"a\"]}", "{\"userIds\":[1]}", "{\"from\":{\"operationId\":\"o\"}}", "{\"from\":{\"operationId\":\"o\",\"state\":\"x\"}}", "{\"partIds\":\"p\"}" })
{
    var badRejected = false; try { Parsed(bad); } catch (ManualNotificationInputException) { badRejected = true; }
    Check(badRejected, "送付先：不正な指定は拒否 " + bad);
}
Check(Parsed("{\"userIds\":[\"b\",\"a\"]}")!.Canonical() == Parsed("{\"userIds\":[\"a\",\"b\"]}")!.Canonical(), "送付先：正規形はIDの並びに依らない（冪等照合）");
Check(Parsed("{\"partIds\":[\"p\"]}")!.Role == "performer", "送付先：パートを指定すると演奏者だけになる");

// ---- 流量制限（ユーザー別・IP別） -----------------------------------------------------------------------
await using (var limited = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var user = await limited.SeedUser("limit");
    await limited.Db(async d => { for (var n = 1; n <= 6; n++) d.Messages.Add(new Message { Id = "l" + n, UserId = user.Id, Title = "t", Body = "b", Created = 1_900_000_000 + n }); await d.SaveChangesAsync(); });
    var (lc, _) = await limited.Login(user);
    var codes = new List<int>();
    for (var i = 1; i <= 5; i++) codes.Add((await lc.Post($"/api/ui/messages/l{i}/read", new { })).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), "ユーザー別の流量制限（4回目から429）");
    Check(await limited.Db(d => d.Messages.CountAsync(m => m.ReadAt != null)) == 3, "429の要求は何も書かない");
}
await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
{
    var user = await limited.SeedUser("iplimit");
    await limited.Db(async d => { for (var n = 1; n <= 4; n++) d.Messages.Add(new Message { Id = "i" + n, UserId = user.Id, Title = "t", Body = "b", Created = 1_900_000_000 + n }); await d.SaveChangesAsync(); });
    var (lc, _) = await limited.Login(user);
    var codes = new List<int>();
    for (var i = 1; i <= 4; i++) codes.Add((await lc.Post($"/api/ui/messages/i{i}/read", new { })).Code);
    Check(codes.Take(2).All(c => c == 200) && codes.Skip(2).All(c => c == 429), "IP別の流量制限（3回目から429）");
}

Console.WriteLine($"メッセージ既読保存API {checks}検査: 成功（合成データ・一時SQLiteのみ）");
