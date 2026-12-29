#pragma warning disable EF1002 // 表名は検査用の固定値（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 代理登録の対象者の検索・現状読取（POST .../proxy/subjects/search・POST .../proxy/subject。代理登録の設計書 6.3 PR②）の検査。実HTTP経路・合成DB・偽の時計。
/// 読み取りのみ（検索は何も書かず、現状読取は閲覧の監査1行だけ）。メール・利用者IDを応答／監査／ログへ出さないこと、404統一、対象者の条件、既存APIの不変を確かめる。
/// </summary>
static class ProxySubjectChecks
{
    const string Sentinel = "SENTINEL-PROXY-SUBJECT-7d2e", Secret = "SENTINEL-ANSWER-VALUE-4c1a";
    static string ListPath(string id) => $"/api/ui/events/{id}/proxy/subjects/list";
    static string SearchPath(string id) => $"/api/ui/events/{id}/proxy/subjects/search";
    static string SubjectPath(string id) => $"/api/ui/events/{id}/proxy/subject";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
    static string Joined(params string[] k) => string.Join(",", k);

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));
    // 読取が触れてはならない行（登録・観覧・回答・コメント・操作記録・通知）の指紋。
    static async Task<string> Fp(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object?[]
    {
        (await d.SongParts.AsNoTracking().ToListAsync()).OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.AssignedUserId, p.PhaseId, p.RowVersion }),
        (await d.EventSpectators.AsNoTracking().ToListAsync()).OrderBy(p => p.UserId, StringComparer.Ordinal).Select(p => new object?[] { p.EventId, p.UserId, p.RegisteredAt }),
        (await d.EventQuestionAnswers.AsNoTracking().ToListAsync()).OrderBy(a => a.QuestionId, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal).Select(a => new object?[] { a.QuestionId, a.UserId, a.Value, a.UpdatedAt }),
        await d.EventComments.AsNoTracking().CountAsync(), await d.RegistrationOperations.AsNoTracking().CountAsync(), await d.BusinessNotifications.AsNoTracking().CountAsync()
    }));
    static async Task<List<Audit>> Views(Harness h) => await h.Db(async d => (await d.Audits.AsNoTracking().Where(a => a.Action == ProxySubjectService.ViewedAction).ToListAsync()).OrderBy(a => a.At).ThenBy(a => a.Id, StringComparer.Ordinal).ToList());

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の代理 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "View", ManualPhaseOverride = true, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases =
            [
                new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = false, SortOrder = 0 },
                new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 },
                new EventPhase { Id = id + ":custom", EventId = id, Kind = "Custom", Name = "受付", MaxPicks = 3, IsActive = true, SortOrder = 2 }
            ],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static EventQuestion Q(string id, string eventId, string text, string type, int sort, bool disabled = false, string? deletedAt = null, bool required = false) =>
        new() { Id = id, EventId = eventId, Text = text, Type = type, Required = required, Disabled = disabled, SortOrder = sort, DeletedAt = deletedAt };

    // 401を返した後はCookieが消えうるため、検索と現状読取の間でCSRFトークンを取り直して両方が401であることを確かめる。
    static async Task<bool> Both401(Harness h, Client c, string eventId, string subjectId)
    {
        c.ResetCsrf(); // 失効・停止後はCookieの主体が変わるため、事前に取った（認証済みの利用者へ束縛された）トークンは使えない
        var first = (await c.Post(SearchPath(eventId), new { query = "対象" })).Code;
        c.ResetCsrf();
        var second = (await c.Post(SubjectPath(eventId), new { userId = subjectId })).Code;
        return first == 401 && second == 401;
    }

    public static async Task RunAsync(Harness h)
    {
        var clock0 = h.Clock.Now; // 10分デデュープの検査で共有の偽の時計を進めるため、最後に元へ戻す（後続の検査は初期時刻を前提にしている）
        var admin = await h.SeedUser("px-admin", "代理 全体管理", admin: true);
        var manager = await h.SeedUser("px-manager", "代理 担当");
        var other = await h.SeedUser("px-other", "代理 他担当");
        var general = await h.SeedUser("px-general", "代理 一般");
        var s1 = await h.SeedUser("px-s1", "対象 演奏者"); var s2 = await h.SeedUser("px-s2", "対象 観覧者"); var s3 = await h.SeedUser("px-s3", "対象 未参加");
        var s4 = await h.SeedUser("px-s4", "対象 他イベント"); var s5 = await h.SeedUser("px-s5", "対象 100%_記号");
        var disabled = await h.SeedUser("px-disabled", "対象 停止中"); var unconfirmed = await h.SeedUser("px-unconfirmed", "対象 未確認");
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == disabled.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unconfirmed.Id)).EmailConfirmed = false;
            await d.SaveChangesAsync();
        });
        const string E1 = "px-e1", E2 = "px-e2";
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other);
        await h.Db(async d =>
        {
            foreach (var e in new[] { E1, E2 })
            {
                d.Songs.AddRange(new Song { Id = e + ":song1", EventId = e, Title = "曲1", SortOrder = 0 }, new Song { Id = e + ":song2", EventId = e, Title = "曲2", SortOrder = 1 },
                    new Song { Id = e + ":songx", EventId = e, Title = "削除済み曲", SortOrder = 2, DeletedAt = "2026-01-02T00:00:00.000Z" });
                d.EventPartDefinitions.AddRange(new EventPartDefinition { Id = e + ":vo", EventId = e, Name = "Vocal", NormalizedName = "VOCAL", SortOrder = 0 },
                    new EventPartDefinition { Id = e + ":gt", EventId = e, Name = "Guitar", NormalizedName = "GUITAR", SortOrder = 1 });
            }
            await d.SaveChangesAsync();
            d.SongParts.AddRange(
                new SongPart { Id = "px-a", EventId = E1, SongId = E1 + ":song1", PartDefinitionId = E1 + ":vo", AssignedUserId = s1.Id, PhaseId = E1 + ":custom" },
                new SongPart { Id = "px-b", EventId = E1, SongId = E1 + ":song1", PartDefinitionId = E1 + ":gt", AssignedUserId = s1.Id, PhaseId = E1 + ":custom" },
                new SongPart { Id = "px-c", EventId = E1, SongId = E1 + ":song2", PartDefinitionId = E1 + ":vo", AssignedUserId = s1.Id, PhaseId = E1 + ":view" }, // 別フェーズ（ownPhaseSongs に数えない）
                new SongPart { Id = "px-d", EventId = E1, SongId = E1 + ":song2", PartDefinitionId = E1 + ":gt", AssignedUserId = null },
                new SongPart { Id = "px-x", EventId = E1, SongId = E1 + ":songx", PartDefinitionId = E1 + ":vo", AssignedUserId = s3.Id, PhaseId = E1 + ":custom" }, // 削除済みの曲の枠は参加に数えない
                new SongPart { Id = "px-e", EventId = E2, SongId = E2 + ":song1", PartDefinitionId = E2 + ":vo", AssignedUserId = s4.Id, PhaseId = E2 + ":custom" },
                new SongPart { Id = "px-f", EventId = E2, SongId = E2 + ":song1", PartDefinitionId = E2 + ":gt", AssignedUserId = s1.Id, PhaseId = E2 + ":custom" }); // s1 は他イベントでも演奏者
            d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = s2.Id, RegisteredAt = "2026-01-03T00:00:00.000Z", RegisteredBy = s2.Id });
            d.EventQuestions.AddRange(Q("px-q1", E1, "参加希望", "YesNo", 0, required: true), Q("px-q2", E1, "経験年数", "Text", 1), Q("px-q3", E1, "使用停止の設問", "Text", 2, disabled: true),
                Q("px-q4", E1, "削除済みの設問", "Text", 3, deletedAt: "2026-01-02T00:00:00.000Z"), Q("px-q5", E1, "消した回答", "Text", 4), Q("px-q6", E2, "他イベントの設問", "Text", 0));
            await d.SaveChangesAsync();
            d.EventQuestionAnswers.AddRange(
                new EventQuestionAnswer { QuestionId = "px-q1", UserId = s1.Id, Value = "YES", UpdatedAt = "2026-02-03T04:05:06.000Z" },
                new EventQuestionAnswer { QuestionId = "px-q2", UserId = s1.Id, Value = Secret, UpdatedAt = "2026-02-04T04:05:06.000Z" },
                new EventQuestionAnswer { QuestionId = "px-q3", UserId = s1.Id, Value = "停止中の回答", UpdatedAt = "2026-02-05T04:05:06.000Z" },
                new EventQuestionAnswer { QuestionId = "px-q5", UserId = s1.Id, Value = null, UpdatedAt = "2026-02-06T04:05:06.000Z" }, // 消した回答（行は残り更新時刻だけある）
                new EventQuestionAnswer { QuestionId = "px-q6", UserId = s1.Id, Value = "他イベントの回答", UpdatedAt = "2026-02-07T04:05:06.000Z" });
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);
        await a.Csrf(); await m.Csrf();

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var fp0 = await Fp(h);
        Check(await Both401(h, anon, E1, s1.Id), "未認証の検索・現状読取は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(SearchPath(E1), new { query = "対象" })).Code == 403 && (await limited.Post(SubjectPath(E1), new { userId = s1.Id })).Code == 403, "限定Cookie(" + kind + ")は検索・現状読取とも403");
        }
        var rvSeed = await h.SeedUser("px-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Post(SearchPath(E1), new { query = "対象" })).Code == 200, "（前提）通常セッションの全体管理者は検索できる");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check(await Both401(h, rv, E1, s1.Id), "失効後は検索・現状読取とも401");
        var stampSeed = await h.SeedUser("px-stamp", admin: true); var (sk, _) = await h.Login(stampSeed);
        Check((await sk.Post(SearchPath(E1), new { query = "対象" })).Code == 200, "（前提）Stampが一致する間は検索できる");
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == stampSeed.Id)).SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
        Check(await Both401(h, sk, E1, s1.Id), "SecurityStamp不一致は401");
        var suspended = await h.SeedUser("px-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Post(SearchPath(E1), new { query = "対象" })).Code == 200, "（前提）担当管理者は検索できる");
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == suspended.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check(await Both401(h, sc, E1, s1.Id), "停止中の担当管理者は401");
        var unconfirmedMgr = await h.SeedUser("px-unconf-mgr"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = unconfirmedMgr.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (uc, _) = await h.Login(unconfirmedMgr);
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == unconfirmedMgr.Id)).EmailConfirmed = false; await d.SaveChangesAsync(); });
        Check(await Both401(h, uc, E1, s1.Id), "メール未確認の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id || x.UserId == unconfirmedMgr.Id)); await d.SaveChangesAsync(); });

        // 担当外・一般・不明イベントは、入力が不正でも同じ404（権限が入力検査より先）。
        var notFound = new[]
        {
            await o.Post(SearchPath(E1), new { query = "対象" }), await g.Post(SearchPath(E1), new { query = "対象" }), await m.Post(SearchPath("missing-event"), new { query = "対象" }),
            await o.Post(SearchPath(E1), new { query = "x" }), await g.Post(SearchPath(E1), new { }), await o.Post(SearchPath(E1), new { query = 1 }),
            await o.Post(SubjectPath(E1), new { userId = s1.Id }), await g.Post(SubjectPath(E1), new { userId = s1.Id }), await m.Post(SubjectPath("missing-event"), new { userId = s1.Id }),
            await o.Post(SubjectPath(E1), new { userId = "" }), await g.Post(SubjectPath(E1), new { }), await o.Post(SubjectPath(E1), new { userId = manager.Id })
        };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1 && notFound.Select(r => r.Headers).Distinct().Count() == 1,
            "担当外の管理者・一般利用者・不明イベントは、検索・現状読取とも同じ404（本文・ヘッダー）。入力の誤りより先に判定する");
        Check(Diff(before, await Counts(h)) == "" && fp0 == await Fp(h), "拒否された要求では何も書かない（監査も増やさない）");

        // ---- 検索 ----------------------------------------------------------------------------------------
        var c0 = await Counts(h);
        var sr = await m.Post(SearchPath(E1), new { query = "対象" });
        Check(sr.Code == 200 && sr.Headers.Contains("no-store"), "担当管理者の検索は200・no-store " + sr.Body);
        var cand = sr.Json().GetProperty("candidates").EnumerateArray().ToArray();
        Check(Keys(sr.Json()).SequenceEqual(["candidates"]) && cand.All(x => Keys(x).SequenceEqual(["displayName", "participation", "userId"])), "検索の応答は candidates[].{userId,displayName,participation} だけ");
        var byName = cand.ToDictionary(x => x.GetProperty("displayName").GetString()!, x => x.GetProperty("participation").GetString()!);
        Check(byName["対象 演奏者"] == "performer" && byName["対象 観覧者"] == "spectator" && byName["対象 未参加"] == "none" && byName["対象 他イベント"] == "none",
            "参加状態は当該イベントだけで決まる（演奏者・観覧者・未参加。削除済みの曲の枠・他イベントの登録は数えない）");
        Check(!byName.ContainsKey("対象 停止中") && !byName.ContainsKey("対象 未確認"), "停止中・メール未確認の利用者は候補に出ない");
        var selfHit = await m.Post(SearchPath(E1), new { query = "代理 担当" });
        Check(selfHit.Code == 200 && selfHit.Json().GetProperty("candidates").GetArrayLength() == 0, "操作者本人は候補に出ない（設計書Q8）");
        var adminHit = await m.Post(SearchPath(E1), new { query = "代理 全体管理" });
        Check(adminHit.Json().GetProperty("candidates").EnumerateArray().Any(x => x.GetProperty("userId").GetString() == admin.Id), "他の管理者は候補に出る（対象にできる）");
        var ae = await a.Post(SearchPath(E1), new { query = "対象 演奏" });
        Check(ae.Code == 200 && ae.Json().GetProperty("candidates").GetArrayLength() == 1, "全体管理者は担当でないイベントでも検索できる");
        var wild = await m.Post(SearchPath(E1), new { query = "100%_" });
        Check(wild.Json().GetProperty("candidates").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).SequenceEqual([s5.Id]), "LIKEのワイルドカード（% _）は文字として扱う");
        var anyPct = await m.Post(SearchPath(E1), new { query = "%%" });
        Check(anyPct.Json().GetProperty("candidates").GetArrayLength() == 0, "「%%」はすべてに一致しない");
        // メールの完全一致で見つかるが、メールは返さない。
        var mail = await m.Post(SearchPath(E1), new { query = "event-admin-px-s3@example.invalid" });
        Check(mail.Json().GetProperty("candidates").EnumerateArray().Select(x => x.GetProperty("userId").GetString()).SequenceEqual([s3.Id]) && !mail.Body.Contains("example.invalid") && !mail.Body.Contains("@"), "正規化メールの完全一致で見つかるが、応答にメールを出さない");
        var mailPart = await m.Post(SearchPath(E1), new { query = "event-admin-px-s3" });
        Check(mailPart.Json().GetProperty("candidates").GetArrayLength() == 0, "メールの部分一致では見つからない");
        var mailUnconfirmed = await m.Post(SearchPath(E1), new { query = "event-admin-px-unconfirmed@example.invalid" });
        Check(mailUnconfirmed.Json().GetProperty("candidates").GetArrayLength() == 0 && mailUnconfirmed.Body == (await m.Post(SearchPath(E1), new { query = "event-admin-nobody@example.invalid" })).Body, "未確認のメール一致と存在しないメールは応答が同一");
        Check(!sr.Body.Contains("example.invalid") && !sr.Body.Contains("@"), "検索の応答にメールを出さない");
        Check(Diff(c0, await Counts(h)) == "" && fp0 == await Fp(h), "検索は何も書かない（監査も書かない）");

        // 件数上限（最大10件）と並び。
        await h.Db(async d =>
        {
            for (var i = 0; i < 12; i++)
            {
                var id = "px-many-" + i.ToString("D2"); var email = id + "@example.invalid";
                d.Users.Add(new ApplicationUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = true, Enabled = true, DisplayName = "多数検索 " + i.ToString("D2"), SecurityStamp = "s", ConcurrencyStamp = "c" });
            }
            await d.SaveChangesAsync();
        });
        var many = (await m.Post(SearchPath(E1), new { query = "多数検索" })).Json().GetProperty("candidates").EnumerateArray().Select(x => x.GetProperty("displayName").GetString()).ToArray();
        Check(many.Length == 10 && many.SequenceEqual(many.Order(StringComparer.Ordinal)) && many[0] == "多数検索 00", "候補は最大10件・表示名順");

        // 入力が空のときの一覧（POST .../proxy/subjects/list {offset}）：検索と同じ対象を表示名順に10件ずつ。メールは返さない。
        {
            var ids = new List<string>(); var names = new List<string>(); var pages = 0; var offset = 0; var firstHasMore = false; var more = true; var leaked = false;
            while (more && pages < 50)
            {
                var lr = await m.Post(ListPath(E1), new { offset });
                if (lr.Code != 200) break;
                var lj = lr.Json(); var arr = lj.GetProperty("candidates").EnumerateArray().ToArray();
                leaked |= lr.Body.Contains("@example.invalid") || lr.Body.Contains("email", StringComparison.OrdinalIgnoreCase);
                if (pages == 0) firstHasMore = lj.GetProperty("hasMore").GetBoolean();
                ids.AddRange(arr.Select(x => x.GetProperty("userId").GetString()!)); names.AddRange(arr.Select(x => x.GetProperty("displayName").GetString()!));
                more = lj.GetProperty("hasMore").GetBoolean(); offset += arr.Length; pages++;
                if (arr.Length > 10) { leaked = true; break; }
            }
            Check(firstHasMore && pages >= 2 && ids.Count == ids.Distinct().Count() && ids.Contains("px-many-00") && ids.Contains("px-many-11"), "一覧：10件ずつの頁で全員を重複なく返し、続きがあれば hasMore");
            Check(names.SequenceEqual(names.OrderBy(x => x, StringComparer.Ordinal)) && !leaked, "一覧：表示名順・1頁10件以下・メールを返さない");
            var past = await m.Post(ListPath(E1), new { offset = 100000 });
            Check(past.Code == 200 && past.Json().GetProperty("candidates").GetArrayLength() == 0 && !past.Json().GetProperty("hasMore").GetBoolean(), "一覧：範囲外のoffsetは空・続きなし");
            foreach (var (label, body) in new (string, object)[] { ("offsetが負", new { offset = -1 }), ("offsetが小数", new { offset = 1.5 }), ("offsetが文字列", new { offset = "0" }), ("offsetが範囲超過", new { offset = 100001 }) })
            { var br = await m.Post(ListPath(E1), body); Check(br.Code == 400 && Code(br) == "offset", $"一覧：{label} は400 offset"); }
            foreach (var (label, body) in new (string, object)[] { ("項目の欠落", new { }), ("余分な項目", new { offset = 0, x = 1 }), ("別名の項目", new { query = "対象" }) })
            { var br = await m.Post(ListPath(E1), body); Check(br.Code == 400 && Code(br) == "body", $"一覧：{label} は400 body"); }
            Check((await m.Get(ListPath(E1))).Code is 404 or 405 && (await o.Post(ListPath(E1), new { offset = 0 })).Code == (await o.Post(SearchPath(E1), new { query = "対象" })).Code, "一覧：GETは不可。検索と同じ権限の扱い");
        }

        // 入力検査（400。何も書かない）。
        async Task Bad(string label, string code, object body)
        {
            var r = await m.Post(SearchPath(E1), body);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"検索：{label} は400 {code}");
        }
        await Bad("本文が配列", "body", new[] { 1 });
        await Bad("項目の欠落", "body", new { });
        await Bad("余分な項目", "body", new { query = "対象", extra = 1 });
        await Bad("別名の項目", "body", new { q = "対象" });
        await Bad("queryが数値", "query", new { query = 1 });
        await Bad("queryがnull", "query", new { query = (string?)null });
        await Bad("queryが1文字", "query", new { query = "あ" });
        await Bad("queryが空白だけ", "query", new { query = "    " });
        await Bad("queryが51字", "query", new { query = new string('あ', 51) + Sentinel });
        await Bad("queryに改行", "query", new { query = "対象\n演奏" });
        await Bad("queryに制御文字", "query", new { query = "対象\u0001演奏" });
        var okLong = await m.Post(SearchPath(E1), new { query = new string('あ', 50) });
        Check(okLong.Code == 200, "queryが50字ちょうどは受け付ける");
        var lone = await m.Send(HttpMethod.Post, SearchPath(E1), "{\"query\":\"\\ud800ab\"}");
        Check(lone.Code == 400 && Code(lone) == "query", "孤立サロゲートのqueryは400 query");
        Check((await m.Send(HttpMethod.Post, SearchPath(E1), "{broken")).Code == 400 && (await m.Send(HttpMethod.Post, SearchPath(E1), "{}", contentType: "text/plain")).Code is 400 or 415, "壊れたJSON・Content-Type違いは拒否");
        Check((await m.Send(HttpMethod.Post, SearchPath(E1), new string(' ', ProxySubjectEndpoints.BodyLimit + 1))).Code is 400 or 413, "本文上限（32KiB）を超えると拒否");
        Check((await m.Send(HttpMethod.Post, SearchPath(E1) + "?x=1", "{\"query\":\"対象\"}")).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, SearchPath(E1), "{\"query\":\"対象\"}", sendOrigin: false)).Code == 403 && (await m.Send(HttpMethod.Post, SearchPath(E1), "{\"query\":\"対象\"}", origin: "https://evil.invalid")).Code == 403, "Originなし・別Originは403");
        Check((await m.Send(HttpMethod.Post, SearchPath(E1), "{\"query\":\"対象\"}", csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
        Check((await m.Get(SearchPath(E1))).Code is 404 or 405 && (await m.Get(SubjectPath(E1))).Code is 404 or 405, "GETでは検索・現状読取できない");

        // ---- 現状読取 ------------------------------------------------------------------------------------
        var vBefore = (await Views(h)).Count; var c1 = await Counts(h); var fp1 = await Fp(h);
        var rd = await m.Post(SubjectPath(E1), new { userId = s1.Id });
        Check(rd.Code == 200 && rd.Headers.Contains("no-store"), "担当管理者の現状読取は200・no-store " + rd.Body);
        var j = rd.Json();
        Check(Keys(j).SequenceEqual(["displayName", "maxPicks", "ownPhaseSongs", "phaseId", "questions", "selfState", "slots", "userId"]), "現状の項目（displayName・maxPicks・ownPhaseSongs・phaseId・questions・selfState・slots・userId）");
        Check(j.GetProperty("userId").GetString() == s1.Id && j.GetProperty("displayName").GetString() == "対象 演奏者" && j.GetProperty("selfState").GetString() == "performer" &&
              j.GetProperty("phaseId").GetString() == E1 + ":custom" && j.GetProperty("maxPicks").GetInt32() == 3, "対象者・参加状態・実効フェーズ・曲数上限");
        Check(j.GetProperty("ownPhaseSongs").GetInt32() == 1, "ownPhaseSongs は実効フェーズの枠がある曲数（別フェーズの枠は数えない）");
        var slots = j.GetProperty("slots").EnumerateArray().ToArray();
        Check(slots.Length == 3 && slots.All(x => Keys(x).SequenceEqual(["partName", "slotId", "songId"])) &&
              slots.Select(x => x.GetProperty("slotId").GetString()).SequenceEqual(["px-a", "px-b", "px-c"]) && slots[0].GetProperty("partName").GetString() == "Vocal" && slots[1].GetProperty("partName").GetString() == "Guitar" &&
              slots[0].GetProperty("songId").GetString() == E1 + ":song1", "枠は本人の枠だけ（枠ID順・パート名つき。他イベントの枠は含めない）");
        var qs = j.GetProperty("questions").EnumerateArray().ToArray();
        Check(qs.All(x => Keys(x).SequenceEqual(["id", "required", "text", "type", "updatedAt", "value"])) && qs.Select(x => x.GetProperty("id").GetString()).SequenceEqual(["px-q1", "px-q2", "px-q5"]),
            "設問は有効なものだけ（使用停止・削除済み・他イベントは含めない）。設問順");
        Check(qs[0].GetProperty("value").GetString() == "YES" && qs[0].GetProperty("updatedAt").GetString() == "2026-02-03T04:05:06.000Z" && qs[0].GetProperty("required").GetBoolean() && qs[0].GetProperty("type").GetString() == "YesNo" &&
              qs[1].GetProperty("value").GetString() == Secret && qs[1].GetProperty("updatedAt").GetString() == "2026-02-04T04:05:06.000Z", "回答の値と updatedAt は保存値そのまま（expectedAt と同じ値）");
        var stored = await h.Db(async d => (await d.EventQuestionAnswers.AsNoTracking().Where(x => x.UserId == s1.Id && x.QuestionId == "px-q1").SingleAsync()).UpdatedAt);
        Check(qs[0].GetProperty("updatedAt").GetString() == stored, "updatedAt は EventQuestionAnswers.UpdatedAt と文字列として一致する");
        Check(qs[2].GetProperty("value").GetString() == "" && qs[2].GetProperty("updatedAt").GetString() == "2026-02-06T04:05:06.000Z", "消した回答は value が空文字・updatedAt は行の値");
        var rd2 = await a.Post(SubjectPath(E1), new { userId = s2.Id });
        var j2 = rd2.Json();
        Check(rd2.Code == 200 && j2.GetProperty("selfState").GetString() == "spectator" && j2.GetProperty("slots").GetArrayLength() == 0 && j2.GetProperty("ownPhaseSongs").GetInt32() == 0 &&
              j2.GetProperty("questions").EnumerateArray().All(x => x.GetProperty("value").GetString() == "" && x.GetProperty("updatedAt").GetString() == ""), "全体管理者（担当外）も読める。観覧者は slots 空・回答の行が無ければ value／updatedAt は空文字");
        var rd3 = await m.Post(SubjectPath(E1), new { userId = s3.Id });
        Check(rd3.Json().GetProperty("selfState").GetString() == "none" && rd3.Json().GetProperty("slots").GetArrayLength() == 0, "削除済みの曲の枠だけの利用者は none");
        var rdAdmin = await m.Post(SubjectPath(E1), new { userId = admin.Id });
        Check(rdAdmin.Code == 200 && rdAdmin.Json().GetProperty("userId").GetString() == admin.Id, "他の管理者を対象にするのは可");
        var rdE2 = await o.Post(SubjectPath(E2), new { userId = s1.Id });
        Check(rdE2.Code == 200 && rdE2.Json().GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("slotId").GetString()).SequenceEqual(["px-f"]) &&
              rdE2.Json().GetProperty("questions").EnumerateArray().Select(x => x.GetProperty("value").GetString()).SequenceEqual(["他イベントの回答"]), "他イベントの担当管理者は自分のイベントの現状だけを読む");
        Check(!rd.Body.Contains("example.invalid") && !rd.Body.Contains("@") && !rd2.Body.Contains("@"), "現状読取の応答にメールを出さない");
        Check(fp1 == await Fp(h), "現状読取は登録・観覧・回答・コメント・操作記録・通知を変更しない");

        // ---- 対象者の条件（不明・停止中・未確認・本人は区別しない400） ------------------------------------------------
        var c2 = await Counts(h);
        var invalid = new[]
        {
            await m.Post(SubjectPath(E1), new { userId = disabled.Id }), await m.Post(SubjectPath(E1), new { userId = unconfirmed.Id }),
            await m.Post(SubjectPath(E1), new { userId = "no-such-user" }), await m.Post(SubjectPath(E1), new { userId = manager.Id }), await a.Post(SubjectPath(E1), new { userId = admin.Id }),
            await m.Post(SubjectPath(E1), new { userId = new string('x', 128) })
        };
        Check(invalid.All(r => r.Code == 400 && Code(r) == "subjectId") && invalid.Select(r => r.Body).Distinct().Count() == 1 && invalid.Select(r => r.Headers).Distinct().Count() == 1,
            "停止中・メール未確認・不明・本人（担当管理者・全体管理者とも）は同じ400 subjectId（本文・ヘッダーが同一）");
        Check(Diff(c2, await Counts(h)) == "", "対象者が不適格なときは監査も書かない");
        async Task BadSubject(string label, string code, object body, string? raw = null)
        {
            var r = raw is null ? await m.Post(SubjectPath(E1), body) : await m.Send(HttpMethod.Post, SubjectPath(E1), raw);
            Check(r.Code == 400 && Code(r) == code && !r.Body.Contains(Sentinel), $"現状読取：{label} は400 {code}");
        }
        await BadSubject("本文が配列", "body", new[] { 1 });
        await BadSubject("項目の欠落", "body", new { });
        await BadSubject("余分な項目", "body", new { userId = s1.Id, extra = 1 });
        await BadSubject("別名の項目", "body", new { subjectId = s1.Id });
        await BadSubject("userIdが数値", "subjectId", new { userId = 1 });
        await BadSubject("userIdがnull", "subjectId", new { userId = (string?)null });
        await BadSubject("userIdが空", "subjectId", new { userId = "" });
        await BadSubject("userIdが129字", "subjectId", new { userId = new string('x', 129) + Sentinel });
        await BadSubject("userIdに制御文字", "subjectId", new { userId = "a\nb" });
        await BadSubject("孤立サロゲートのuserId", "subjectId", new { }, "{\"userId\":\"\\ud800ab\"}");
        Check((await m.Send(HttpMethod.Post, SubjectPath(E1) + "?userId=" + s1.Id, "{\"userId\":\"" + s1.Id + "\"}")).Code == 400, "対象者IDをクエリへ置くと400（本文だけで受ける）");
        Check(Diff(c2, await Counts(h)) == "", "入力不正では何も書かない");

        // ---- 閲覧の監査 ----------------------------------------------------------------------------------
        var views = await Views(h);
        Check(views.Count == vBefore + 5 && Diff(c1, await Counts(h)) == "Audits:+5", "監査は成功した現状読取だけ（s1・s2・s3・他の管理者・E2のs1の5行）。再取得は増やさない");
        var first = views.Single(v => v.EntityId == E1 && v.Detail == "代理操作のため回答を閲覧：対象＝対象 演奏者");
        Check(first.ActorId == manager.Id && first.At == h.Clock.Now.ToUnixTimeSeconds() && first.Id.StartsWith("pxv:") && first.Id.Length <= 80, "監査は Action=ProxySubjectViewed・操作者＝管理者・EntityId＝イベントID・Id接頭辞 pxv:");
        Check(views.All(v => !v.Detail!.Contains('@') && !v.Detail.Contains("example.invalid") && !v.Detail.Contains(Secret) && !v.Detail.Contains(s1.Id) && !v.Detail.Contains(manager.Id) && !v.Id.Contains(s1.Id)),
            "監査にメール・利用者ID・回答の値を書かない（対象者の表示名だけ）");
        var dupBefore = (await Views(h)).Count;
        await m.Post(SubjectPath(E1), new { userId = s1.Id });
        Check((await Views(h)).Count == dupBefore, "同じ管理者・イベント・対象者の10分以内の再取得は監査行を増やさない");
        h.Clock.Advance(TimeSpan.FromMinutes(9)); await m.Post(SubjectPath(E1), new { userId = s1.Id });
        Check((await Views(h)).Count == dupBefore, "9分後もまだ増やさない");
        await a.Post(SubjectPath(E1), new { userId = s1.Id });
        Check((await Views(h)).Count == dupBefore + 1, "別の管理者の閲覧は別に記録する");
        h.Clock.Advance(TimeSpan.FromMinutes(2)); await m.Post(SubjectPath(E1), new { userId = s1.Id });
        Check((await Views(h)).Count == dupBefore + 2, "10分を過ぎると再び記録する");
        // 監査の書込みに失敗したら回答を返さない（監査の挿入を失敗させるトリガーを一時的に置く）。
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        var failBefore = (await Views(h)).Count;
        await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER px_fail BEFORE INSERT ON \"Audits\" WHEN NEW.\"Action\" = 'ProxySubjectViewed' BEGIN SELECT RAISE(ABORT, 'forced'); END;"));
        var failed = await m.Post(SubjectPath(E1), new { userId = s1.Id });
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER px_fail"));
        Check(failed.Code == 500 && !failed.Body.Contains(Secret) && !failed.Body.Contains("forced") && (await Views(h)).Count == failBefore, "監査を書けないときは500で回答を返さない（詳細も返さない）");
        Check((await m.Post(SubjectPath(E1), new { userId = s1.Id })).Code == 200 && (await Views(h)).Count == failBefore + 1, "トリガー除去後は再び成功し、監査を1行書く");
        h.Clock.Now = clock0;

        // ---- 既存APIの不変 -------------------------------------------------------------------------------------
        var al = await m.Get($"/api/ui/events/{E1}/questions/answers");
        Check(al.Code == 200 && (await m.Post($"/api/ui/events/{E1}/admins/candidates", new { query = "対象" })).Code == 200 && (await m.Get($"/api/ui/events/{E1}/admins/editor")).Code == 200, "既存の回答一覧・担当管理者の候補検索・編集用読取は従来どおり");
        var audit = await m.Get($"/api/ui/events/{E1}/audit");
        var auditRows = audit.Json().GetProperty("rows").EnumerateArray().Where(x => x.GetProperty("action").GetString() == "代理操作での回答閲覧").ToArray();
        Check(audit.Code == 200 && auditRows.Length > 0 && auditRows.All(x => x.GetProperty("entityKind").GetString() == "イベント" && x.GetProperty("detail").GetString()!.StartsWith("代理操作のため回答を閲覧：対象＝")), "イベント監査ログに「代理操作での回答閲覧」として表示される（ラベル）");
        Check(!audit.Body.Contains(Secret) && !audit.Body.Contains("example.invalid"), "監査ログの応答に回答の値・メールが出ない");
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Secret) && !h.Logs.Text.Contains(Sentinel), "ログへメール・回答・入力値を出さない");
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.ProxySearchUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("px-lim-s"); await SeedEvent(limited, "px-lim", mgr);
            var s = await limited.SeedUser("px-lim-target", "上限 対象");
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(SearchPath("px-lim"), new { query = "上限" })).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "検索のユーザー別の流量制限（4回目から429）");
            Check((await c.Post(SubjectPath("px-lim"), new { userId = s.Id })).Code == 200, "検索の制限は現状読取を巻き込まない");
            var mgr2 = await limited.SeedUser("px-lim-s2"); await SeedEvent(limited, "px-lim2", mgr2);
            var (c2, _) = await limited.Login(mgr2);
            Check((await c2.Post(SearchPath("px-lim2"), new { query = "上限" })).Code == 200, "ユーザー別の制限は他の利用者へ及ばない");
            // 429でも入力・権限の情報を漏らさない（本文は固定）。
            var r = await c.Post(SearchPath("px-lim"), new { query = "上限" });
            Check(r.Code == 429 && !r.Body.Contains("上限"), "429の本文は固定語");
        }
        await using (var limited = await Harness.StartAsync(o => o.ProxySubjectUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("px-lim-r"); await SeedEvent(limited, "px-lim", mgr);
            var s = await limited.SeedUser("px-lim-target2", "上限 対象");
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(SubjectPath("px-lim"), new { userId = s.Id })).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "現状読取のユーザー別の流量制限（4回目から429）");
            Check((await c.Post(SearchPath("px-lim"), new { query = "上限" })).Code == 200, "現状読取の制限は検索を巻き込まない");
            // 429では監査を増やさない（10分以内は1行）。
            var views = await Views(limited);
            Check(views.Count == 1, "429では監査を増やさない");
        }
    }
}
