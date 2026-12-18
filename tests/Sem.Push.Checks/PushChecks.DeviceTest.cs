#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Buffers.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 端末別のテスト送信（T40 PR-2・T71 PR-T3a）の検査：実HTTP経路・合成DB・偽の時計・偽の送信器（実Pushへは送らない）。
/// 偽の送信器が受けた <see cref="PushTarget"/> の Content が本人の端末の行の鍵で作られていること／他人の端末は409 device／本文がサーバーの固定文／送信後に鍵・平文の配列が消えること／
/// 再試行（別の操作）で作り直すこと／想定外の例外で値が出ないこと／冪等・流量・結果の分類・Gone の削除／配信表に触れないこと／endpoint・鍵が応答・監査・ログに出ないこと。
/// </summary>
static partial class PushChecks
{
    const string DeviceTest = "/api/ui/push/devices/test";

    sealed record Call(string Endpoint, int Ttl, string Urgency, PushContent? Content, byte[] P256dh, byte[] Auth, byte[] Plaintext);

    // 呼び出しの時点の値を複製して記録する（送信後に呼び出し元が配列を消すので、消去の確認は元の参照で行う）。
    sealed class FakeSender : IPushSender
    {
        public readonly List<Call> Calls = [];
        public Func<PushSendOutcome> Next = () => PushSendOutcome.Accepted;
        public Func<Exception?>? Throw;
        public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken)
        {
            var c = target.Content;
            Calls.Add(new Call(target.Endpoint, target.TtlSeconds, target.Urgency, c, c?.P256dh.ToArray() ?? [], c?.Auth.ToArray() ?? [], c?.Plaintext.ToArray() ?? []));
            if (Throw?.Invoke() is { } e) throw e;
            return Task.FromResult(new PushSendResult(Next()));
        }
    }

    static string Op() => Guid.NewGuid().ToString("N");
    static Task<Resp> TestSend(Client c, string operationId, string id) => Send(c, DeviceTest, new Dictionary<string, object?> { ["operationId"] = operationId, ["id"] = id });
    static string Result(Resp r) => r.Json().TryGetProperty("result", out var x) ? x.GetString()! : "";
    static bool Zero(byte[] a) => a.All(b => b == 0);
    static string Pst(string userId, string operationId) => "pst:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userId + "|" + operationId)));
    static Task<Audit?> TestAudit(Harness h, string userId, string operationId) => h.Db(d => d.Audits.AsNoTracking().SingleOrDefaultAsync(a => a.Id == Pst(userId, operationId)));
    static Task<List<Audit>> AuditsOf(Harness h, string action) => h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == action).ToListAsync());

    public static async Task RunDeviceTestAsync()
    {
        var fake = new FakeSender();
        await using var h = await Harness.StartAsync(o => o.PushDeviceTestHourlyLimit = 100000, vapidKey: ValidVapid(), sender: fake);
        var alice = await h.SeedUser("pt-alice"); var bob = await h.SeedUser("pt-bob");
        var anon = h.NewClient();
        var (ca, sessionA) = await h.Login(alice); var (ca2, sessionA2) = await h.Login(alice); var (cb, sessionB) = await h.Login(bob);
        foreach (var x in new[] { sessionA, sessionA2, sessionB }) { Secrets.Add(x); Secrets.Add(Hash(x)); }
        var subA = NewSub(); var subA2 = NewSub("updates.push.services.mozilla.com"); var subB = NewSub("web.push.apple.com");
        Check((await Reg(ca, subA)).Code == 200 && (await Reg(ca2, subA2)).Code == 200 && (await Reg(cb, subB)).Code == 200, "（前提）alice の2端末・bob の1端末");
        var idA = await IdOf(h, subA); var idA2 = await IdOf(h, subA2); var idB = await IdOf(h, subB);
        var bytesA = (P: Base64Url.DecodeFromChars(subA.P), A: Base64Url.DecodeFromChars(subA.A));
        var bytesA2 = (P: Base64Url.DecodeFromChars(subA2.P), A: Base64Url.DecodeFromChars(subA2.A));

        // ---- 正常：本人の端末の行の鍵で作った暗号化の入力・固定文・TTL 60・送信後に配列が消える ----------------------------------------------------
        var before = await All(h);
        var op1 = Op();
        var r1 = await TestSend(ca, op1, idA);
        Check(r1.Code == 200 && Result(r1) == "accepted" && r1.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["result"]) && r1.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "テスト送信は200 {result:accepted}（no-store）。実際：" + r1.Code + r1.Body);
        Check(fake.Calls.Count == 1, "送信器の呼び出しは1回だけ（再試行しない）");
        var c1 = fake.Calls[0];
        Check(c1.Endpoint == subA.Endpoint && c1.Ttl == 60 && c1.Urgency == "normal" && c1.Content is not null, "宛先は本人の端末の endpoint・TTL 60・urgency normal・Content あり");
        Check(c1.P256dh.SequenceEqual(bytesA.P) && c1.Auth.SequenceEqual(bytesA.A) && !c1.P256dh.SequenceEqual(bytesA2.P), "Content の鍵は本人の端末の行（A）の p256dh・auth と一致する（別の端末の鍵ではない）");
        using (var doc = JsonDocument.Parse(c1.Plaintext))
        {
            var root = doc.RootElement;
            Check(root.EnumerateObject().Select(p => p.Name).SequenceEqual(["v", "kind", "title", "body"]) && root.GetProperty("v").GetInt32() == 1 && root.GetProperty("kind").GetString() == "test" &&
                root.GetProperty("title").GetString() == PushMessageContent.TestTitle && root.GetProperty("body").GetString() == PushMessageContent.TestBody, "平文はサーバーの固定文 {v:1,kind:test,title,body} だけ");
            Check(root.GetProperty("title").GetString()!.Length is >= 1 and <= 40 && root.GetProperty("body").GetString()!.Length is >= 1 and <= 120 && c1.Plaintext.Length is > 0 and <= 1024, "件名1〜40字・本文1〜120字・平文は1024バイト以内");
        }
        var plainText = System.Text.Encoding.UTF8.GetString(c1.Plaintext);
        Check(!plainText.Contains(alice.Id) && !plainText.Contains(idA) && !plainText.Contains(subA.Endpoint) && !plainText.Contains("alice", StringComparison.OrdinalIgnoreCase) && !plainText.Contains("http"), "本文に利用者Id・端末Id・endpoint・メール・URLを載せない");
        Check(Zero(c1.Content!.P256dh) && Zero(c1.Content.Auth) && Zero(c1.Content.Plaintext), "送信後に鍵（p256dh・auth）と平文の配列が消されている");
        var a1 = await TestAudit(h, alice.Id, op1);
        Check(a1 is not null && a1.Action == "PushDeviceTestSent" && a1.ActorId == alice.Id && a1.EntityId == idA && a1.Detail == "テスト送信：結果=accepted" && a1.At == h.Clock.Now.ToUnixTimeSeconds(), "監査 PushDeviceTestSent（ActorId＝本人・EntityId＝端末Id・Detail＝結果の固定語）");
        Check(Changed(before, await All(h)) == "Audits", "変わる表は Audits だけ（端末行・配信表・送信記録に触れない）。実際：" + Changed(before, await All(h)));

        // ---- 別の端末（別セッション）へ：その端末の鍵で作る。再試行（別の操作）はもう一度作り直す -------------------------------------------------------
        var r2 = await TestSend(ca, Op(), idA2);
        var c2 = fake.Calls[^1];
        Check(r2.Code == 200 && Result(r2) == "accepted" && c2.Endpoint == subA2.Endpoint && c2.P256dh.SequenceEqual(bytesA2.P) && c2.Auth.SequenceEqual(bytesA2.A), "別の端末（別セッション）へも本人なら送れ、鍵はその端末の行のもの");
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        var r3 = await TestSend(ca, Op(), idA);
        var c3 = fake.Calls[^1];
        Check(r3.Code == 200 && fake.Calls.Count == 3 && !ReferenceEquals(c1.Content, c3.Content) && !ReferenceEquals(c1.Content!.P256dh, c3.Content!.P256dh) && c3.P256dh.SequenceEqual(bytesA.P) && c3.Plaintext.SequenceEqual(c1.Plaintext), "再試行（別の操作での押し直し）は鍵・平文の配列を作り直す（消した配列を再利用しない）");
        Check(Zero(c3.Content!.P256dh) && Zero(c3.Content.Auth) && Zero(c3.Content.Plaintext) && Zero(c1.Content.P256dh), "どの送信でも送信後に配列が消されている");

        // ---- 他人の端末・存在しない端末は同じ409 device。送信器は呼ばない ------------------------------------------------------------------------
        var calls = fake.Calls.Count; before = await All(h);
        var other = await TestSend(ca, Op(), idB); var ghost = await TestSend(ca, Op(), Guid.NewGuid().ToString()); var asBob = await TestSend(cb, Op(), idA);
        Check(other.Code == 409 && Code(other) == "device" && ghost.Code == 409 && other.Body == ghost.Body && asBob.Code == 409 && asBob.Body == other.Body, "他人の端末Id・存在しない Id は同一の409 device（区別しない）");
        Check(fake.Calls.Count == calls && Changed(before, await All(h)) == "", "他人の端末では送信器を呼ばず、何も書かない（監査も増えない）");

        // ---- 冪等：同じ operationId の再送は送らず記録済みの結果／別の端末なら409 operationId -----------------------------------------------------
        before = await All(h);
        var replay = await TestSend(ca, op1, idA);
        Check(replay.Code == 200 && Result(replay) == "accepted" && fake.Calls.Count == calls && Changed(before, await All(h)) == "", "同じ operationId・同じ端末の再送は送信器を呼ばず、記録済みの結果を返し、何も書かない");
        var mismatch = await TestSend(ca, op1, idA2);
        Check(mismatch.Code == 409 && Code(mismatch) == "operationId" && fake.Calls.Count == calls, "同じ operationId を別の端末へ使うと409 operationId（送らない）");
        var otherUserSame = await TestSend(cb, op1, idB); // 別の利用者の同じ operationId は別の鍵（UserId を混ぜる）
        Check(otherUserSame.Code == 200 && Result(otherUserSame) == "accepted" && fake.Calls.Count == calls + 1, "operationId は利用者ごとに別（他人の同じ値と衝突しない）");
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        // 記録が sending のままの再送（結果不明）は自動で送り直さない
        var opS = Op();
        await h.Db(async d => { d.Audits.Add(new Audit { Id = Pst(alice.Id, opS), ActorId = alice.Id, Action = "PushDeviceTestSent", EntityId = idA, At = 1, Detail = "テスト送信：結果=sending" }); await d.SaveChangesAsync(); });
        calls = fake.Calls.Count;
        var sending = await TestSend(ca, opS, idA);
        Check(sending.Code == 200 && Result(sending) == "sending" && fake.Calls.Count == calls, "記録が送信中のままの再送は {result:sending}（自動で送り直さない）");

        // ---- 結果の分類と記録・Gone の削除／Permanent は残す -------------------------------------------------------------------------------------------
        foreach (var (outcome, expect) in new[] { (PushSendOutcome.Transient, "retry"), (PushSendOutcome.Permanent, "failed"), (PushSendOutcome.NotConfigured, "not-configured") })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(61)); fake.Next = () => outcome;
            var op = Op(); var r = await TestSend(ca, op, idA);
            Check(r.Code == 200 && Result(r) == expect && (await TestAudit(h, alice.Id, op))!.Detail == "テスト送信：結果=" + expect && (await Rows(h, alice.Id)).Count == 2, $"{outcome} は {expect}・監査へ記録・端末行は残す");
        }
        // 想定外の例外（暗号化の PlatformNotSupportedException 等）：retry として扱い、値（例外の文言）は応答・監査・ログへ出さない。配列は消される。
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        const string Boom = "synthetic-boom-secret-value";
        fake.Throw = () => new PlatformNotSupportedException(Boom + subA.Endpoint + subA.P);
        var opX = Op(); var rx = await TestSend(ca, opX, idA); var cx = fake.Calls[^1];
        fake.Throw = null;
        Check(rx.Code == 200 && Result(rx) == "retry" && !rx.Body.Contains(Boom) && (await TestAudit(h, alice.Id, opX))!.Detail == "テスト送信：結果=retry" && !h.Logs.Text.Contains(Boom), "想定外の例外は retry（値・文言を応答・監査・ログへ出さない）");
        Check(Zero(cx.Content!.P256dh) && Zero(cx.Content.Auth) && Zero(cx.Content.Plaintext), "想定外の例外でも鍵・平文の配列が消されている");
        fake.Throw = () => new OperationCanceledException();
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        var opC = Op(); var rc = await TestSend(ca, opC, idA); fake.Throw = null;
        Check(rc.Code == 200 && Result(rc) == "retry" && (await TestAudit(h, alice.Id, opC))!.Detail == "テスト送信：結果=retry", "送信器が中断を投げても retry として記録する");
        // Gone：本人の行を削除して PushDeviceGone（Id と endpoint の一致）。他の端末は残る
        h.Clock.Advance(TimeSpan.FromSeconds(61)); fake.Next = () => PushSendOutcome.Gone; before = await All(h);
        var opG = Op(); var rg = await TestSend(ca, opG, idA);
        var gone = await AuditsOf(h, "PushDeviceGone");
        Check(rg.Code == 200 && Result(rg) == "gone" && (await Rows(h, alice.Id)).Select(x => x.Id).SequenceEqual([idA2]) && (await Rows(h, bob.Id)).Count == 1, "Gone は本人のその行だけを削除する（他の端末・他人の行は残る）");
        Check(gone.Count == 1 && gone[0].ActorId == alice.Id && gone[0].EntityId == idA && gone[0].Detail is null && (await TestAudit(h, alice.Id, opG))!.Detail == "テスト送信：結果=gone" && Changed(before, await All(h)) == "Audits,PushDevices", "監査 PushDeviceGone と結果 gone を記録（変わる表は PushDevices と Audits だけ）");
        var afterGone = await TestSend(ca, Op(), idA);
        Check(afterGone.Code == 409 && Code(afterGone) == "device", "削除された端末への送信は409 device");
        fake.Next = () => PushSendOutcome.Accepted;

        // ---- 無効な端末（stamp違い・失効セッション・SessionHashなし）は送らず409 inactive ------------------------------------------------------------------
        var stampA = await StampOf(h, alice.Id);
        var stale = NewSub(); var revokedSub = NewSub(); var noSession = NewSub();
        await SeedDevice(h, alice.Id, stale.Endpoint, stale.P, stale.A, "old-stamp", "seeded-hash-s1");
        await SeedDevice(h, alice.Id, revokedSub.Endpoint, revokedSub.P, revokedSub.A, stampA, "seeded-hash-s2");
        await SeedDevice(h, alice.Id, noSession.Endpoint, noSession.P, noSession.A, stampA, null);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = "seeded-hash-s2", UserId = alice.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        calls = fake.Calls.Count; before = await All(h);
        foreach (var s in new[] { stale, revokedSub, noSession })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(61));
            var r = await TestSend(ca, Op(), await IdOf(h, s));
            Check(r.Code == 409 && Code(r) == "inactive", "ログインが終了した端末は409 inactive");
        }
        Check(fake.Calls.Count == calls && Changed(before, await All(h)) == "", "inactive では送信器を呼ばず、何も書かない");

        // ---- 鍵を開けない行（復号できない旧形式・長さ違い・不正な点）：送らず failed・行は消さない・監査は failed ------------------------------------------------
        var badKeys = new (string Label, Sub Sub, bool Encrypt)[]
        {
            ("復号できない（旧形式）", NewSub(), false), ("長さ違い", new Sub("https://fcm.googleapis.com/fcm/send/sem-synthetic-" + Guid.NewGuid().ToString("N"), Base64Url.EncodeToString(new byte[10]), NewSub().A), true),
            ("auth の長さ違い", NewSub() with { A = Base64Url.EncodeToString(new byte[8]) }, true)
        };
        foreach (var (label, bad, encrypt) in badKeys)
        {
            await SeedDevice(h, alice.Id, bad.Endpoint, bad.P, bad.A, stampA, Hash(sessionA), encrypt);
            var id = await IdOf(h, bad); var op = Op(); h.Clock.Advance(TimeSpan.FromSeconds(61)); calls = fake.Calls.Count;
            var r = await TestSend(ca, op, id);
            Check(r.Code == 200 && Result(r) == "failed" && fake.Calls.Count == calls && (await TestAudit(h, alice.Id, op))!.Detail == "テスト送信：結果=failed" && (await Rows(h, alice.Id)).Any(x => x.Id == id), $"鍵を開けない行（{label}）は送らず failed・端末行は残す");
        }

        // ---- 入力・認可・境界 -----------------------------------------------------------------------------------------------------------------------------
        before = await All(h); calls = fake.Calls.Count;
        Check((await TestSend(anon, Op(), idA2)).Code == 401, "未認証は401");
        var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/enrollment/{alice.Id}");
        Check((await TestSend(limited, Op(), idA2)).Code == 403, "用途限定セッションは403");
        foreach (var (label, body, expect) in new (string, string, string)[]
        {
            ("欠落", "{}", "body"), ("余分な項目", "{\"operationId\":\"" + Op() + "\",\"id\":\"" + idA2 + "\",\"x\":1}", "body"), ("配列", "[]", "body"),
            ("operationId が大文字", "{\"operationId\":\"" + Op().ToUpperInvariant().Replace('1', 'A') + "Z\",\"id\":\"" + idA2 + "\"}", "operationId"), ("operationId が短い", "{\"operationId\":\"abcd\",\"id\":\"" + idA2 + "\"}", "operationId"),
            ("operationId が文字列でない", "{\"operationId\":1,\"id\":\"" + idA2 + "\"}", "operationId"), ("id が Guid でない", "{\"operationId\":\"" + Op() + "\",\"id\":\"not-a-guid\"}", "id"),
            ("id が大文字", "{\"operationId\":\"" + Op() + "\",\"id\":\"" + idA2.ToUpperInvariant() + "\"}", "id")
        })
        {
            var r = await Raw(ca, DeviceTest, body);
            Check(r.Code == 400 && Code(r) == expect, $"入力検査：{label}は400 {expect}。実際：{r.Code}{r.Body}");
        }
        var ok = "{\"operationId\":\"" + Op() + "\",\"id\":\"" + idA2 + "\"}";
        Check((await ca.Send(HttpMethod.Post, DeviceTest + "?x=1", ok)).Code == 400, "クエリ文字列は400");
        Check((await ca.Send(HttpMethod.Post, DeviceTest, ok, csrfHeader: false)).Code == 400 && (await ca.Send(HttpMethod.Post, DeviceTest, ok, csrfOverride: "bad-token")).Code == 400, "CSRFヘッダー無し・不正は400");
        Check((await ca.Send(HttpMethod.Post, DeviceTest, ok, origin: "https://evil.invalid")).Code == 403 && (await ca.Send(HttpMethod.Post, DeviceTest, ok, sendOrigin: false)).Code == 403, "別Origin・Origin無しは403");
        Check((await ca.Send(HttpMethod.Post, DeviceTest, ok, contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await ca.Send(HttpMethod.Post, DeviceTest, new string('x', PushEndpoints.BodyLimit + 1))).Code == 413, "本文上限（4KiB）超は413");
        Check((await ca.Get(DeviceTest)).Code == 405 && (await ca.Send(HttpMethod.Delete, DeviceTest)).Code == 405, "POST以外は405");
        Check(fake.Calls.Count == calls && Changed(before, await All(h)) == "", "拒否では送信器を呼ばず、何も書かない");

        // ---- 配信表に行を作らない・秘密値が出ない -------------------------------------------------------------------------------------------------------------
        var tables = await h.Db(d => d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name LIKE '%Deliver%'").ToListAsync());
        foreach (var t in tables) Check(await h.Db(async d => (await d.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS Value FROM \"{t}\"").ToListAsync())[0]) == 0, $"配信表 {t} に行が作られない");
        var allSeen = string.Join("\n", Seen);
        Check(Secrets.Where(x => x.Length > 0 && allSeen.Contains(x)).Count() == 0, "応答（本文・ヘッダー）へ endpoint・鍵・SessionHash・セッションを出さない");
        var auditText = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Select(a => a.Id + "|" + a.ActorId + "|" + a.Action + "|" + a.EntityId + "|" + a.Detail).ToListAsync()));
        Check(Secrets.All(x => x.Length == 0 || !auditText.Contains(x)) && !auditText.Contains(PushMessageContent.TestBody) && (await AuditsOf(h, "PushDeviceTestSent")).All(a => a.Detail is { } d && d.StartsWith("テスト送信：結果=") && a.Id.StartsWith("pst:")), "監査へ endpoint・鍵・平文を書かない（結果の固定語だけ）");
        Check(Secrets.All(x => x.Length == 0 || !h.Logs.Text.Contains(x)) && !h.Logs.Text.Contains(PushMessageContent.TestBody), "ログへ endpoint・鍵・SessionHash・本文を出さない");
        Check(c1.Content!.ToString() == "PushContent(redacted)" && !c1.Content.ToString().Contains(subA.P), "PushContent の ToString は伏せ字");
    }

    // 流量：同じ端末は1分に1回（cooldown）・本人は1時間に N 回（throttled。既定10）。他の push 系の枠に影響しない。専用の制限器で数える。
    public static async Task RunDeviceTestLimitsAsync()
    {
        var fake = new FakeSender();
        await using var h = await Harness.StartAsync(o => { o.PushDeviceTestHourlyLimit = 3; o.PushDeviceTestUserPermitLimit = 100000; }, vapidKey: ValidVapid(), sender: fake);
        var a = await h.SeedUser("ptl-a"); var b = await h.SeedUser("ptl-b"); var (ca, _) = await h.Login(a); var (ca2, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var s1 = NewSub(); var s2 = NewSub("updates.push.services.mozilla.com"); var sb = NewSub();
        Check((await Reg(ca, s1)).Code == 200 && (await Reg(ca2, s2)).Code == 200 && (await Reg(cb, sb)).Code == 200, "（前提）端末");
        var id1 = await IdOf(h, s1); var id2 = await IdOf(h, s2); var idb = await IdOf(h, sb);
        Check((await TestSend(ca, Op(), id1)).Code == 200, "1回目");
        var cool = await TestSend(ca, Op(), id1);
        Check(cool.Code == 429 && Code(cool) == "cooldown" && fake.Calls.Count == 1, "同じ端末へ続けて送ると429 cooldown（送らない）");
        // 429 の操作は記録も消費もしない（同じ operationId で後から送れる）
        var opLater = Op(); Check((await TestSend(ca, opLater, id1)).Code == 429 && await TestAudit(h, a.Id, opLater) is null, "cooldown の拒否は監査を残さない");
        Check((await TestSend(ca, Op(), id2)).Code == 200 && fake.Calls.Count == 2, "別の端末は cooldown の対象外");
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        Check((await TestSend(ca, Op(), id1)).Code == 200 && fake.Calls.Count == 3, "1分たてば同じ端末へ再び送れる（本人3回目）");
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        var hourly = await TestSend(ca, Op(), id2);
        Check(hourly.Code == 429 && Code(hourly) == "throttled" && fake.Calls.Count == 3, "本人の1時間の上限（3回）を超えると429 throttled");
        Check((await TestSend(cb, Op(), idb)).Code == 200, "他の利用者の枠は独立");
        // 他の push 系の枠に影響しない（解除・一覧の枠は別）
        Check((await GetDevices(ca)).Code == 200 && (await Stat(ca, s1)).Code == 200, "テストの枠が尽きても一覧・状態確認は通る（別の枠）");
        // 冪等の再送は枠を消費しない・上限中でも記録済みの結果は返る
        var opR = Op(); h.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        Check((await TestSend(ca, opR, id1)).Code == 200 && (await TestSend(ca, opR, id1)).Code == 200 && fake.Calls.Count == 5, "窓が過ぎれば再び送れ、同じ operationId の再送は枠を消費しない");
        var e = new EventAdminOptions();
        Check(e.PushDeviceTestHourlyLimit == 10 && e.PushDeviceTestHourlyWindow == TimeSpan.FromHours(1) && e.PushDeviceTestCooldown == TimeSpan.FromMinutes(1) && e.PushDeviceTestUserPermitLimit == 30, "既定は本人1時間10回・同じ端末1分に1回・分あたり30回（暫定値）");
    }
}
