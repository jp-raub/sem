using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;

/// <summary>
/// 対象に束縛するパスキー再認証（T57 PR③a。EVENT-ROLLBACK-EXECUTE-DESIGN 3・R-8・R-16）の標準Identityでの検査。暗号検証（署名・challenge・Origin・RP・UV・userHandle）は標準Identityが実際に行う。
/// 認証器はテスト用のソフトウェア実装（ES256）で、物理認証器・実ブラウザーの代わりにはならない。合成データ・一時SQLite・偽の時計だけ。
/// </summary>
static class BoundActionReauthChecks
{
    static int count;
    static void Ok(bool value, string name) { if (!value) throw new Exception("束縛つき再認証の検査失敗: " + name); count++; }
    const string Binding = "binding-1", OtherBinding = "binding-2";

    // 標準Identityはassertionの origin を要求の Origin ヘッダーと照合するため、ブラウザーと同じく付ける。
    static Task<HttpResponseMessage> PostAsync(Client c, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Origin", c.Http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        return c.Http.SendAsync(request);
    }

    static async Task<string?> Issue(Client c, Seed u, string stamp, string session, string binding)
    {
        var r = await PostAsync(c, "/test/bound/issue", new { userId = u.Id, sessionHash = session, stamp, binding });
        return r.IsSuccessStatusCode ? await r.Content.ReadAsStringAsync() : null;
    }
    static async Task<bool> Consume(Client c, Seed u, string stamp, string session, string binding, string credential)
    {
        var r = await PostAsync(c, "/test/bound/consume", new { userId = u.Id, sessionHash = session, stamp, binding, credential });
        return r.IsSuccessStatusCode && await r.Content.ReadAsStringAsync() == "true";
    }

    public static async Task<int> RunAsync()
    {
        await using var h = await Host.StartAsync();
        var a = await h.SeedUser("bound-a"); var b = await h.SeedUser("bound-b");
        var stampA = await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == a.Id).Select(x => x.SecurityStamp!).SingleAsync());
        const string session = "SESSION-HASH-A";
        var c = h.NewClient();

        // 正しい署名・UVあり・本人の鍵で成功。成功しても SecurityStamp は変わらない（3.8）。
        var options = await Issue(c, a, stampA, session, Binding);
        Ok(options is not null && JsonDocument.Parse(options).RootElement.GetProperty("userVerification").GetString() == "required", "optionsはUV必須");
        var challenge = JsonDocument.Parse(options!).RootElement.GetProperty("challenge").GetString()!;
        var credential = a.Auth.Assert(options!, UserHandle.Real);
        Ok(await Consume(c, a, stampA, session, Binding, credential), "R-16 正しい署名・本人の鍵・UVありで成功");
        Ok(await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == a.Id).Select(x => x.SecurityStamp!).SingleAsync()) == stampA, "R-16 成功後も SecurityStamp は変わらない（再認証直後の権限再確認が通る）");
        Ok(!await Consume(c, a, stampA, session, Binding, credential), "R-16 使用済みchallengeの再送は拒否");

        // 保存はハッシュだけ。
        var tickets = await h.Db(d => d.EmailTickets.AsNoTracking().Where(t => t.Id.StartsWith("arq:")).ToListAsync());
        Ok(tickets.Count == 1 && tickets[0].Used && tickets[0].Hash.Length == 64 && !tickets[0].Hash.Contains(challenge) && !tickets[0].Id.Contains(challenge), "challengeは平文で保存されず、消費済み（Used）");

        // UVなし：署名は正しくてもUVビットが無ければ拒否。
        var o2 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, a.Auth.Assert(o2, UserHandle.Real, userVerified: false)), "R-8 UVビットなしは拒否");
        // 署名改ざん・認証器データ改ざん。
        var o3 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, a.Auth.Assert(o3, UserHandle.Real, corruptSignature: true)), "R-16 署名改ざんは拒否");
        var o4 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, a.Auth.Assert(o4, UserHandle.Real, corruptAuthenticatorData: true)), "R-16 認証器データ改ざんは拒否");
        // 別Origin・別RP。
        var o5 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, a.Auth.Assert(o5, UserHandle.Real, origin: "https://evil.example")), "別Originは拒否");
        // 別ユーザー（B）の鍵・B のuserHandleでAの challenge に署名 → 拒否。
        var o6 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, b.Auth.Assert(o6, UserHandle.Real)), "R-9 別ユーザーの鍵は拒否");
        // Aのoptionsを使い、AのuserHandleでBの鍵が署名 → 拒否（鍵が本人のものでない）。
        var o7 = (await Issue(c, a, stampA, session, Binding))!;
        Ok(!await Consume(c, a, stampA, session, Binding, b.Auth.Assert(o7, UserHandle.Of(a.AuthHandle))), "他人の鍵が本人のuserHandleを名乗っても拒否");

        // 束縛違い・別セッション・別操作者は拒否し、行は消費されない（正しい要求はなお通る）。
        var o8 = (await Issue(c, a, stampA, session, Binding))!;
        var cred8 = a.Auth.Assert(o8, UserHandle.Real);
        Ok(!await Consume(c, a, stampA, session, OtherBinding, cred8), "R-4〜R-7 束縛違いは拒否");
        Ok(!await Consume(c, a, stampA, "OTHER-SESSION-HASH", Binding, cred8), "R-10 別セッションは拒否");
        Ok(!await Consume(c, b, await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == b.Id).Select(x => x.SecurityStamp!).SingleAsync()), session, Binding, cred8), "別の操作者は拒否");
        Ok(await Consume(c, a, stampA, session, Binding, cred8), "拒否された要求は行を消費せず、正しい要求は通る");

        // 期限切れ（5分）。
        var o9 = (await Issue(c, a, stampA, session, Binding))!;
        var cred9 = a.Auth.Assert(o9, UserHandle.Real);
        h.Clock.Now += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        Ok(!await Consume(c, a, stampA, session, Binding, cred9), "R-12 期限切れは拒否");

        // 未使用の上限（5件）。
        var limited = h.NewClient();
        for (var i = 0; i < 5; i++) Ok(await Issue(limited, a, stampA, session, Binding + i) is not null, "上限までは発行できる");
        Ok(await Issue(limited, a, stampA, session, "binding-over") is null, "R-1 未使用が上限なら発行しない（429）");

        // 発行時に stamp が違う操作者には発行しない。
        Ok(await Issue(h.NewClient(), a, "stale-stamp", session, Binding) is null, "stampが違う操作者には発行しない");

        // 秘密値を出さない：ログに challenge・credential ID・userHandle・メールが出ない。
        var logs = h.Logs.Text;
        foreach (var secret in new[] { challenge, Convert.ToBase64String(a.Auth.CredentialId), Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(a.Auth.CredentialId), a.Email, b.Email, credential })
            Ok(!logs.Contains(secret), "ログに秘密・メール・credentialを出さない");
        return count;
    }
}
