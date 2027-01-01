#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 管理者の任意通知API（WP25 PR③。受信箱のみ・Pushなし・サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。
/// </summary>
static class ManualNotificationChecks
{
    const string E1 = "mn-e1", E2 = "mn-e2", E3 = "mn-empty";
    const string Sentinel = "SENTINEL-MANUAL-BODY-4c9e";
    static string Url(string e) => $"/api/ui/events/{e}/notifications/manual";
    static string Prev(string e) => Url(e) + "/preview";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Send(string title, string body, string? id = null) => new() { ["title"] = title, ["body"] = body, ["requestId"] = id ?? Guid.NewGuid().ToString() };
    static string Raw(string fields) => "{" + fields + "}";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));

    // 受信箱通知のId（製品側の InboxNotifications.Id と同じ規則を検査側で独立に計算する）。
    static string NtfId(string kind, string businessId, string userId) =>
        "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + "|" + businessId + "|" + userId)))[..60];

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成イベント " + id, Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    // 演奏登録者（曲・パート定義・割当枠）。削除済みの曲／定義にぶら下がる登録は参加登録者に数えない。
    static async Task Perform(Harness h, string eventId, Seed u, string tag, bool songDeleted = false, bool definitionDeleted = false) => await h.Db(async d =>
    {
        d.Songs.Add(new Song { Id = $"{eventId}:s-{tag}", EventId = eventId, Title = "合成曲", Artist = "合成", DeletedAt = songDeleted ? "2026-01-02T00:00:00.000Z" : null });
        d.EventPartDefinitions.Add(new EventPartDefinition { Id = $"{eventId}:d-{tag}", EventId = eventId, Name = "Vo" + tag, NormalizedName = "vo" + tag, DeletedAt = definitionDeleted ? "2026-01-02T00:00:00.000Z" : null });
        await d.SaveChangesAsync();
        d.SongParts.Add(new SongPart { Id = $"{eventId}:p-{tag}", EventId = eventId, SongId = $"{eventId}:s-{tag}", PartDefinitionId = $"{eventId}:d-{tag}", AssignedUserId = u.Id, PhaseId = eventId + ":hidden" });
        await d.SaveChangesAsync();
    });

    static async Task Spectate(Harness h, string eventId, Seed u) => await h.Db(async d =>
    {
        d.EventSpectators.Add(new EventSpectator { EventId = eventId, UserId = u.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = u.Id });
        await d.SaveChangesAsync();
    });

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
        await RunCapAsync();
        await RunThroughAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var admin = await RoleChecks.Admin(h, "mn-admin"); var manager = await h.SeedUser("mn-manager"); var manager2 = await h.SeedUser("mn-manager2");
        var general = await h.SeedUser("mn-general"); var pa = await h.SeedUser("mn-pa"); var pb = await h.SeedUser("mn-pb"); var sc = await h.SeedUser("mn-sc");
        var pdis = await h.SeedUser("mn-pdis"); var punc = await h.SeedUser("mn-punc"); var dsong = await h.SeedUser("mn-dsong"); var ddef = await h.SeedUser("mn-ddef");
        var sdis = await h.SeedUser("mn-sdis"); var nonp = await h.SeedUser("mn-nonp"); var other = await h.SeedUser("mn-other");
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, manager2); await SeedEvent(h, E3, manager);
        await Perform(h, E1, pa, "a"); await Perform(h, E1, pb, "b"); await Spectate(h, E1, pa); await Spectate(h, E1, sc); await Spectate(h, E1, manager);
        await Perform(h, E1, pdis, "dis"); await Perform(h, E1, punc, "unc"); await Perform(h, E1, dsong, "ds", songDeleted: true); await Perform(h, E1, ddef, "dd", definitionDeleted: true); await Spectate(h, E1, sdis);
        await Perform(h, E2, other, "o");
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == pdis.Id)).Enabled = false; (await d.Users.SingleAsync(u => u.Id == sdis.Id)).Enabled = false; (await d.Users.SingleAsync(u => u.Id == punc.Id)).EmailConfirmed = false;
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient(); var (ca, _) = await h.Login(admin); var (cm, _) = await h.Login(manager); var (cm2, _) = await h.Login(manager2); var (cg, _) = await h.Login(general);
        var expected = new[] { pa.Id, pb.Id, sc.Id, manager.Id }.Order(StringComparer.Ordinal).ToArray(); // 演奏・観覧を重複なく。停止中・メール未確認・削除済みの曲／定義・非参加者・他イベントは含めない。送信者本人（参加登録者のとき）は含める。

        // ---- 認可：未認証401・非担当／一般／他イベントの担当管理者／不明イベントは同じ404（本文・ヘッダーも同一）・失効／停止／未確認／SecurityStamp変更は401・権限剥奪は404 -------------------
        var okBody = Send("件名", "本文");
        foreach (var (label, send) in new (string, Func<Client, string, Task<Resp>>)[]
                 { ("プレビュー", (c, e) => c.Send(HttpMethod.Post, Prev(e), "{}")), ("送信", (c, e) => c.Post(Url(e), okBody)), ("履歴", (c, e) => c.Get(Url(e))) })
        {
            Check((await send(anon, E1)).Code == 401, label + "：未認証は401");
            var g = await send(cg, E1); var m2 = await send(cm2, E1); var unknown = await send(cm, "no-such-event");
            Check(g.Code == 404 && m2.Code == 404 && unknown.Code == 404 && g.Body == m2.Body && g.Body == unknown.Body && g.Headers == m2.Headers && g.Headers == unknown.Headers && g.Headers.Contains("no-store"),
                label + "：一般・他イベントの担当管理者・不明イベントは同じ404（本文・ヘッダー同一・no-store）");
            foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
            {
                var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}"); limited.ResetCsrf();
                Check((await send(limited, E1)).Code == 403, $"{label}：限定Cookie（{scheme}）は管理者でも403");
            }
            var revokedSeed = await h.SeedUser("mn-rv-" + label); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = revokedSeed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
            var (revoked, session) = await h.Login(revokedSeed);
            await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(session), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
            Check((await send(revoked, E1)).Code == 401, label + "：失効後は401");
            foreach (var (tag, change) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
            {
                var seed = await h.SeedUser($"mn-{tag}-{label}"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = seed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
                var (client, _) = await h.Login(seed);
                await h.Db(async d => { change(await d.Users.SingleAsync(x => x.Id == seed.Id)); await d.SaveChangesAsync(); });
                Check((await send(client, E1)).Code == 401, $"{label}：{tag}は401");
            }
            var demoted = await RoleChecks.Admin(h, "mn-demoted-" + label); var (dc, _) = await h.Login(demoted);
            await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == demoted.Id)).IsAdmin = false; await d.SaveChangesAsync(); });
            Check((await send(dc, E1)).Code == 404, $"{label}：権限を外された全体管理者は次の要求から404（claimを信用せずDBで確認）");
            Check((await send(ca, E1)).Code == 200, label + "：全体管理者は担当でなくても通る");
            // 担当管理者が外されたら次の要求から404
            var removed = await h.SeedUser("mn-removed-" + label); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = removed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
            var (rc, _) = await h.Login(removed); Check((await send(rc, E1)).Code == 200, label + "：担当管理者は通る");
            await h.Db(async d => { d.EventAdmins.Remove(await d.EventAdmins.SingleAsync(x => x.UserId == removed.Id)); await d.SaveChangesAsync(); });
            Check((await send(rc, E1)).Code == 404, label + "：担当を外された管理者は次の要求から404");
        }
        // 401／404は入力検査（400）より先。
        Check((await anon.Send(HttpMethod.Post, Url(E1), "{}")).Code == 401 && (await cg.Send(HttpMethod.Post, Url(E1), "{}")).Code == 404 && (await cm2.Send(HttpMethod.Post, Prev(E1), "{\"x\":1}")).Code == 404, "401／404は入力検査（400）より先");
        var snapshot = await RoleChecks.All(h);
        Check((await cg.Post(Url(E1), okBody)).Code == 404 && (await anon.Post(Url(E1), okBody)).Code == 401 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- プレビュー：宛先人数だけ。何も書かない ------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var preview = await cm.Send(HttpMethod.Post, Prev(E1), "{}");
        Check(preview.Code == 200 && preview.Headers.Contains("no-store") && preview.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["recipientCount", "recipientMax"]) &&
              preview.Json().GetProperty("recipientCount").GetInt32() == expected.Length && preview.Json().GetProperty("recipientMax").GetInt32() == 1000, $"プレビューは宛先人数だけ（{expected.Length}人・上限1000）。実際：{preview.Body}");
        Check(!preview.Body.Contains("@") && !expected.Any(preview.Body.Contains), "プレビューへメール・利用者IDを出さない");
        Check((await ca.Send(HttpMethod.Post, Prev(E1), "{}")).Json().GetProperty("recipientCount").GetInt32() == expected.Length, "全体管理者も同じ人数");
        Check((await ca.Send(HttpMethod.Post, Prev(E3), "{}")).Json().GetProperty("recipientCount").GetInt32() == 0 && (await ca.Send(HttpMethod.Post, Prev(E2), "{}")).Json().GetProperty("recipientCount").GetInt32() == 1, "参加登録者のいないイベントは0人・他イベントは別集計");
        foreach (var bad in new[] { "{\"x\":1}", "[]", "{", "null", "\"a\"" }) Check((await cm.Send(HttpMethod.Post, Prev(E1), bad)).Code == 400, "プレビューの本文は {} だけ：" + bad);
        Check((await cm.Send(HttpMethod.Post, Prev(E1) + "?a=1", "{}")).Code == 400, "プレビュー：クエリ文字列は400");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "プレビューは何も書かない（全テーブル不変）");

        // ---- 入力検査：拒否では何も書かない ------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        string Emoji(int n) => string.Concat(Enumerable.Repeat("😀", n));
        var bads = new (string Label, Resp R, string Expect)[]
        {
            ("件名が空", await cm.Post(Url(E1), Send("", "本文")), "title"), ("件名が空白だけ", await cm.Post(Url(E1), Send(" \u3000 ", "本文")), "title"),
            ("件名81字", await cm.Post(Url(E1), Send(new string('あ', 81), "本文")), "title"), ("件名に改行", await cm.Post(Url(E1), Send("件\n名", "本文")), "title"),
            ("件名に制御文字", await cm.Post(Url(E1), Send("件\u0007名", "本文")), "title"), ("件名にゼロ幅文字", await cm.Post(Url(E1), Send("件\u200B名", "本文")), "title"),
            ("件名81コードポイント（絵文字）", await cm.Post(Url(E1), Send(Emoji(81), "本文")), "title"),
            ("件名が文字列でない", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":1,\"body\":\"本文\",\"requestId\":\"{Guid.NewGuid()}\"")), "title"),
            ("件名がnull", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":null,\"body\":\"本文\",\"requestId\":\"{Guid.NewGuid()}\"")), "title"),
            ("本文が空", await cm.Post(Url(E1), Send("件名", "")), "body"), ("本文が空白だけ", await cm.Post(Url(E1), Send("件名", " \n\u3000 ")), "body"),
            ("本文2001字", await cm.Post(Url(E1), Send("件名", new string('あ', 2001))), "body"), ("本文に制御文字", await cm.Post(Url(E1), Send("件名", "本\u0007文")), "body"),
            ("本文に孤立CR", await cm.Post(Url(E1), Send("件名", "本\r文")), "body"), ("本文にゼロ幅文字", await cm.Post(Url(E1), Send("件名", "本\u200B文")), "body"),
            ("本文が文字列でない", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":\"件名\",\"body\":[],\"requestId\":\"{Guid.NewGuid()}\"")), "body"),
            ("本文に孤立サロゲート", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":\"件名\",\"body\":\"\\ud800\",\"requestId\":\"{Guid.NewGuid()}\"")), "body"),
            ("件名に孤立サロゲート", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":\"\\ud800\",\"body\":\"本文\",\"requestId\":\"{Guid.NewGuid()}\"")), "body"),
            ("requestIdが不正", await cm.Post(Url(E1), Send("件名", "本文", "not-a-guid")), "requestId"), ("requestIdが空GUID", await cm.Post(Url(E1), Send("件名", "本文", Guid.Empty.ToString())), "requestId"),
            ("requestIdが数値", await cm.Send(HttpMethod.Post, Url(E1), Raw("\"title\":\"件名\",\"body\":\"本文\",\"requestId\":1")), "requestId"),
            ("余分な項目", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":\"件名\",\"body\":\"本文\",\"requestId\":\"{Guid.NewGuid()}\",\"x\":1")), "body"),
            ("項目の欠落", await cm.Send(HttpMethod.Post, Url(E1), Raw("\"title\":\"件名\",\"body\":\"本文\"")), "body"),
            ("重複した項目", await cm.Send(HttpMethod.Post, Url(E1), Raw($"\"title\":\"件名\",\"title\":\"件名\",\"body\":\"本文\",\"requestId\":\"{Guid.NewGuid()}\"")), "body"),
            ("本文が配列", await cm.Send(HttpMethod.Post, Url(E1), "[]"), "body"), ("本文がJSONでない", await cm.Send(HttpMethod.Post, Url(E1), "{"), "body"),
            ("クエリ文字列", await cm.Send(HttpMethod.Post, Url(E1) + "?a=1", JsonSerializer.Serialize(Send("件名", "本文"))), "")
        };
        foreach (var (label, r, expect) in bads) Check(r.Code == 400 && (expect == "" || Code(r) == expect) && !r.Body.Contains("件名") && !r.Body.Contains("本文"), $"{label}は400 {expect}（入力値を返さない）。実際：{r.Code} {r.Body}");
        Check((await cm.Send(HttpMethod.Post, Url(E1), new string('x', ManualNotificationEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KB）超は413");
        Check((await cm.Send(HttpMethod.Post, Url(E1), JsonSerializer.Serialize(Send("件名", "本文")), origin: "https://evil.example")).Code is 400 or 403, "別Originは拒否");
        Check((await cm.Send(HttpMethod.Post, Url(E1), JsonSerializer.Serialize(Send("件名", "本文")), csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
        Check((await cm.Send(HttpMethod.Post, Url(E1), JsonSerializer.Serialize(Send("件名", "本文")), contentType: "text/plain")).Code is 400 or 415, "JSON以外は拒否");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");
        var none = await ca.Post(Url(E3), Send("件名", "本文"));
        Check(none.Code == 400 && Code(none) == "noRecipients" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "宛先0人は400 noRecipients（何も書かない）");

        // ---- 送信（成功）：書く表を限定し、行を厳密に確認 --------------------------------------------------------------------------------
        var requestId = Guid.NewGuid().ToString();
        var title = "  開催のお知らせ  "; var body = "一行目\r\n二行目 " + Sentinel;
        snapshot = await RoleChecks.All(h);
        h.Clock.Advance(TimeSpan.FromSeconds(7));
        var sent = await cm.Post(Url(E1), Send(title, body, requestId));
        Check(sent.Code == 200 && sent.Headers.Contains("no-store") && sent.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["id", "mail", "pushAdmitted", "pushMode", "recipientCount", "sentAt"]) && sent.Json().GetProperty("pushMode").GetString() == "on" && !sent.Json().GetProperty("pushAdmitted").GetBoolean() && sent.Json().GetProperty("recipientCount").GetInt32() == expected.Length, "送信：200・応答の項目は id／pushAdmitted／pushMode／recipientCount／sentAt だけ（pushMode 省略は on。全体スイッチOFFなので未受付）。実際：" + sent.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", "ManualNotificationOperations", "ManualNotificationRecipients", "Messages"), "送信が書く表は Audits／ManualNotificationOperations／ManualNotificationRecipients／Messages だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var opId = sent.Json().GetProperty("id").GetString()!; var now = h.Clock.Now.ToUnixTimeSeconds();
        var op = await h.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().SingleAsync(o => o.Id == opId));
        Check(op.EventId == E1 && op.ActorId == manager.Id && op.Subject == "開催のお知らせ" && op.Body == "一行目\n二行目 " + Sentinel && op.RecipientCount == expected.Length && op.AcceptedAt == now &&
              op.RequestHash.Length == 64 && op.PreviewFingerprint.Length == 64, "操作1行（件名・本文は正規化済み・宛先数・時刻・64桁のハッシュ）");
        var recipients = await h.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.OperationId == opId).ToListAsync());
        var messages = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Created == now && m.Id.StartsWith("ntf:")).ToListAsync());
        Check(recipients.Select(r => r.UserId).Order(StringComparer.Ordinal).SequenceEqual(expected) && messages.Select(m => m.UserId).Order(StringComparer.Ordinal).SequenceEqual(expected),
            "宛先＝有効・メール確認済みの参加登録者だけ（演奏・観覧の重複なし。停止中・未確認・削除済みの曲／定義・非参加者・他イベントは対象外。送信者本人は参加登録者なので含む）");
        Check(recipients.All(r => r.EventId == E1 && r.PushState == "Pending" && r.Id == NtfId("ManualNotification", opId, r.UserId) && r.Id.Length == 64) &&
              messages.All(m => m.Id == NtfId("ManualNotification", opId, m.UserId) && m.Title == "開催のお知らせ" && m.Body == op.Body && m.Created == now && m.ReadAt is null),
            "宛先の行のId＝受信箱のId（ntf:+SHA256先頭60桁・64字）・PushState=Pending・未読・作成時刻");
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == "ManualNotificationSent" && a.Id.StartsWith("mnt:")).ToListAsync());
        var audit = audits.Single(a => a.Id.Contains(":") && a.EntityId == E1 && a.At == now);
        Check(audit.ActorId == manager.Id && audit.EntityId == E1, "監査は種別・操作者・イベントIDだけ");
        Check((await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync())) == 0 && (await h.Db(d => d.Set<ManualNotificationPushPreparation>().CountAsync())) == 0 &&
              (await h.Db(d => d.Set<ManualNotificationPushDelivery>().CountAsync())) == 0 && (await h.Db(d => d.Set<ManualNotificationPushActivation>().CountAsync())) == 0, "Push側（Admission／Preparation／Delivery。旧・全体スイッチの行を含む）は使わない（0行のまま）");
        var allAudits = string.Join("\n", (await h.Db(d => d.Audits.AsNoTracking().ToListAsync())).Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId));
        Check(!allAudits.Contains(Sentinel) && !allAudits.Contains("開催のお知らせ") && !allAudits.Contains("@"), "監査へ件名・本文・メールを書かない");
        Check(!sent.Body.Contains(Sentinel) && !sent.Body.Contains("@") && !expected.Any(sent.Body.Contains), "応答へ本文・メール・利用者IDを出さない");

        // ---- 冪等：同じ requestId・同じ内容は同じ結果（再作成しない）。内容違いは409 ----------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        var again = await cm.Post(Url(E1), Send(title, body, requestId));
        Check(again.Code == 200 && again.Body == sent.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ requestId・同じ内容の再送は同じ結果（時刻も同じ）で何も書かない");
        var differ = await cm.Post(Url(E1), Send("別の件名", body, requestId));
        Check(differ.Code == 409 && Code(differ) == "requestId" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && !differ.Body.Contains("別の件名"), "同じ requestId・別内容は409 requestId（何も書かない）");
        var otherActor = await ca.Post(Url(E1), Send(title, body, requestId));
        Check(otherActor.Code == 200 && otherActor.Json().GetProperty("id").GetString() != opId, "requestId の範囲は操作者ごと（別の管理者の同じ番号は別の送信）");

        // ---- 並列：同じ requestId の同時送信は1件だけ。別 requestId は全件成功 ------------------------------------------------------------------
        var raceId = Guid.NewGuid().ToString();
        var before = await h.Db(async d => (Ops: await d.Set<ManualNotificationOperation>().CountAsync(), Msgs: await d.Messages.CountAsync(), Recs: await d.Set<ManualNotificationRecipient>().CountAsync()));
        var race = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => cm.Post(Url(E1), Send("並列", "並列の本文", raceId))));
        var after = await h.Db(async d => (Ops: await d.Set<ManualNotificationOperation>().CountAsync(), Msgs: await d.Messages.CountAsync(), Recs: await d.Set<ManualNotificationRecipient>().CountAsync()));
        Check(race.All(r => r.Code == 200 && r.Body == race[0].Body) && after.Ops == before.Ops + 1 && after.Msgs == before.Msgs + expected.Length && after.Recs == before.Recs + expected.Length, "同じ requestId の12並列は1件だけ作り、全員が同じ結果。実際：" + string.Join(",", race.Select(r => r.Code)));
        var distinct = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? cm : ca).Post(Url(E1), Send("別々" + i, "本文", Guid.NewGuid().ToString()))));
        Check(distinct.All(r => r.Code == 200), "別の requestId の並列は全件成功。実際：" + string.Join(",", distinct.Select(r => r.Code)));

        // ---- 宛先は送信の時点の状態：停止・登録の変更が次の送信へ反映される ---------------------------------------------------------------------
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == pb.Id)).Enabled = false; await d.SaveChangesAsync(); });
        await Spectate(h, E1, nonp);
        Check((await cm.Send(HttpMethod.Post, Prev(E1), "{}")).Json().GetProperty("recipientCount").GetInt32() == expected.Length, "プレビュー：停止したpbが外れ、新しい観覧者が加わる（人数は同じ4）");
        var third = await cm.Post(Url(E1), Send("三回目", "本文"));
        var thirdRecipients = await h.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.OperationId == third.Json().GetProperty("id").GetString()).Select(r => r.UserId).ToListAsync());
        Check(third.Code == 200 && thirdRecipients.Order(StringComparer.Ordinal).SequenceEqual(new[] { pa.Id, sc.Id, manager.Id, nonp.Id }.Order(StringComparer.Ordinal)), "送信の時点の参加登録者（停止したpbは外れ、新しい観覧者が加わる）");

        // ---- 履歴：新しい順・項目を限定・他イベントの送信を含めない ----------------------------------------------------------------------------
        var history = await cm.Get(Url(E1));
        var items = history.Json().GetProperty("notifications");
        Check(history.Code == 200 && history.Headers.Contains("no-store") && history.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["notifications", "truncated"]) && !history.Json().GetProperty("truncated").GetBoolean(), "履歴：200・no-store・notifications／truncated");
        Check(items.EnumerateArray().All(i => i.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["body", "confirm", "confirmedCount", "id", "mail", "pushAdmitted", "pushMode", "recipientCount", "sentAt", "title"])), "履歴の各行は id／title／body／recipientCount／sentAt／pushMode／pushAdmitted／mail／confirm／confirmedCount だけ（宛先・メール・操作者は含めない）");
        Check(!history.Body.Contains("@") && !new[] { pa.Id, pb.Id, sc.Id, manager.Id, admin.Id }.Any(history.Body.Contains), "履歴へメール・利用者IDを出さない");
        var opsDb = await h.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.EventId == E1).ToListAsync());
        Check(items.GetArrayLength() == opsDb.Count && items[0].GetProperty("title").GetString() != null, "履歴は当該イベントの全送信（上限内）");
        var times = items.EnumerateArray().Select(i => DateTimeOffset.Parse(i.GetProperty("sentAt").GetString()!)).ToList();
        Check(times.SequenceEqual(times.OrderByDescending(t => t)), "履歴は新しい順");
        Check(items.EnumerateArray().Any(i => i.GetProperty("id").GetString() == opId && i.GetProperty("title").GetString() == "開催のお知らせ" && i.GetProperty("recipientCount").GetInt32() == expected.Length), "履歴に送信した件名・宛先人数が出る");
        var e2History = await cm2.Get(Url(E2)); var adminE2 = await ca.Get(Url(E2));
        Check(e2History.Json().GetProperty("notifications").GetArrayLength() == 0 && adminE2.Json().GetProperty("notifications").GetArrayLength() == 0 && !e2History.Body.Contains(Sentinel), "他イベントの履歴は別（空）");
        Check((await cm.Get(Url(E1) + "?x=1")).Code == 400, "履歴：クエリ文字列は400");

        // ---- 受信箱：MessageReader経由で宛先本人だけが読める -------------------------------------------------------------------------------------
        var (cpa, _) = await h.Login(pa); var (cnonp, _) = await h.Login(general); var (csc, _) = await h.Login(sc);
        var unreadPa = (await cpa.Get("/api/ui/messages/unread")).Json().GetProperty("count").GetInt32();
        var unreadGeneral = (await cnonp.Get("/api/ui/messages/unread")).Json().GetProperty("count").GetInt32();
        Check(unreadPa >= 1 && unreadGeneral == 0, "受信箱：宛先の未読が増え、非参加者は0");
        var paInbox = (await cpa.Get("/api/ui/messages")).Json().GetProperty("messages");
        Check(paInbox.EnumerateArray().Any(m => m.GetProperty("title").GetString() == "開催のお知らせ"), "宛先本人の受信箱に件名が出る");
        var ownMessage = NtfId("ManualNotification", opId, pa.Id); var scMessage = NtfId("ManualNotification", opId, sc.Id);
        var read = await cpa.Get("/api/ui/messages/" + ownMessage);
        Check(read.Code == 200 && read.Json().GetProperty("body").GetString() == "一行目\n二行目 " + Sentinel && (await cpa.Get("/api/ui/messages/" + scMessage)).Code == 404 && (await cnonp.Get("/api/ui/messages/" + ownMessage)).Code == 404 &&
              (await csc.Get("/api/ui/messages/" + scMessage)).Code == 200, "本人宛は200（本文どおり）、他人宛・非参加者は404");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("開催のお知らせ"), "ログへ件名・本文を出さない");

        // ---- Tx内の権限再確認：エンドポイントの確認を通さずサービスを直接呼んでも、権限を失った操作者は何も書けない ---------------------------------------
        snapshot = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ManualNotificationService>();
            string Stamp(string id) => h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.SecurityStamp!).SingleAsync()).GetAwaiter().GetResult();
            var inputX = new ManualNotificationInput(Guid.NewGuid().ToString(), "直接", "直接");
            var gen = await service.SendAsync(new AccountPasskeySession(general.Id, "mn-s", Stamp(general.Id)), E1, inputX, CancellationToken.None);
            var wrongEvent = await service.SendAsync(new AccountPasskeySession(manager2.Id, "mn-s", Stamp(manager2.Id)), E1, inputX, CancellationToken.None);
            var stale = await service.SendAsync(new AccountPasskeySession(manager.Id, "mn-s", "stale-stamp"), E1, inputX, CancellationToken.None);
            var ok = await service.SendAsync(new AccountPasskeySession(manager.Id, "mn-s", Stamp(manager.Id)), "no-such-event", inputX, CancellationToken.None);
            Check(gen.Status == ManualNotificationStatus.NotFound && wrongEvent.Status == ManualNotificationStatus.NotFound && stale.Status == ManualNotificationStatus.Unauthorized && ok.Status == ManualNotificationStatus.NotFound, "サービス直接：一般・他イベントの担当・不明イベントはNotFound、古いStampはUnauthorized");
            Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "サービス直接の拒否では何も書かない");
        }
        // ---- 境界の成功：件名80・本文2000（コードポイント）・絵文字は1文字と数える ------------------------------------------------------------------
        var maxSent = await cm.Post(Url(E1), Send(new string('あ', 80), new string('い', 2000)));
        var emojiSent = await cm.Post(Url(E1), Send(Emoji(80), Emoji(2000)));
        Check(maxSent.Code == 200 && emojiSent.Code == 200, "境界：件名80字・本文2000字は成功（絵文字も1コードポイントと数える）。実際：" + maxSent.Code + "," + emojiSent.Code);
        var trimmed = await cm.Post(Url(E1), Send(new string('あ', 80) + "  ", " " + new string('い', 2000) + "\n"));
        Check(trimmed.Code == 200, "前後の空白を除いた長さで判定する");
    }

    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var manager = await h.SeedUser("mr-manager"); var p1 = await h.SeedUser("mr-p1"); var p2 = await h.SeedUser("mr-p2");
        await SeedEvent(h, E1, manager); await Spectate(h, E1, p1); await Spectate(h, E1, p2);
        var (c, _) = await h.Login(manager);
        async Task Trigger(string table, string name, string when) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var id = Guid.NewGuid().ToString();
        // Messagesは宛先の途中（2通目）で失敗させ、1通目を書いた後の巻き戻しも確認する。
        foreach (var (table, name, when) in new[] { ("Audits", "m_fail_audit", "INSERT"), ("ManualNotificationOperations", "m_fail_op", "INSERT"), ("Messages", "m_fail_msg", "INSERT"), ("ManualNotificationRecipients", "m_fail_rec", "INSERT") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, name, when);
            var failed = await c.Post(Url(E1), Send("巻き戻しの件名", "巻き戻しの本文", id));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"{table}のINSERTが失敗すると500で全テーブル不変（何も残らない）。実際：{failed.Code} {RoleChecks.Changed(before, await RoleChecks.All(h))}");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("巻き戻し") && failed.Json().GetProperty("error").GetString() == "処理できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言（例外本文・入力を出さない）");
            await Drop(name);
        }
        var ok = await c.Post(Url(E1), Send("巻き戻しの件名", "巻き戻しの本文", id));
        Check(ok.Code == 200 && ok.Json().GetProperty("recipientCount").GetInt32() == 2 && (await h.Db(d => d.Messages.CountAsync())) == 2, "失敗は記録を残さず、同じ requestId で送り直せる");
        Check(!h.Logs.Text.Contains("巻き戻しの件名") && !h.Logs.Text.Contains("巻き戻しの本文"), "失敗時もログへ件名・本文を出さない");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 5; o.ManualNotificationPreviewUserPermitLimit = 3; o.ManualNotificationHistoryUserPermitLimit = 4; }))
        {
            var a = await RoleChecks.Admin(limited, "ml-a"); var b = await RoleChecks.Admin(limited, "ml-b"); var p = await limited.SeedUser("ml-p");
            await SeedEvent(limited, E1); await Spectate(limited, E1, p);
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var sendCodes = new List<int>(); var previewCodes = new List<int>(); var historyCodes = new List<int>();
            for (var i = 0; i < 7; i++) sendCodes.Add((await c.Post(Url(E1), Send("流量" + i, "本文"))).Code);
            for (var i = 0; i < 5; i++) previewCodes.Add((await c.Send(HttpMethod.Post, Prev(E1), "{}")).Code);
            for (var i = 0; i < 6; i++) historyCodes.Add((await c.Get(Url(E1))).Code);
            Check(sendCodes.Take(5).All(x => x == 200) && sendCodes.Skip(5).All(x => x == 429), "送信のユーザー別の流量制限（5回/分で429）。実際：" + string.Join(",", sendCodes));
            Check(previewCodes.Take(3).All(x => x == 200) && previewCodes.Skip(3).All(x => x == 429), "プレビューは別枠（3回で429）。実際：" + string.Join(",", previewCodes));
            Check(historyCodes.Take(4).All(x => x == 200) && historyCodes.Skip(4).All(x => x == 429), "履歴は別枠（4回で429）。実際：" + string.Join(",", historyCodes));
            Check((await c2.Post(Url(E1), Send("別の管理者", "本文"))).Code == 200, "別の利用者の枠は独立");
            var throttled = await c.Post(Url(E1), Send("429の確認", "429の本文"));
            Check(throttled.Code == 429 && !throttled.Body.Contains("429の"), "429の応答は入力を返さない");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Url(E1), Send("窓が過ぎた", "本文"))).Code == 200, "窓が過ぎれば再び通る");
            var defaults = new EventAdminOptions();
            Check(defaults.ManualNotificationUserPermitLimit == 5 && defaults.ManualNotificationPreviewUserPermitLimit == 30 && defaults.ManualNotificationHistoryUserPermitLimit == 30 && defaults.Window == TimeSpan.FromMinutes(1), "既定は送信5回/分・プレビュー30回/分・履歴30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => { o.IpPermitLimit = 3; o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; }))
        {
            var a = await RoleChecks.Admin(limited, "ml-ip"); await SeedEvent(limited, E1); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Get(Url(E1))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
        // 履歴の上限：51件あれば50件だけ返し truncated=true。
        await using (var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; }))
        {
            var a = await RoleChecks.Admin(h, "mh-a"); var p = await h.SeedUser("mh-p"); await SeedEvent(h, E1);
            await h.Db(async d =>
            {
                for (var i = 0; i < ManualNotificationService.HistoryMax + 1; i++)
                    d.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation { Id = "mno:h" + i.ToString("D3"), EventId = E1, ActorId = a.Id, RequestHash = new string('a', 64), PreviewFingerprint = new string('b', 64), Subject = "履歴" + i, Body = "本文", RecipientCount = 1, AcceptedAt = 1_800_000_000 + i });
                await d.SaveChangesAsync();
            });
            var (c, _) = await h.Login(a); var r = await c.Get(Url(E1)); var arr = r.Json().GetProperty("notifications");
            Check(r.Code == 200 && arr.GetArrayLength() == ManualNotificationService.HistoryMax && r.Json().GetProperty("truncated").GetBoolean() && arr[0].GetProperty("title").GetString() == "履歴" + ManualNotificationService.HistoryMax && arr[ManualNotificationService.HistoryMax - 1].GetProperty("title").GetString() == "履歴1", "履歴は新しい順に50件・truncated=true（最古の1件は含めない）");
        }
        // 同一秒の履歴の並び：AcceptedAt は秒精度で Id は要求由来。AcceptedAt 降順→rowid 降順（後に書いた行が先）。
        // EFは1回のSaveChanges内の挿入をキー順に並べ替えるため、1行ずつ保存する。Id はランダム（挿入順と無関係）。再読取でも同じ並びで、50件の境界では後に書いた行が残る。
        await using (var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; }))
        {
            var a = await RoleChecks.Admin(h, "mo-a"); await SeedEvent(h, E1);
            var sameSecond = new List<string>(); var older = new List<string>();
            for (var i = 0; i < 60; i++)
            {
                var id = "mno:" + Guid.NewGuid().ToString("N"); sameSecond.Add("同一秒" + i);
                await h.Db(async d => { d.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation { Id = id, EventId = E1, ActorId = a.Id, RequestHash = new string('a', 64), PreviewFingerprint = new string('b', 64), Subject = "同一秒" + i, Body = "本文", RecipientCount = 1, AcceptedAt = 1_800_000_000 }); await d.SaveChangesAsync(); });
            }
            for (var i = 0; i < 5; i++)
            {
                var id = "mno:" + Guid.NewGuid().ToString("N"); older.Add("古い" + i);
                await h.Db(async d => { d.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation { Id = id, EventId = E1, ActorId = a.Id, RequestHash = new string('a', 64), PreviewFingerprint = new string('b', 64), Subject = "古い" + i, Body = "本文", RecipientCount = 1, AcceptedAt = 1_800_000_000 - 1 }); await d.SaveChangesAsync(); });
            }
            var (c, _) = await h.Login(a);
            var titles1 = (await c.Get(Url(E1))).Json().GetProperty("notifications").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).ToArray();
            var titles2 = (await c.Get(Url(E1))).Json().GetProperty("notifications").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).ToArray();
            var want = Enumerable.Range(0, 60).Reverse().Select(i => "同一秒" + i).Take(ManualNotificationService.HistoryMax).ToArray();
            Check(titles1.Length == ManualNotificationService.HistoryMax && titles1.SequenceEqual(want), "同一秒の履歴は後に書いた行が先（rowid降順）で、50件の境界でも後の行が残る（古い秒の行・先に書いた10行は出ない）");
            Check(titles2.SequenceEqual(titles1), "再読取でも同じ並び");
        }
    }

    // 宛先の上限（InboxNotifications.ManualRecipientMax = 1000）：1000人は成功、1001人は409 recipientLimit で何も書かない。
    static async Task RunCapAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var admin = await RoleChecks.Admin(h, "mc-admin"); await SeedEvent(h, E1);
        await h.Db(async d =>
        {
            for (var i = 0; i < 1001; i++)
            {
                var id = Guid.NewGuid().ToString(); var email = $"mc-{i}@example.invalid";
                d.Users.Add(new ApplicationUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = true, Enabled = true, DisplayName = "合成 " + i, SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N") });
                if (i < 1000) d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = id });
            }
            await d.SaveChangesAsync();
        });
        var (c, _) = await h.Login(admin);
        Check((await c.Send(HttpMethod.Post, Prev(E1), "{}")).Json().GetProperty("recipientCount").GetInt32() == 1000, "（前提）宛先1000人");
        var ok = await c.Post(Url(E1), Send("上限ちょうど", "本文"));
        Check(ok.Code == 200 && ok.Json().GetProperty("recipientCount").GetInt32() == 1000 && (await h.Db(d => d.Messages.CountAsync())) == 1000 && (await h.Db(d => d.Set<ManualNotificationRecipient>().CountAsync())) == 1000, "宛先1000人は成功（Messages・宛先の行も1000）");
        await h.Db(async d =>
        {
            var extra = await d.Users.Where(u => u.UserName == "mc-1000@example.invalid").Select(u => u.Id).SingleAsync();
            d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = extra, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = extra });
            await d.SaveChangesAsync();
        });
        var before = await RoleChecks.All(h);
        var over = await c.Post(Url(E1), Send("上限超え", "本文"));
        Check(over.Code == 409 && Code(over) == "recipientLimit" && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "宛先1001人は409 recipientLimit（何も書かない）");
        Check((await c.Send(HttpMethod.Post, Prev(E1), "{}")).Json().GetProperty("recipientCount").GetInt32() == 1001, "プレビューは実人数（1001）を返し、送れるのは1000まで（recipientMax）");
    }

    sealed class ThroughMail : ISemEmailSender
    {
        public readonly ConcurrentQueue<(string To, string Subject, string Body)> Calls = new();
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { Calls.Enqueue((mail.Recipient, mail.Subject, mail.TextBody)); return Task.FromResult(EmailSendOutcome.Accepted); }
    }

    sealed class ThroughPush : IPushSender
    {
        public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken ct) => Task.FromResult(new PushSendResult(PushSendOutcome.Accepted));
    }

    /// <summary>
    /// 通しの検査：管理者が実HTTPで任意通知を「メールでも送る」で送り、そのあと製品の通知ワーカーを回すと、宛先へ実際にメールが1通だけ届く。
    /// 送る側（APIが積む）と送信側（ワーカー）を別々に見るだけだと、積んだのに保存していない・宛先が違うといった継ぎ目の欠けを見逃すため。合成データ・偽の送信器だけ。
    /// </summary>
    public static async Task RunThroughAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var manager = await h.SeedUser("mt-manager"); var pa = await h.SeedUser("mt-pa"); var other = await h.SeedUser("mt-other");
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, manager);
        var pb = await h.SeedUser("mt-pb");
        // 一般の参加者に見えるイベントにする（非表示のイベントには、受け付けても送信時に NotVisible で送らない）。
        await h.Db(async d =>
        {
            var hidden = await d.Set<EventPhase>().SingleAsync(x => x.Id == E1 + ":hidden"); hidden.IsActive = false;
            d.Set<EventPhase>().Add(new EventPhase { Id = E1 + ":view", EventId = E1, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = true, SortOrder = 1 });
            var ev = await d.SessionEvents.SingleAsync(x => x.Id == E1); ev.PhaseKind = "View"; ev.ManualPhaseOverride = true;
            await d.SaveChangesAsync();
        });
        await Perform(h, E1, pa, "a"); await Perform(h, E1, pb, "b"); await Perform(h, E2, other, "o");
        // 任意通知のメールは本人の明示の受け取り（ManualMailOptedIn）だけが対象。paだけ受け取る設定にする（pbは行なし＝受け取らない）。
        await h.Db(async d => { d.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = pa.Id, ManualMailOptedIn = true, Version = 1 }); await d.SaveChangesAsync(); });
        var (cm, _) = await h.Login(manager); await cm.Csrf();
        var mail = new ThroughMail();
        var worker = new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, new ThroughPush(), mail);
        var title = "通しの件名 " + Sentinel;
        var send = Send(title, "通しの本文"); send["mail"] = true;
        var r = await cm.Post(Url(E1), send);
        Check(r.Code == 200 && r.Json().GetProperty("mail").GetBoolean(), "（通し）メールでも送る送信が受け付けられる。実際：" + r.Code + " " + r.Body);
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        await worker.RunOnceAsync(CancellationToken.None);
        var calls = mail.Calls.ToArray();
        var paMail = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == pa.Id).Select(u => u.Email!).SingleAsync());
        Check(calls.Length == 1 && calls[0].To == paMail && calls[0].Subject.Contains(Sentinel),
            "（通し）任意通知のメールが宛先（参加登録者）へ実際に1通送られる。実際：" + string.Join(" | ", calls.Select(c => c.To + "/" + c.Subject))
            + "／積まれた配信=" + string.Join(",", await h.Db(d => d.Set<ManualNotificationMailDelivery>().AsNoTracking().Select(x => x.Status + ":" + x.Error).ToListAsync())));
        await worker.RunOnceAsync(CancellationToken.None);
        Check(mail.Calls.Count == 1, "（通し）もう一度ワーカーを回しても、メールは増えない");
    }
}
