using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Data;

/// <summary>
/// メール指定のlogin-options（従来経路）で、宛先の有無・状態（登録済み／未登録／無効／メール未確認／パスキー未登録）を
/// 応答のステータス・ヘッダー・Cookie・本文の形から推測できないことの検査。署名の検証は標準Identityが行う（独自の照合は足していない）。
/// </summary>
static class LoginOptionsNoEnumerationChecks
{
    static int count;
    static void Ok(bool value, string name) { if (!value) throw new Exception("メール指定optionsの列挙対策検査失敗: " + name); count++; }

    // 値ではなく「形」：ステータス・ヘッダー名・Set-Cookieの名前と属性・本文の項目と型・allowCredentialsの項目の形。
    static string ShapeOf(Resp r)
    {
        var headers = string.Join(",", r.Raw.Headers.Concat(r.Raw.Content.Headers).Select(h => h.Key).Where(k => k != "Date").OrderBy(k => k, StringComparer.Ordinal));
        var cookies = string.Join("|", r.Raw.Headers.GetValues("Set-Cookie").Select(c => string.Join(";", c.Split(';').Select(p => p.Trim().Split('=')[0].ToLowerInvariant()))).OrderBy(x => x, StringComparer.Ordinal));
        string Node(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + Node(p.Value))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Node).Distinct()) + "]",
            _ => e.ValueKind.ToString()
        };
        // 件数や transports の中身は宛先ごとに変わりうる（実在の鍵でも利用者ごとに異なる）ため、項目の名前・型だけを見る。
        string Body(JsonElement e) => e.ValueKind == JsonValueKind.Object
            ? "{" + string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + (p.Name == "allowCredentials"
                ? "[" + string.Join(",", p.Value.EnumerateArray().Select(x => string.Join("+", x.EnumerateObject().Select(q => q.Name + ":" + q.Value.ValueKind))).Distinct()) + "]"
                : Node(p.Value)))) + "}"
            : Node(e);
        return $"{(int)r.Status}|{headers}|{cookies}|{Body(r.Json())}";
    }

    static string LoginAttemptCookieAttributes(Resp r) =>
        r.Raw.Headers.GetValues("Set-Cookie").SelectMany(c => c.Split(';')).Select(c => c.Trim()).Where(c => c.StartsWith("__Host-SEM-LoginAttempt=")).Select(c => c.Length.ToString()).FirstOrDefault() ?? "";

    public static async Task<int> RunAsync()
    {
        await using var h = await Host.StartAsync();
        var registered = await h.SeedUser("reg");
        var disabled = await h.SeedUser("dis");
        var unconfirmed = await h.SeedUser("unc");
        var noKey = await h.SeedUser("nokey");
        await h.SetUser(disabled.Id, u => u.Enabled = false);
        await h.SetUser(unconfirmed.Id, u => u.EmailConfirmed = false);
        await h.Db(async d => { d.UserPasskeys.RemoveRange(d.UserPasskeys.Where(p => p.UserId == noKey.Id)); await d.SaveChangesAsync(); });
        var unknown = "nobody-" + Guid.NewGuid().ToString("N") + "@example.invalid";
        var allRealIds = new[] { registered, disabled, unconfirmed }.Select(u => WebEncoders.Base64UrlEncode(u.Auth.CredentialId)).ToHashSet();

        var targets = new (string Name, string Email)[]
        {
            ("登録済み", registered.Email), ("未登録", unknown), ("無効", disabled.Email), ("メール未確認", unconfirmed.Email), ("パスキー未登録", noKey.Email),
            ("大文字小文字違いの登録済み", registered.Email.ToUpperInvariant()),
        };
        var responses = new List<(string Name, string Email, Resp R, Client C)>();
        foreach (var (name, email) in targets)
        {
            var c = h.NewClient();
            responses.Add((name, email, await c.Post("login-options", new { email }), c));
        }

        // 同じステータス・ヘッダー・Cookie・本文の形。拒否（400）で有無が分からない。
        var shapes = responses.Select(x => ShapeOf(x.R)).Distinct().ToArray();
        Ok(responses.All(x => x.R.Code == 200), "どの宛先でも200: " + string.Join(",", responses.Select(x => x.Name + "=" + x.R.Code)));
        Ok(shapes.Length == 1, "応答の形（ステータス・ヘッダー名・Cookie・本文の項目）が宛先の状態に依存しない: " + string.Join("\n", shapes));
        Ok(responses.All(x => x.R.Raw.Content.Headers.ContentType?.MediaType == "application/json" && x.R.Raw.Headers.CacheControl?.NoStore == true && x.R.Raw.Headers.Pragma.ToString() == "no-cache"), "JSON・no-storeも同じ");
        // Cookie：試行台帳のCookieは同じ設定・同じ長さ、標準の状態Cookie（Identity.TwoFactorUserId）の長さも同じ。
        Ok(responses.Select(x => LoginAttemptCookieAttributes(x.R)).Distinct().Count() == 1 && responses.All(x => x.C.HasCookie(LoginAttemptStore.CookieName)), "試行Cookieは全宛先で付き、設定が同じ");
        var stateLengths = responses.Select(x => x.R.Raw.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("Identity.TwoFactorUserId=")).Length).Distinct().ToArray();
        Ok(stateLengths.Length == 1, "標準の状態Cookieの長さも宛先に依存しない: " + string.Join(",", stateLengths));
        // challenge・timeout・rpId・userVerificationなど固定項目。
        foreach (var x in responses)
        {
            var j = x.R.Json();
            Ok(j.GetProperty("rpId").GetString() == "localhost" && j.GetProperty("userVerification").GetString() == "required" && j.GetProperty("timeout").GetInt32() == 300000, x.Name + "の固定項目");
            Ok(j.GetProperty("challenge").GetString()!.Length == responses[0].R.Json().GetProperty("challenge").GetString()!.Length, x.Name + "のchallenge長");
            var allow = j.GetProperty("allowCredentials");
            Ok(allow.GetArrayLength() >= 1, x.Name + "のallowCredentialsは空でない");
            Ok(!x.R.Body.Contains(x.Email, StringComparison.OrdinalIgnoreCase) && !x.R.Body.Contains(registered.Id) && !x.R.Body.Contains(disabled.Id), x.Name + "の本文にメール・ユーザーIDを含めない");
        }

        // 実在の資格情報IDが返るのは「有効・確認済み・鍵あり」だけ。それ以外の擬似IDは実在の鍵と衝突しない。
        string[] Ids(Resp r) => r.Json().GetProperty("allowCredentials").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
        Ok(Ids(responses[0].R).Contains(WebEncoders.Base64UrlEncode(registered.Auth.CredentialId)), "登録済みは本物の資格情報IDを返す（従来ログインの前提）");
        foreach (var x in responses.Skip(1).Where(x => x.Name != "大文字小文字違いの登録済み"))
            Ok(!Ids(x.R).Any(allRealIds.Contains), x.Name + "の応答に他人の本物の資格情報IDを含めない");
        // 擬似IDは同じ宛先なら何度でも同じ（本物と同じく安定）、別の宛先とは別。base64urlとして有効。
        var unknownAgain = await h.NewClient().Post("login-options", new { email = unknown });
        Ok(Ids(responses[1].R).SequenceEqual(Ids(unknownAgain)), "未登録宛先の擬似IDは決定的（再要求で同じ）");
        var unknownOther = await h.NewClient().Post("login-options", new { email = "other-" + unknown });
        Ok(!Ids(responses[1].R).SequenceEqual(Ids(unknownOther)), "別の宛先は別の擬似ID");
        var disabledAgain = await h.NewClient().Post("login-options", new { email = disabled.Email });
        Ok(Ids(responses[2].R).SequenceEqual(Ids(disabledAgain)), "無効宛先の擬似IDも決定的");
        Ok(Ids(responses[1].R).All(id => { try { return WebEncoders.Base64UrlDecode(id).Length is 16 or 32 or 64; } catch { return false; } }), "擬似IDはbase64urlの有効な値");
        // 擬似IDはユーザー・鍵として保存されない。
        Ok(await h.Db(async d => !d.Users.Any(u => u.Email == unknown) && d.UserPasskeys.Count() == 3), "未登録宛先のoptionsでユーザー・鍵が作られない");

        // 実際の拒否は最終のlogin（共通の固定本文）。擬似の許可資格情報を持つ試行でも、他の失敗と区別できない。
        string? commonBody = null; System.Net.HttpStatusCode? commonStatus = null;
        foreach (var x in responses.Where(x => x.Name is "未登録" or "無効" or "メール未確認" or "パスキー未登録"))
        {
            var seed = x.Name switch { "無効" => disabled, "メール未確認" => unconfirmed, "パスキー未登録" => noKey, _ => registered };
            var credential = (x.Name == "未登録" ? SoftAuthenticator.Create(System.Text.Encoding.UTF8.GetBytes("none")) : seed.Auth).Assert(x.R.Body);
            var login = await x.C.Post("login", new { credential });
            Ok(login.Code is >= 400 and < 500 && !(await x.C.Get("/test/whoami")).Raw.IsSuccessStatusCode, x.Name + "は最終のloginで拒否され、セッションは出ない");
            commonBody ??= login.Body; commonStatus ??= login.Status;
            Ok(login.Body == commonBody && login.Status == commonStatus, x.Name + "のlogin拒否は共通の固定本文・同じステータス");
        }
        // 実在かつ別の失敗（署名不正）も同じ本文。
        {
            var c = h.NewClient();
            var o = await c.Post("login-options", new { email = registered.Email });
            var bad = await c.Post("login", new { credential = registered.Auth.Assert(o.Body, corruptSignature: true) });
            Ok(bad.Body == commonBody && bad.Status == commonStatus, "署名不正の拒否も同じ本文");
        }

        // 従来ログイン（メール指定→パスキー→login）は壊れていない。
        {
            var c = h.NewClient();
            var o = await c.Post("login-options", new { email = registered.Email });
            var login = await c.Post("login", new { credential = registered.Auth.Assert(o.Body) });
            Ok(login.Code == 200 && login.Body.Contains("ログインしました") && (await c.Get("/test/whoami")).Body == registered.Id, "メール指定の従来ログインは成功する");
            // 最終ログイン（要件F01）：セッションを発行できた成功のときだけ記録する。記録の無い人・拒否された人は行を作らない（「不明」のまま）。
            var recordedAt = await h.Db(d => d.UserLastLogins.AsNoTracking().Where(x => x.UserId == registered.Id).Select(x => (long?)x.LastLoginAt).SingleOrDefaultAsync());
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Ok(recordedAt is { } at && Math.Abs(at - nowUnix) <= 60, "成功したログインで最終ログイン（UTCのUnix秒）を記録する");
            Ok(await h.Db(d => d.UserLastLogins.AsNoTracking().CountAsync(x => x.UserId != registered.Id)) == 0, "ログインしていない人・拒否された人の最終ログインは記録しない（推測で補わない）");
            // 次の成功（下の大文字小文字違いのログイン）で新しい時刻へ更新されることを確かめるため、記録を古い値にしておく。
            await h.Db(async d => { await d.Database.ExecuteSqlRawAsync("UPDATE UserLastLogins SET LastLoginAt = 1000 WHERE UserId = {0}", registered.Id); });
            // 大文字小文字違いのメールでも従来どおり入れる。
            var c2 = h.NewClient();
            var o2 = await c2.Post("login-options", new { email = registered.Email.ToUpperInvariant() });
            var login2 = await c2.Post("login", new { credential = registered.Auth.Assert(o2.Body) });
            Ok(login2.Code == 200, "大文字小文字違いの従来ログインも成功");
            Ok(await h.Db(d => d.UserLastLogins.AsNoTracking().Where(x => x.UserId == registered.Id).Select(x => x.LastLoginAt).SingleAsync()) >= nowUnix - 60, "次の成功で最終ログインが新しい時刻へ更新される");
            // 無効化・未確認は、loginでも拒否（資格情報を持っていても）。
            foreach (var (seed, name) in new[] { (disabled, "無効"), (unconfirmed, "メール未確認") })
            {
                var c3 = h.NewClient();
                var o3 = await c3.Post("login-options", new { email = seed.Email });
                var l3 = await c3.Post("login", new { credential = seed.Auth.Assert(o3.Body) });
                Ok(l3.Code is >= 400 and < 500 && l3.Body == commonBody, name + "は本物の鍵があってもloginで拒否");
            }
            // 再び有効化すれば入れる（状態の変化に追従する）。
            await h.SetUser(disabled.Id, u => u.Enabled = true);
            var c4 = h.NewClient();
            var o4 = await c4.Post("login-options", new { email = disabled.Email });
            Ok(Ids(o4).Contains(WebEncoders.Base64UrlEncode(disabled.Auth.CredentialId)), "有効に戻せば本物の資格情報IDを返す");
            Ok((await c4.Post("login", new { credential = disabled.Auth.Assert(o4.Body) })).Code == 200, "有効に戻せば入れる");
        }

        // 入力形式の拒否（宛先と無関係）は従来どおり固定400で、入力を返さない。
        foreach (var body in new[] { "{}", "{\"email\":1}", "{\"email\":\"\"}", "{\"email\":\"a\",\"x\":1}", "[]" })
        {
            var r = await h.NewClient().Send(HttpMethod.Post, "/api/auth/login-options", body);
            Ok(r.Code == 400, "入力形式の不正は宛先と無関係に400: " + body);
        }

        // 試行台帳：未登録宛先にも登録済みと同じ試行台帳エントリ（メール指定の区画）を作り、同じ容量を使う。
        {
            var store = h.App.Services.GetRequiredService<LoginAttemptStore>();
            var unknownC = h.NewClient();
            var u1 = await unknownC.Post("login-options", new { email = unknown });
            var l1 = await unknownC.Post("login", new { credential = SoftAuthenticator.Create([1]).Assert(u1.Body) });
            Ok(l1.Code is >= 400 and < 500, "未登録宛先の試行も台帳で一回限りに消費される（loginが到達しても拒否）");
            // 容量：メール指定区画（4096）を埋めると、未登録も登録済みも同じ固定の429。
            Ok(Enumerable.Range(0, 5000).Select(i => store.Issue("fill" + i)).Count(t => t is not null) >= 1, "台帳を埋める");
            var full1 = await h.NewClient().Post("login-options", new { email = unknown });
            var full2 = await h.NewClient().Post("login-options", new { email = registered.Email });
            var full3 = await h.NewClient().Post("login-options", new { email = disabled.Email });
            Ok(full1.Code == 429 && full2.Code == 429 && full3.Code == 429 && full1.Body == full2.Body && full2.Body == full3.Body, "容量満杯の429は宛先に依存しない同一応答");
            // メールなし区画はメール指定の満杯に影響されない（区画が別）。
            Ok((await h.NewClient().Post("passkey-options", new { })).Code == 200, "メール指定が満杯でもメールなし区画は別");
        }

        // ログに宛先・資格情報ID・擬似IDを出さない。
        {
            var logs = h.Logs.Text;
            var leaked = new List<string> { unknown, registered.Email, disabled.Email, unconfirmed.Email, noKey.Email, registered.Id, disabled.Id, unconfirmed.Id, noKey.Id };
            leaked.AddRange(allRealIds);
            leaked.AddRange(responses.SelectMany(x => Ids(x.R)));
            Ok(leaked.All(v => !logs.Contains(v, StringComparison.OrdinalIgnoreCase)), "ログに宛先・ユーザーID・資格情報ID（本物・擬似）を出さない");
            Ok(logs.Contains("SEM_LOGIN_BOUNDARY action=login-options stage=options-issued reason=completed"), "診断は固定語の段階・理由だけ");
            Ok(!logs.Contains("login-options stage=options-rejected"), "宛先の状態を示す診断語を出さない");
        }

        // 流量：メール指定のoptionsは未登録でも登録済みでも同じ回数で429（IP別の毎分60回・csrfと共有）。
        {
            async Task<int> FirstLimited(string email)
            {
                await using var fresh = await Host.StartAsync();
                if (email.StartsWith("reg")) await fresh.SeedUser("rate");
                var c = fresh.NewClient();
                var target = email.StartsWith("reg") ? (await fresh.Db(d => Task.FromResult(d.Users.Select(u => u.Email).First())))! : email;
                for (var i = 1; i <= 80; i++)
                    if ((await c.Post("login-options", new { email = target })).Code == 429) return i;
                return 0;
            }
            var rateRegistered = await FirstLimited("registered");
            var rateUnknown = await FirstLimited(unknown);
            Ok(rateRegistered > 0 && rateRegistered == rateUnknown, $"流量の区画は宛先に依存しない（登録済み{rateRegistered}回目／未登録{rateUnknown}回目で429）");
        }

        // 擬似IDの導出は鍵リング由来で、同じホストなら安定。ホスト（鍵リング）が違えば別。
        {
            await using var other = await Host.StartAsync();
            var o = await other.NewClient().Post("login-options", new { email = unknown });
            Ok(o.Code == 200 && !Ids(o).SequenceEqual(Ids(responses[1].R)), "サーバー秘密（鍵リング）が違えば同じ宛先でも擬似IDが違う");
        }
        return count;
    }
}
