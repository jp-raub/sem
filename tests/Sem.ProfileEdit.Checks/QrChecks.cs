using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

/// <summary>WP07 PR①：プロフィールQR（発行・状態・公開解決）の合成検査。製品の MapSemNativeAuthentication／MapSemProfiles をそのまま通す。</summary>
static class QrChecks
{
    const string Qr = "/api/ui/profile/qr", Resolve = "/api/ui/profile-qr/resolve";
    const string Sentinel = "SENTINEL-PROFILE-QR-4c1e";
    static string Sha(string v) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v)));
    static string TokenOf(Resp issued) => issued.Json().GetProperty("url").GetString()!.Split("token=")[1];

    public static async Task RunAsync(Action<bool, string> Check)
    {
        await using var h = await Harness.StartAsync();
        var t0 = h.Clock.Now;
        Task<Resp> Issue(Client c, long expected) => c.Post(Qr, new { expectedVersion = expected });
        Task<Resp> Res(Client c, string token) => c.Post(Resolve, new { token });
        Task<ProfileQrCredential> Row(string id) => h.Db(d => d.ProfileQrCredentials.AsNoTracking().SingleAsync(x => x.UserId == id));
        Task<int> Rows(string id) => h.Db(d => d.ProfileQrCredentials.CountAsync(x => x.UserId == id));

        // 合成データ：本人（SNS・設問あり）。センチネルは公開DTOの最小性確認に使う。
        var alice = await h.SeedUser("qr-alice", displayName: "表示名" + Sentinel);
        var bob = await h.SeedUser("qr-bob");
        await h.Db(async d =>
        {
            var p = await d.UserProfiles.SingleAsync(x => x.UserId == alice.Id);
            p.Reading = "よみ" + Sentinel; p.CallName = "呼称" + Sentinel;
            p.SocialJson = JsonSerializer.Serialize(new[]
            {
                new PublicSocial("安全", "https://example.invalid/ok"), new PublicSocial("不正スキーム", "javascript:alert(1)"), new PublicSocial("資格情報入り", "https://user:pw@example.invalid/")
            });
            d.ProfileQuestions.AddRange(
                new ProfileQuestion { Id = "qq-on", Text = "有効な設問", Type = "Text", SortOrder = 0 },
                new ProfileQuestion { Id = "qq-off", Text = "停止中の設問" + Sentinel, Type = "Text", Enabled = false, SortOrder = 1 });
            d.ProfileAnswers.AddRange(
                new ProfileAnswer { UserId = alice.Id, QuestionId = "qq-on", Value = "回答あり", UpdatedAt = "2026-10-26T00:00:00.000Z" },
                new ProfileAnswer { UserId = alice.Id, QuestionId = "qq-off", Value = "停止中の回答" + Sentinel, UpdatedAt = "2026-10-26T00:00:00.000Z" });
            await d.SaveChangesAsync();
        });

        // ---- 認証：未認証・限定Cookie・失効 --------------------------------------------------------
        var anon = h.NewClient();
        Check((await anon.Get(Qr)).Code == 401, "QR: 未認証の状態取得は401");
        Check((await Issue(anon, 0)).Code == 401, "QR: 未認証の発行は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{alice.Id}"); limited.ResetCsrf();
            Check((await limited.Get(Qr)).Code == 403 && (await Issue(limited, 0)).Code == 403, "QR: 限定Cookie(" + kind + ")は取得・発行とも403");
        }
        var (a, aSession) = await h.Login(alice);
        var state0 = await a.Get(Qr);
        Check(state0.Code == 200 && state0.Json().GetProperty("issued").GetBoolean() == false && state0.Json().GetProperty("version").GetInt64() == 0 && !state0.Json().GetProperty("expired").GetBoolean(), "QR: 発行前の状態は issued=false・版0");
        Check((await a.Get(Qr + "?userId=" + bob.Id)).Code == 400, "QR: 状態取得のクエリは400");

        // ---- 発行（行なし・期待版0） ------------------------------------------------------------
        var first = await Issue(a, 0);
        Check(first.Code == 200, "QR: 初回発行は200");
        var fj = first.Json();
        var url = fj.GetProperty("url").GetString()!;
        var token = TokenOf(first);
        Check(Regex.IsMatch(url, "^" + Regex.Escape(h.Origin) + "/#/profile-qr\\?token=[A-Za-z0-9_-]{43}$") && token.Length == 43, "QR: urlは設定済みOrigin＋フラグメント＋43文字のトークン");
        var svg = fj.GetProperty("qrSvg").GetString()!;
        Check(svg.StartsWith("<svg ") && svg.EndsWith("</svg>") && !svg.Contains("<script", StringComparison.OrdinalIgnoreCase) && !svg.Contains("href", StringComparison.OrdinalIgnoreCase) &&
              !Regex.IsMatch(svg, "\\son[a-z]+\\s*=", RegexOptions.IgnoreCase) && !svg.Contains("javascript", StringComparison.OrdinalIgnoreCase) && !svg.Contains(token) && svg.Contains("<path ") && svg.Length < 200_000, "QR: qrSvgは固定構造（script・href・on*属性なし、トークン文字列を含まない）");
        Check(fj.GetProperty("version").GetInt64() == 1 && fj.GetProperty("issuedAt").GetString() == "2026-10-26T00:00:00.000Z" && fj.GetProperty("expiresAt").GetString() == "2026-10-27T00:00:00.000Z", "QR: 版1・発行時刻・24時間後の期限（固定幅UTC文字列）");
        Check(fj.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["expiresAt", "issuedAt", "qrSvg", "url", "version"]), "QR: 発行応答の項目は固定");

        // ---- 保存：ハッシュだけ・平文なし・Audits ------------------------------------------------
        var row = await Row(alice.Id);
        Check(row.TokenHash == Sha("profile-qr:" + token) && row.TokenHash.Length == 64 && row.TokenHash != Sha(token) && row.RowVersion == 1 && row.IssuedAt == "2026-10-26T00:00:00.000Z" && row.ExpiresAt == "2026-10-27T00:00:00.000Z", "QR: DBには接頭辞付きSHA-256だけ（平文・接頭辞なしハッシュではない）");
        var audits = await h.Db(d => d.Audits.AsNoTracking().ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "ProfileQRLinkIssued" && audits[0].ActorId == alice.Id && audits[0].EntityId == alice.Id && audits[0].At == t0.ToUnixTimeSeconds(), "QR: Auditsに ProfileQRLinkIssued が1件（本人ID・同時刻）");
        Check(audits.All(x => !x.Id.Contains(token) && !x.ActorId.Contains(token) && !x.Action.Contains(token) && !x.EntityId.Contains(token) && !x.Action.Contains(row.TokenHash) && !x.EntityId.Contains(row.TokenHash)), "QR: Auditsにトークン・ハッシュを含まない");
        var plain = Encoding.UTF8.GetBytes(token);
        foreach (var file in Directory.GetFiles(h.Dir, "profile-edit.db*"))
        {
            await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream(); await fs.CopyToAsync(ms);
            Check(ms.ToArray().AsSpan().IndexOf(plain) < 0, "QR: DBファイル(" + Path.GetFileName(file) + ")にトークン平文が無い");
        }

        // ---- 状態取得：トークン・ハッシュを返さない -----------------------------------------------
        var state1 = await a.Get(Qr);
        Check(state1.Code == 200 && !state1.Body.Contains(token) && !state1.Body.Contains(row.TokenHash) && !state1.Body.Contains("hash", StringComparison.OrdinalIgnoreCase) && !state1.Body.Contains("token", StringComparison.OrdinalIgnoreCase) &&
              state1.Json().GetProperty("issued").GetBoolean() && state1.Json().GetProperty("version").GetInt64() == 1 && state1.Json().GetProperty("expiresAt").GetString() == "2026-10-27T00:00:00.000Z" && !state1.Json().GetProperty("expired").GetBoolean(), "QR: GET応答にトークン・ハッシュが無い（発行済み・版1・未失効）");
        using (var req = new HttpRequestMessage(HttpMethod.Get, Qr))
        using (var resp = await a.Http.SendAsync(req))
            Check(resp.Headers.CacheControl?.NoStore == true && resp.Headers.TryGetValues("Referrer-Policy", out var rp) && rp.Single() == "no-referrer", "QR: GETはno-store・Referrer-Policy: no-referrer");

        // ---- 公開解決：最小DTO --------------------------------------------------------------------
        var snapshotBefore = JsonSerializer.Serialize(await Row(alice.Id));
        var auditsBefore = await h.Db(d => d.Audits.CountAsync());
        var res = await Res(anon, token);
        Check(res.Code == 200, "QR: 未ログインでも有効なトークンは解決できる");
        var rj = res.Json();
        Check(rj.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["answers", "callName", "displayName", "expiresAt", "reading", "social"]), "QR: 公開DTOの項目は固定（ID・メール・画像・履歴・招待・版を含まない）");
        Check(rj.GetProperty("displayName").GetString() == "表示名" + Sentinel && rj.GetProperty("reading").GetString() == "よみ" + Sentinel && rj.GetProperty("callName").GetString() == "呼称" + Sentinel && rj.GetProperty("expiresAt").GetString() == "2026-10-27T00:00:00.000Z", "QR: 表示名・読み・呼称・期限");
        var social = rj.GetProperty("social").EnumerateArray().ToArray();
        Check(social.Length == 1 && social[0].GetProperty("url").GetString() == "https://example.invalid/ok" && !res.Body.Contains("javascript") && !res.Body.Contains("user:pw"), "QR: 不正なSNS URL（スキーム・資格情報入り）は公開DTOに出ない");
        var answers = rj.GetProperty("answers").EnumerateArray().ToArray();
        Check(answers.Length == 1 && answers[0].GetProperty("id").GetString() == "qq-on" && answers[0].GetProperty("value").GetString() == "回答あり" && !res.Body.Contains("停止中"), "QR: 有効な設問と回答だけ（停止中は出ない）");
        foreach (var forbidden in new[] { alice.Id, "example.invalid\"", "@", "version", "rowVersion", "image", "registration", "invit", "hash", "Hash", "stamp", "password", row.TokenHash, token })
            Check(!res.Body.Contains(forbidden) || forbidden == "example.invalid\"" && !res.Body.Contains("@"), "QR: 公開DTOに「" + forbidden + "」を含まない");
        Check(!res.Body.Contains("profile-edit-qr-alice"), "QR: 公開DTOにメールを含まない");
        Check(snapshotBefore == JsonSerializer.Serialize(await Row(alice.Id)) && auditsBefore == await h.Db(d => d.Audits.CountAsync()), "QR: 閲覧しても資格情報行（期限・版）・Auditsは不変");
        using (var req = new HttpRequestMessage(HttpMethod.Post, Resolve) { Content = new StringContent(JsonSerializer.Serialize(new { token }), new UTF8Encoding(false), "application/json") })
        {
            req.Headers.TryAddWithoutValidation("Origin", h.Origin); req.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await anon.Csrf());
            using var resp = await anon.Http.SendAsync(req);
            Check(resp.StatusCode == System.Net.HttpStatusCode.OK && resp.Headers.CacheControl?.NoStore == true && resp.Headers.TryGetValues("Referrer-Policy", out var rp2) && rp2.Single() == "no-referrer", "QR: resolveはno-store・no-referrer");
        }
        // 未ログインの共通CSRF（/api/auth/csrf）でも解決できる。
        var authCsrf = JsonDocument.Parse(await anon.Http.GetStringAsync("/api/auth/csrf")).RootElement.GetProperty("token").GetString()!;
        Check((await anon.Send(HttpMethod.Post, Resolve, JsonSerializer.Serialize(new { token }), csrfOverride: authCsrf)).Code == 200, "QR: /api/auth/csrf のトークンで解決できる");

        // ---- 404の統一 ------------------------------------------------------------------------
        var unknownToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var malformed = new[] { "", "short", new string('A', 42), new string('A', 44), new string('!', 43), new string('A', 42) + "=", token + "x", token.ToLowerInvariant() == token ? token.ToUpperInvariant() : token.ToLowerInvariant() };
        var unusable = new List<(string Label, Resp R)> { ("存在しないトークン", await Res(anon, unknownToken)) };
        foreach (var m in malformed) unusable.Add(("形式不正「" + m + "」", await Res(anon, m)));
        // 期限切れ・停止中・メール未確認
        var carol = await h.SeedUser("qr-carol"); var (c, _) = await h.Login(carol);
        var carolToken = TokenOf(await Issue(c, 0));
        var dan = await h.SeedUser("qr-dan"); var (dc, _) = await h.Login(dan);
        var danToken = TokenOf(await Issue(dc, 0));
        var eve = await h.SeedUser("qr-eve"); var (ec, _) = await h.Login(eve);
        var eveToken = TokenOf(await Issue(ec, 0));
        Check((await Res(anon, carolToken)).Code == 200 && (await Res(anon, danToken)).Code == 200 && (await Res(anon, eveToken)).Code == 200, "QR: （前提）停止前は3人とも200");
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == dan.Id)).Enabled = false; (await d.Users.SingleAsync(x => x.Id == eve.Id)).EmailConfirmed = false; await d.SaveChangesAsync(); });
        unusable.Add(("停止中の利用者", await Res(anon, danToken)));
        unusable.Add(("メール未確認の利用者", await Res(anon, eveToken)));
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == dan.Id)).Enabled = true; (await d.Users.SingleAsync(x => x.Id == eve.Id)).EmailConfirmed = true; await d.SaveChangesAsync(); });
        Check((await Res(anon, danToken)).Code == 200 && (await Res(anon, eveToken)).Code == 200, "QR: 停止・未確認の解除後は同じトークンが再び有効（行は変更していない）");

        // ---- 24時間の境界 ----------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMilliseconds(1));
        Check((await Res(anon, token)).Code == 200 && (await a.Get(Qr)).Json().GetProperty("expired").GetBoolean() == false, "QR: 期限の1ms前は有効（状態もexpired=false）");
        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var expiredResp = await Res(anon, token);
        unusable.Add(("ちょうど期限", expiredResp));
        Check(expiredResp.Code == 404 && (await a.Get(Qr)).Json().GetProperty("expired").GetBoolean(), "QR: ちょうど期限は無効（状態はexpired=true）");
        Check(snapshotBefore == JsonSerializer.Serialize(await Row(alice.Id)), "QR: 期限切れの閲覧でも行は不変");
        Check(unusable.All(x => x.R.Code == 404) && unusable.Select(x => x.R.Body).Distinct().Count() == 1 && !unusable[0].R.Body.Contains(token), "QR: 無効・期限切れ・停止中・未確認・形式不正・不存在の応答が完全一致の404（" + string.Join(" / ", unusable.Where(x => x.R.Code != 404).Select(x => x.Label)) + "）");

        // ---- 再発行で旧トークン失効・版競合 -------------------------------------------------------
        var stale = await Issue(a, 0);
        Check(stale.Code == 409 && stale.Json().GetProperty("currentVersion").GetInt64() == 1 && !stale.Body.Contains(token), "QR: 古い画面（期待版0）は409と現在の版");
        Check((await Issue(a, 7)).Code == 409 && (await Issue(a, 2)).Code == 409, "QR: 不一致の期待版は409");
        var reissue = await Issue(a, 1);
        Check(reissue.Code == 200 && reissue.Json().GetProperty("version").GetInt64() == 2, "QR: 期限切れ後の再発行は版2");
        var token2 = TokenOf(reissue);
        Check(token2 != token && (await Res(anon, token)).Body == unusable[0].R.Body && (await Res(anon, token)).Code == 404 && (await Res(anon, token2)).Code == 200, "QR: 再発行で旧トークンは404・新トークンは200");
        var row2 = await Row(alice.Id);
        Check(row2.TokenHash == Sha("profile-qr:" + token2) && row2.RowVersion == 2 && row2.IssuedAt == "2026-10-27T00:00:00.000Z" && row2.ExpiresAt == "2026-10-28T00:00:00.000Z" && await Rows(alice.Id) == 1, "QR: 再発行で同じ行のハッシュ・時刻・版を置換（行は増えない）");
        Check(await h.Db(d => d.Audits.CountAsync(x => x.EntityId == alice.Id)) == 2, "QR: 再発行ごとに監査が1件ずつ");
        // 期限内の再発行（有効なうちに作り直す）も可能で、旧トークンは即失効。
        var token3 = TokenOf(await Issue(a, 2));
        Check((await Res(anon, token2)).Code == 404 && (await Res(anon, token3)).Code == 200, "QR: 期限内の再発行でも旧トークンは即失効");

        // ---- 対象IDを受け取らない／他人の状態に触れない -------------------------------------------
        var bobBefore = await Rows(bob.Id);
        Check((await a.Post(Qr, new { expectedVersion = 3, userId = bob.Id })).Code == 400 && (await a.Post(Qr, new { userId = bob.Id })).Code == 400, "QR: userIdなど余分・欠落の項目は400");
        Check((await a.Send(HttpMethod.Post, Qr + "?userId=" + bob.Id, JsonSerializer.Serialize(new { expectedVersion = 3 }))).Code == 400, "QR: 発行のクエリは400");
        Check(bobBefore == 0 && await Rows(bob.Id) == 0 && (await Row(alice.Id)).RowVersion == 3, "QR: 他人の行は作られず、本人の行だけが更新される");
        var (b, _) = await h.Login(bob);
        var bState = await b.Get(Qr);
        Check(bState.Json().GetProperty("issued").GetBoolean() == false, "QR: 他人の状態に本人の発行は影響しない");
        Check((await Issue(b, 0)).Code == 200 && (await Row(alice.Id)).RowVersion == 3 && (await Res(anon, token3)).Code == 200, "QR: 他人の発行は本人のトークンを失効させない");

        // ---- 同時再発行（複数ラウンドで成功1件） ----------------------------------------------------
        var frank = await h.SeedUser("qr-frank"); var (f, _) = await h.Login(frank);
        await f.Csrf(); // 並列要求の前にCSRFトークンを1回だけ取得する（並列取得でCookieとトークンが食い違うのを避ける）
        for (var round = 0; round < 5; round++)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Issue(f, round)));
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 3 && results.Where(r => r.Code == 409).All(r => r.Json().GetProperty("currentVersion").GetInt64() == round + 1), $"QR: 同時再発行 ラウンド{round + 1} は成功1件・他は409");
        }
        Check((await Row(frank.Id)).RowVersion == 5 && await h.Db(d => d.Audits.CountAsync(x => x.EntityId == frank.Id)) == 5, "QR: 同時再発行後の版は5・監査は成功の分だけ");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・不正JSON ------------------------------
        var body = JsonSerializer.Serialize(new { expectedVersion = 5 });
        var rbody = JsonSerializer.Serialize(new { token = token3 });
        var rowBefore = JsonSerializer.Serialize(await Row(frank.Id));
        Check((await f.Send(HttpMethod.Post, Qr, body, csrfHeader: false)).Code == 400 && (await anon.Send(HttpMethod.Post, Resolve, rbody, csrfHeader: false)).Code == 400, "QR: CSRFヘッダー無しは400（発行・resolve）");
        Check((await f.Send(HttpMethod.Post, Qr, body, csrfOverride: "bad")).Code == 400 && (await anon.Send(HttpMethod.Post, Resolve, rbody, csrfOverride: "bad")).Code == 400, "QR: 不正なCSRFトークンは400");
        Check((await f.Send(HttpMethod.Post, Qr, body, origin: "https://evil.invalid")).Code == 403 && (await anon.Send(HttpMethod.Post, Resolve, rbody, origin: "https://evil.invalid")).Code == 403, "QR: 別Originは403");
        Check((await f.Send(HttpMethod.Post, Qr, body, sendOrigin: false)).Code == 403 && (await anon.Send(HttpMethod.Post, Resolve, rbody, sendOrigin: false)).Code == 403, "QR: Origin無しは403");
        Check((await anon.Send(HttpMethod.Post, Resolve + "?token=" + unknownToken, rbody)).Code == 400, "QR: resolveのクエリ（URLへトークン）は400");
        Check((await f.Send(HttpMethod.Post, Qr, body, contentType: "text/plain")).Code == 415 && (await anon.Send(HttpMethod.Post, Resolve, rbody, contentType: "text/plain")).Code == 415, "QR: Content-Typeがjsonでなければ415");
        Check((await f.Send(HttpMethod.Post, Qr, new string('x', 1025))).Code == 413 && (await anon.Send(HttpMethod.Post, Resolve, new string('x', 1025))).Code == 413, "QR: 本文1KiB超は413");
        Check((await f.Send(HttpMethod.Post, Qr, "{")).Code == 400 && (await anon.Send(HttpMethod.Post, Resolve, "{")).Code == 400 && (await f.Send(HttpMethod.Post, Qr, "[]")).Code == 400 && (await anon.Send(HttpMethod.Post, Resolve, "[]")).Code == 400, "QR: 不正JSON・配列ルートは400");
        foreach (var bad in new object?[] { -1, 1.5, "5", null, long.MaxValue })
            Check((await f.Post(Qr, new Dictionary<string, object?> { ["expectedVersion"] = bad })).Code == 400, "QR: 不正な期待版は400");
        Check((await anon.Post(Resolve, new { token = 5 })).Code == 400 && (await anon.Post(Resolve, new { })).Code == 400 && (await anon.Post(Resolve, new { token = token3, extra = 1 })).Code == 400, "QR: resolveの本文は token（文字列）だけ");
        Check((await f.Send(HttpMethod.Get, Resolve, sendOrigin: false, csrfHeader: false)).Code is 404 or 405 && (await anon.Send(HttpMethod.Put, Qr, body)).Code is 404 or 405, "QR: GET/PUTでresolve・発行へ到達しない");
        Check(rowBefore == JsonSerializer.Serialize(await Row(frank.Id)), "QR: 拒否された要求は何も変えない");

        // ---- 失効セッション --------------------------------------------------------------------
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(aSession), UserId = alice.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var rowAlice = JsonSerializer.Serialize(await Row(alice.Id));
        a.ResetCsrf(); // 失効後はCookieが認証済みと扱われなくなるため、CSRFトークンも取り直す（実クライアントと同じ）
        Check((await a.Get(Qr)).Code == 401 && (await Issue(a, 3)).Code == 401 && rowAlice == JsonSerializer.Serialize(await Row(alice.Id)), "QR: 失効後は状態取得・発行とも401で何も変えない");
        var gina = await h.SeedUser("qr-gina"); var (g, _) = await h.Login(gina);
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == gina.Id)).SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await Issue(g, 0)).Code == 401 && await Rows(gina.Id) == 0, "QR: SecurityStamp変更後の発行は401で行を作らない");

        // ---- ログ・応答に平文を出さない ---------------------------------------------------------------
        var allTokens = new[] { token, token2, token3, carolToken, danToken, eveToken };
        Check(allTokens.All(t => !h.Logs.Text.Contains(t) && !h.Logs.Text.Contains(Sha("profile-qr:" + t))), "QR: ログにトークン平文・ハッシュを出さない");
        Check(!h.Logs.Text.Contains(Sentinel), "QR: ログに公開プロフィールの値を出さない");

        // ---- 流量制限 --------------------------------------------------------------------------
        await using (var lim = await Harness.StartAsync(qr: o => { o.IssueUserPermitLimit = 3; o.IssueIpPermitLimit = 1000; o.ResolveIpPermitLimit = 1000; }))
        {
            var (lc, _) = await lim.Login(await lim.SeedUser("qr-limit"));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await lc.Post(Qr, new { expectedVersion = Math.Min(i, 3) })).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "QR: 発行のユーザー別制限（4回目から429）");
        }
        await using (var lim = await Harness.StartAsync(qr: o => { o.IssueIpPermitLimit = 2; o.IssueUserPermitLimit = 1000; o.ResolveIpPermitLimit = 1000; }))
        {
            var (lc, _) = await lim.Login(await lim.SeedUser("qr-limit-ip"));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await lc.Post(Qr, new { expectedVersion = Math.Min(i, 2) })).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "QR: 発行のIP別制限（3回目から429）");
        }
        await using (var lim = await Harness.StartAsync(qr: o => o.ResolveIpPermitLimit = 3))
        {
            var lanon = lim.NewClient();
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await lanon.Post(Resolve, new { token = unknownToken })).Code);
            Check(codes.Take(3).All(x => x == 404) && codes.Skip(3).All(x => x == 429), "QR: resolveのIP別制限（4回目から429。有効・無効を問わず数える）");
        }
        await using (var lim = await Harness.StartAsync(qr: o => o.ResolveIpPermitLimit = 2))
        {
            // 窓が過ぎても fixed window は実時間で動く。ここでは超過しても有効トークンが漏れないこと（429は本文にトークン状態を含まない）。
            var lanon = lim.NewClient();
            for (var i = 0; i < 3; i++) await lanon.Post(Resolve, new { token = unknownToken });
            var limited = await lanon.Post(Resolve, new { token = unknownToken });
            Check(limited.Code == 429 && !limited.Body.Contains("このQR"), "QR: 超過時の429は無効判定の本文を返さない");
        }
    }
}
