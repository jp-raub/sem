using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 招待リンクの表示API（WP23 PR④。サーバーのみ・UI未接続・読取専用）の検査。
/// 実HTTP経路・合成DB・偽の時計。返したトークンが保存済みの TokenHash と一致すること、有効なときだけ返ること、他人のリンクは存在を漏らさない404であること、
/// 別のData Protection鍵で作った値は422（別の値を推測しない）であること、リクエスト前後でDB（全テーブル・ファイル）が不変であること、ログに出ないことを確かめる。
/// </summary>
static class InvitationLinkChecks
{
    static string Own(string id) => $"/api/ui/invitations/{id}/link";
    static string Adm(string id) => $"/api/ui/administration/invitations/{id}/link";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    // 検査用の招待行（DBへ直接）。保護済みトークンは製品と同じ目的のData Protectionで作る。トークンは検査内でだけ使う。
    static async Task<(string Id, string Token)> Inv(Harness h, Seed owner, Seed issuer, int limit = 3, int uses = 0, long expiresOffset = 86400, bool disabled = false, long? revokedAt = null, bool emptyProtected = false, IDataProtector? protector = null)
    {
        var id = Guid.NewGuid().ToString(); var token = NewToken(); var now = h.Clock.Now.ToUnixTimeSeconds();
        protector ??= h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(InvitationIssueService.ProtectorPurpose);
        var protectedToken = emptyProtected ? "" : protector.Protect(token);
        await h.Db(async d =>
        {
            d.Invitations.Add(new Invitation { Id = id, TokenHash = AuthenticationSession.Hash(token), ProtectedToken = protectedToken, OwnerId = owner.Id, IssuerId = issuer.Id, Limit = limit, Uses = uses, Expires = now + expiresOffset, Created = now, Disabled = disabled, RevokedAt = revokedAt, IssuanceSource = "Direct" });
            await d.SaveChangesAsync();
        });
        return (id, token);
    }

    // DB本体・WALファイルの内容（読取がファイルも書かないことの確認）。
    static string Files(Harness h)
    {
        string Hash(string path) => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "none";
        return Hash(h.DbPath) + "|" + Hash(h.DbPath + "-wal");
    }

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "lk-admin"); var general = await h.SeedUser("lk-general"); var owner = await h.SeedUser("lk-owner"); var other = await h.SeedUser("lk-other");
        var eventAdmin = await h.SeedUser("lk-eventadmin");
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = "lk-event", Title = "合成の担当", Location = "合成会場", Icon = "🎵", Description = "合成の概要", DescriptionFormat = "text", AnnouncementMessage = "合成",
                ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                Phases = [new EventPhase { Id = "lk-event:hidden", EventId = "lk-event", Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                Admins = [new EventAdmin { EventId = "lk-event", UserId = eventAdmin.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }]
            });
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (cg, _) = await h.Login(general); var (co, _) = await h.Login(owner); var (cx, _) = await h.Login(other); var (ca, _) = await h.Login(admin); var (ce, _) = await h.Login(eventAdmin);
        var (id, token) = await Inv(h, owner, admin);

        // ---- 認可 -----------------------------------------------------------------------------------------------------------------------
        Check((await anon.Get(Own(id))).Code == 401 && (await anon.Get(Adm(id))).Code == 401, "未認証は401（本人・管理者の両方）");
        Check((await cg.Get(Adm(id))).Code == 403 && (await co.Get(Adm(id))).Code == 403 && (await ce.Get(Adm(id))).Code == 403, "管理者APIは一般・所有者・担当管理者でも403");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            Check((await limited.Get(Own(id))).Code == 403 && (await limited.Get(Adm(id))).Code == 403, $"限定Cookie（{scheme}）は本人・管理者のどちらのAPIも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "lk-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Adm(id))).Code == 401, "失効後のセッションは401");
        foreach (var (tag, change) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await RoleChecks.Admin(h, "lk-" + tag); var (client, _) = await h.Login(seed);
            await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == seed.Id); change(u); await d.SaveChangesAsync(); });
            Check((await client.Get(Adm(id))).Code == 401, $"{tag}は401");
        }
        var demoted = await RoleChecks.Admin(h, "lk-demoted"); var (demotedClient, _) = await h.Login(demoted);
        Check((await demotedClient.Get(Adm(id))).Code == 200, "（前提）権限を外す前は管理者APIが200");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Get(Adm(id))).Code == 403, "権限を外された管理者は次の要求から403（claimを信用せずDBで確認）");
        Check((await cg.Get(Adm(Guid.Empty.ToString()))).Code == 403 && (await anon.Get(Own("bad"))).Code == 401, "401／403はID検査（400）より先");

        // ---- 有効なときだけ返す。本人・管理者・ハッシュ一致・不変・no-store -------------------------------------------------------------
        var snapshot = await RoleChecks.All(h); var files = Files(h);
        var own = await co.Get(Own(id)); var adm = await ca.Get(Adm(id));
        Check(own.Code == 200 && own.Json().EnumerateObject().Select(x => x.Name).SequenceEqual(["token"]), "本人は200 {token}だけ。実際の項目：" + string.Join(",", own.Json().EnumerateObject().Select(x => x.Name)));
        Check(adm.Code == 200 && adm.Json().GetProperty("token").GetString() == own.Json().GetProperty("token").GetString(), "管理者も同じトークンを200で得る（有効なリンクをクリック時に表示）");
        var returned = own.Json().GetProperty("token").GetString()!;
        var storedHash = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == id).Select(i => i.TokenHash).SingleAsync());
        Check(returned == token && AuthenticationSession.Hash(returned) == storedHash, "返したトークンのハッシュが保存済みの TokenHash（AuthenticationSession.Hash）と一致する");
        Check(own.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && adm.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "Cache-Control: no-store（本人・管理者）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && Files(h) == files, "表示ではDB（全テーブル・DBファイル・WAL）を書かない（Audits・Invitations 含む）");
        // 管理者本人が所有する招待は本人APIでも取れる。
        var (adminOwned, _) = await Inv(h, admin, admin);
        Check((await ca.Get(Own(adminOwned))).Code == 200, "管理者も自分の招待は本人APIで200");

        // ---- 他人のリンク・存在しないID・不正ID ----------------------------------------------------------------------------------------
        var foreign = await cx.Get(Own(id)); var missing = await cx.Get(Own(Guid.NewGuid().ToString()));
        Check(foreign.Code == 404 && missing.Code == 404 && foreign.Body == missing.Body && !foreign.Body.Contains(token), "他人のリンクと存在しないIDは同じ404（存在を漏らさない）");
        Check((await ca.Get(Own(id))).Code == 404, "管理者でも本人APIでは他人のリンクは404");
        Check((await ca.Get(Adm(Guid.NewGuid().ToString()))).Code == 404, "管理者APIでも存在しないIDは404");
        foreach (var bad in new[] { "not-a-guid", Guid.Empty.ToString(), new string('a', 200), Guid.NewGuid().ToString("N"), "%20" })
        {
            var a = await co.Get(Own(bad)); var b = await ca.Get(Adm(bad));
            Check(a.Code == 400 && b.Code == 400 && Code(a) == "id" && Code(b) == "id", $"不正なID「{(bad.Length > 12 ? bad[..12] : bad)}」は400 id。実際：{a.Code}/{b.Code}");
        }

        // ---- 有効でない状態は409（ProtectedToken空＝失効、期限切れ、満員、Disabled、RevokedAt） -----------------------------------------------
        var now = h.Clock.Now.ToUnixTimeSeconds();
        var states = new (string Label, string Id)[]
        {
            ("失効（ProtectedToken空・Disabled）", (await Inv(h, owner, admin, disabled: true, revokedAt: now, emptyProtected: true)).Id),
            ("ProtectedTokenが空だけ", (await Inv(h, owner, admin, emptyProtected: true)).Id),
            ("Disabledだけ", (await Inv(h, owner, admin, disabled: true)).Id),
            ("RevokedAtだけ", (await Inv(h, owner, admin, revokedAt: now)).Id),
            ("期限切れ", (await Inv(h, owner, admin, expiresOffset: -1)).Id),
            ("期限ちょうど", (await Inv(h, owner, admin, expiresOffset: 0)).Id),
            ("満員", (await Inv(h, owner, admin, limit: 2, uses: 2)).Id),
            ("人数0（旧記録）", (await Inv(h, owner, admin, limit: 0)).Id)
        };
        snapshot = await RoleChecks.All(h); files = Files(h);
        foreach (var (label, sid) in states)
        {
            var a = await co.Get(Own(sid)); var b = await ca.Get(Adm(sid));
            Check(a.Code == 409 && b.Code == 409 && Code(a) == "invitationNotUsable" && Code(b) == "invitationNotUsable" && !a.Body.Contains("token\""), $"{label}は409 invitationNotUsable。実際：{a.Code}/{b.Code}");
        }
        Check((await cx.Get(Own(states[0].Id))).Code == 404, "失効済みでも他人には404（状態を漏らさない）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && Files(h) == files, "409でもDBを書かない");
        // 時計：期限の1秒前は200、期限で409。
        var (soon, _) = await Inv(h, owner, admin, expiresOffset: 10);
        Check((await co.Get(Own(soon))).Code == 200, "期限前は200");
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Check((await co.Get(Own(soon))).Code == 409, "期限に達すると409（TimeProviderで判定）");
        // 人数：1人使用で満員になると409。
        var (almost, _) = await Inv(h, owner, admin, limit: 2, uses: 1);
        Check((await co.Get(Own(almost))).Code == 200, "残り1人なら200");
        await h.Db(async d => { var r = await d.Invitations.SingleAsync(i => i.Id == almost); r.Uses = 2; await d.SaveChangesAsync(); });
        Check((await co.Get(Own(almost))).Code == 409, "満員になると次から409");

        // ---- 復号失敗は422（別のData Protection鍵・別用途・行の取り違え）。別の値を推測しない ----------------------------------------------
        var foreignDir = Path.Combine(h.Dir, "other-keys"); Directory.CreateDirectory(foreignDir);
        var foreignProvider = DataProtectionProvider.Create(new DirectoryInfo(foreignDir));
        var (otherKey, otherKeyToken) = await Inv(h, owner, admin, protector: foreignProvider.CreateProtector(InvitationIssueService.ProtectorPurpose));
        var (otherPurpose, otherPurposeToken) = await Inv(h, owner, admin, protector: h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("SEM.Other.v1"));
        var (mixed, _) = await Inv(h, owner, admin);
        await h.Db(async d => { var r = await d.Invitations.SingleAsync(i => i.Id == mixed); r.TokenHash = AuthenticationSession.Hash(NewToken()); await d.SaveChangesAsync(); });
        var (garbage, _) = await Inv(h, owner, admin);
        await h.Db(async d => { var r = await d.Invitations.SingleAsync(i => i.Id == garbage); r.ProtectedToken = "not-protected"; await d.SaveChangesAsync(); });
        snapshot = await RoleChecks.All(h); files = Files(h);
        foreach (var (label, bid, secret) in new[] { ("別の鍵", otherKey, otherKeyToken), ("別用途の暗号文", otherPurpose, otherPurposeToken), ("TokenHashと不一致（行の取り違え）", mixed, ""), ("暗号文でない値", garbage, "") })
        {
            var a = await co.Get(Own(bid)); var b = await ca.Get(Adm(bid));
            Check(a.Code == 422 && b.Code == 422 && Code(a) == "undecryptable" && Code(b) == "undecryptable" && a.Body.Contains("表示できません") && (secret.Length == 0 || (!a.Body.Contains(secret) && !b.Body.Contains(secret))),
                $"{label}は422 undecryptable（固定文言）。実際：{a.Code}/{b.Code}");
        }
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && Files(h) == files, "422でもDBを書かない");

        // ---- クエリ・本文は400（認可の後ではなく入口で）／メソッド ----------------------------------------------------------------------
        Check((await co.Get(Own(id) + "?x=1")).Code == 400 && (await ca.Get(Adm(id) + "?x=1")).Code == 400 && (await co.Get(Own(id) + "?")).Code == 400, "クエリ文字列は400");
        Check((await co.Send(HttpMethod.Post, Own(id), "{}")).Code is 404 or 405 && (await co.Send(HttpMethod.Delete, Adm(id), "")).Code is 404 or 405, "GET以外のメソッドは受けない（404／405）");
        Check((await h.NewClient().Get("/api/ui/invitations/" + id)).Code is 401 or 404 or 405, "（参考）リンクのない個別パスは公開されない");

        // ---- 応答・ログにトークンが出ない（有効以外の応答・ログ全体） ------------------------------------------------------------------
        var logs = h.Logs.Text;
        Check(!logs.Contains(token) && !logs.Contains(otherKeyToken) && !logs.Contains(otherPurposeToken) && !logs.Contains(storedHash), "ログへトークン・ハッシュを出さない");
        var list = await ca.Get("/api/ui/administration/invitations");
        Check(list.Code == 200 && !list.Body.Contains(token), "既存の一覧にトークンは出ない（本APIだけが返す）");
        // 実際の直接発行で作ったリンクでも取れる（発行→表示の接続）。
        var issued = await ca.Post("/api/ui/administration/invitations/direct", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["purpose"] = "表示の検査", ["count"] = 2, ["days"] = 3 });
        var issuedId = issued.Json().GetProperty("invitation").GetProperty("id").GetString()!;
        var shown = await ca.Get(Adm(issuedId));
        var issuedHash = await h.Db(d => d.Invitations.AsNoTracking().Where(i => i.Id == issuedId).Select(i => i.TokenHash).SingleAsync());
        Check(issued.Code == 200 && !issued.Body.Contains("token") && shown.Code == 200 && AuthenticationSession.Hash(shown.Json().GetProperty("token").GetString()!) == issuedHash, "直接発行したリンクを管理者APIで表示でき、ハッシュが一致する");
        // 緊急失効すると表示できなくなる。
        var revoke = await ca.Post($"/api/ui/administration/invitations/{issuedId}/revoke", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["reason"] = "表示の検査" });
        Check(revoke.Code == 200 && (await ca.Get(Adm(issuedId))).Code == 409, "緊急失効すると409になる");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.InvitationLinkUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "ll-a"); var b = await RoleChecks.Admin(limited, "ll-b"); var owner = await limited.SeedUser("ll-owner");
            var (id, _) = await Inv(limited, owner, a);
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Get(Adm(id))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限3で429）。実際：" + string.Join(",", codes));
            Check((await c2.Get(Adm(id))).Code == 200, "別の利用者の枠は独立");
            var (co, _) = await limited.Login(owner);
            Check((await co.Get(Own(id))).Code == 200, "同じ利用者でも本人APIの枠は別（所有者）");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Get(Adm(id))).Code == 200, "窓が過ぎれば再び通る");
            var defaults = new EventAdminOptions();
            Check(defaults.InvitationLinkUserPermitLimit == 30 && defaults.Window == TimeSpan.FromMinutes(1), "既定はリンク表示30回/分（暫定値）");
        }
        // IP別は既存の読取政策（固定窓180/分）をそのまま使う。
        await using (var product = await Harness.StartAsync(productReadLimit: true))
        {
            var a = await RoleChecks.Admin(product, "ll-ip"); var owner = await product.SeedUser("ll-ip-owner");
            var (id, _) = await Inv(product, owner, a);
            var (c, _) = await product.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 185; i++) codes.Add((await c.Get(Adm(id))).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "IP別の流量制限（既存の読取政策180/分。181件目から429）。実際：200が" + codes.Count(x => x == 200) + "件・429が" + codes.Count(x => x == 429) + "件");
        }
    }
}
