#pragma warning disable EF1002 // 表名は検査用の固定値（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// イベント設問の回答一覧（管理者のみ。GET .../questions/answers）の検査。実HTTP経路・合成DB・偽の時計。
/// 担当管理者・全体管理者にだけ回答者の表示名と回答を返し、メール・内部IDを返さない。閲覧は Audits へ件数だけの固定要約で残し、同じ管理者・同じイベントの10分以内の再取得では増やさない。
/// </summary>
static class AnswerListChecks
{
    const string Html = "<img src=x onerror=alert(1)>&amp;<script>1</script>", Sentinel = "SENTINEL-ANSWER-LIST-7d2e";
    static string Path(string id) => $"/api/ui/events/{id}/questions/answers";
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
    static async Task<string> AnsFp(Harness h) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.EventQuestionAnswers.AsNoTracking().ToListAsync()).OrderBy(a => a.QuestionId, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal)
            .Select(a => new object?[] { a.QuestionId, a.UserId, a.Value, a.UpdatedAt })));
    static async Task<string> QFp(Harness h) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.EventQuestions.AsNoTracking().ToListAsync()).OrderBy(q => q.Id, StringComparer.Ordinal)
            .Select(q => new object?[] { q.Id, q.EventId, q.Text, q.Type, q.Required, q.Disabled, q.Public, q.PublicText, q.SortOrder, q.DeletedAt })));
    static async Task<List<Audit>> Views(Harness h) => await h.Db(async d => (await d.Audits.AsNoTracking().Where(a => a.Action == EventAnswerListService.ViewedAction).ToListAsync()).OrderBy(a => a.At).ThenBy(a => a.Id, StringComparer.Ordinal).ToList());

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の回答一覧 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static EventQuestion Q(string id, string eventId, string text, string type, int sort, bool disabled = false, bool pub = false, bool publicText = false, string? deletedAt = null) =>
        new() { Id = id, EventId = eventId, Text = text, Type = type, Required = false, Disabled = disabled, Public = pub, PublicText = publicText, SortOrder = sort, DeletedAt = deletedAt };
    static EventQuestionAnswer A(string qid, string userId, string? value, string at = "2031-01-01T00:00:00.000Z") => new() { QuestionId = qid, UserId = userId, Value = value, UpdatedAt = at };

    public static async Task RunAsync(Harness h)
    {
        var clock0 = h.Clock.Now; // 10分デデュープの検査で共有の偽の時計を進めるため、最後に元へ戻す（後続の検査は初期時刻を前提にしている）
        var admin = await h.SeedUser("al-admin", "回答 全体管理", admin: true);
        var manager = await h.SeedUser("al-manager", "回答 担当");
        var other = await h.SeedUser("al-other", "回答 他担当");
        var general = await h.SeedUser("al-general", "回答 一般");
        var a1 = await h.SeedUser("al-ans1", "回答者いち"); var a2 = await h.SeedUser("al-ans2", "回答者に"); var a3 = await h.SeedUser("al-ans3", "回答者さん");
        var gone = await h.SeedUser("al-gone", "退会者の名前");
        const string E1 = "al-e1", E2 = "al-e2", E3 = "al-e3", EE = "al-empty";
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other); await SeedEvent(h, E3, manager); await SeedEvent(h, EE, manager);
        var longText = new string('あ', 600);
        await h.Db(async d =>
        {
            d.EventQuestions.AddRange(
                Q("al-q1", E1, "出席しますか", "YesNo", 0), // 集計も本文も非公開でも、管理者には回答を見せる
                Q("al-q2", E1, "ひとこと", "Text", 1, pub: true, publicText: false),
                Q("al-q3", E1, "停止中の設問", "YesNo", 2, disabled: true),
                Q("al-q4", E1, "回答が無い設問", "Text", 3),
                Q("al-q5", E1, "削除済みの設問", "Text", 4, deletedAt: "2026-02-01T00:00:00.000Z"),
                Q("al-q6", E1, "形式外・空白", "YesNo", 5),
                Q("al-o1", E2, "他イベントの設問", "Text", 0),
                Q("al-e3q", E3, "別のイベントの設問", "YesNo", 0));
            await d.SaveChangesAsync();
            d.EventQuestionAnswers.AddRange(
                A("al-q1", a1.Id, "YES", "2031-01-01T00:00:03.000Z"), A("al-q1", a2.Id, " NO ", "2031-01-01T00:00:02.000Z"), A("al-q1", gone.Id, "YES", "2031-01-01T00:00:01.000Z"),
                A("al-q2", a1.Id, Html, "2031-01-01T00:00:03.000Z"), A("al-q2", a2.Id, "一行目\r\n二行目\u0000‮末尾  ", "2031-01-01T00:00:02.000Z"), A("al-q2", a3.Id, longText, "2031-01-01T00:00:01.000Z"),
                A("al-q3", a1.Id, "NO"),
                A("al-q6", a1.Id, "MAYBE"), A("al-q6", a2.Id, "   "), A("al-q6", a3.Id, null),
                A("al-o1", a1.Id, Sentinel),
                A("al-e3q", a1.Id, "YES"));
            var u = await d.Users.SingleAsync(x => x.Id == gone.Id); u.Enabled = false; // 無効化（退会）した利用者
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager); var (a, _) = await h.Login(admin); var (o, _) = await h.Login(other); var (g, _) = await h.Login(general);

        // ---- 認証・権限・404統一 ------------------------------------------------------------------------------
        var before = await Counts(h); var ansBefore = await AnsFp(h); var qBefore = await QFp(h);
        Check((await anon.Get(Path(E1))).Code == 401, "未認証の回答一覧は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Get(Path(E1))).Code == 403, "限定Cookie(" + kind + ")は回答一覧を閲覧できない（403）");
        }
        var general404 = await g.Get(Path(E1)); var other404 = await o.Get(Path(E1)); var unknown404 = await m.Get(Path("al-unknown"));
        Check(general404.Code == 404 && other404.Code == 404 && unknown404.Code == 404, "一般利用者・他イベントの担当管理者・不明なイベントは404");
        Check(general404.Body == other404.Body && other404.Body == unknown404.Body && general404.Headers == other404.Headers && other404.Headers == unknown404.Headers, "404は本文もヘッダーも同一（存在を区別させない）");
        Check(!general404.Body.Contains(E1) && !general404.Body.Contains("出席しますか"), "404に設問・イベントの内容を出さない");
        Check((await m.Get(Path(E2))).Code == 404, "担当でない別イベントは404");
        Check((await m.Get(Path(E1) + "?x=1")).Code == 400 && (await m.Send(HttpMethod.Get, Path(E1), "{}", sendOrigin: false, csrfHeader: false)).Code == 400, "クエリ文字列・本文は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), "{}")).Code is 404 or 405 && (await m.Send(HttpMethod.Put, Path(E1), "{}")).Code is 404 or 405 && (await m.Send(HttpMethod.Delete, Path(E1))).Code is 404 or 405, "GET以外は受けない");
        Check(Diff(before, await Counts(h)) == "", "拒否された要求はDBへ何も書かない（監査も増えない）");
        var revoked = await h.SeedUser("al-revoked", admin: true); var (rv, rvSession) = await h.Login(revoked);
        Check((await rv.Get(Path(E1))).Code == 200, "（前提）通常セッションの全体管理者は閲覧できる");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = revoked.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Get(Path(E1))).Code == 401, "失効したセッションは401");
        var stale = await h.SeedUser("al-stale", admin: true); var (sk, _) = await h.Login(stale);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == stale.Id)).SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
        Check((await sk.Get(Path(E1))).Code == 401, "SecurityStampが変わったセッションは401");
        var off = await h.SeedUser("al-off", admin: true); var (of, _) = await h.Login(off);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == off.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await of.Get(Path(E1))).Code == 401, "無効化した利用者は401");

        // ---- 応答：担当管理者・全体管理者 ---------------------------------------------------------------------
        var r = await m.Get(Path(E1));
        Check(r.Code == 200 && r.Headers.Contains("Cache-Control:no-store"), "担当管理者は200・no-store");
        var j = r.Json();
        Check(Joined(Keys(j)) == "questions,truncated" && !j.GetProperty("truncated").GetBoolean(), "応答のキー集合は固定（questions, truncated）");
        var qs = j.GetProperty("questions").EnumerateArray().ToArray();
        Check(qs.Select(q => q.GetProperty("text").GetString()).SequenceEqual(["出席しますか", "ひとこと", "停止中の設問", "回答が無い設問", "形式外・空白"]), "設問は表示順・削除済みは含めず・使用停止中と回答の無い設問は含む");
        Check(qs.All(q => Joined(Keys(q)) == "answers,disabled,text,truncated,type" && !q.GetProperty("truncated").GetBoolean()), "設問のキー集合は固定（answers, disabled, text, truncated, type）");
        Check(qs.SelectMany(q => q.GetProperty("answers").EnumerateArray()).All(x => Joined(Keys(x)) == "at,displayName,userId,value"), "回答のキー集合は固定（at, displayName, userId, value。userIdは管理者の参加者表が本人の回答を引くため）");
        Check(qs[2].GetProperty("disabled").GetBoolean() && !qs[0].GetProperty("disabled").GetBoolean() && qs[0].GetProperty("type").GetString() == "YesNo" && qs[1].GetProperty("type").GetString() == "Text", "使用停止と形式を示す");
        var q1 = qs[0].GetProperty("answers").EnumerateArray().ToArray();
        Check(q1.Length == 3 && q1[0].GetProperty("displayName").GetString() == "回答者いち" && q1[0].GetProperty("value").GetString() == "YES" && q1[1].GetProperty("displayName").GetString() == "回答者に" && q1[1].GetProperty("value").GetString() == "NO", "選択式は現在の表示名と選択肢の文言（YES/NO・前後の空白は除く）・回答の新しい順");
        Check(q1[2].GetProperty("displayName").ValueKind == JsonValueKind.Null && q1[2].GetProperty("value").GetString() == "YES", "無効化・退会した利用者は表示名なし（null）で回答だけ表示する");
        Check(q1[0].GetProperty("at").GetString() == "2031-01-01T00:00:03.000Z", "回答日時を返す");
        var q2 = qs[1].GetProperty("answers").EnumerateArray().ToArray();
        Check(q2[0].GetProperty("value").GetString() == Html, "HTMLを含む回答はそのまま文字として返す（無害化・実体化しない）");
        Check(q2[1].GetProperty("value").GetString() == "一行目\n二行目末尾", "記述式は制御・書式文字を除き改行を正規化し、前後の空白を除く");
        var lv = q2[2].GetProperty("value").GetString()!;
        Check(lv.Length == EventAnswerListService.ValueMax + 1 && lv.EndsWith("…") && lv[..EventAnswerListService.ValueMax] == longText[..EventAnswerListService.ValueMax], "記述式の長い回答は500字で切り「…」を付ける");
        Check(qs[3].GetProperty("answers").GetArrayLength() == 0 && qs[4].GetProperty("answers").GetArrayLength() == 0, "回答が無い設問・形式外や空白だけの回答は空の一覧（未回答扱い）");
        Check(!r.Body.Contains(Sentinel) && !r.Body.Contains("他イベントの設問"), "他イベントの設問・回答を含めない");
        Check(qs[2].GetProperty("answers").EnumerateArray().Single().GetProperty("value").GetString() == "NO", "使用停止中の設問の過去の回答も表示する");
        var ra = await a.Get(Path(E1));
        Check(ra.Code == 200 && ra.Json().GetProperty("questions").GetArrayLength() == 5, "全体管理者は担当でなくても閲覧できる");

        // ---- メール・内部ID・認証情報を返さない ---------------------------------------------------------------
        var secrets = new List<string> { "@example.invalid", "event-admin-", "PasswordHash", "SecurityStamp", "ConcurrencyStamp", "NormalizedEmail" };
        foreach (var u in new[] { admin, manager, other, general }) secrets.Add(u.Id); // 回答者のID（a1〜gone）は、管理者の参加者表が本人の回答を引くため返す。回答者以外のIDは返さない
        await h.Db(async d => { foreach (var u in await d.Users.AsNoTracking().ToListAsync()) { secrets.Add(u.SecurityStamp!); if (u.PasswordHash is not null) secrets.Add(u.PasswordHash); } });
        foreach (var body in new[] { r.Body, ra.Body }) foreach (var s in secrets) Check(!body.Contains(s), "応答にメール・回答者以外の内部ID・認証情報を含めない");
        var auditDump = await h.Db(async d => JsonSerializer.Serialize((await d.Audits.AsNoTracking().ToListAsync()).Select(x => new object?[] { x.Id, x.ActorId, x.Action, x.EntityId, x.At, x.Detail })));
        foreach (var s in new[] { "@example.invalid", "回答者いち", "回答者に", "回答者さん", "退会者の名前", "出席しますか", "ひとこと", "onerror", "一行目", "あああ", Sentinel }) Check(!auditDump.Contains(s), "Audits（全列）へ名前・設問・回答・メールを書かない");
        Check(h.Logs.Text.Length >= 0 && new[] { "回答者いち", "onerror", "一行目", Sentinel, "@example.invalid" }.All(s => !h.Logs.Text.Contains(s)), "ログへ名前・回答・メールを出さない");

        // ---- 閲覧の監査・10分デデュープ ---------------------------------------------------------------------
        var views = await Views(h);
        var mv = views.Where(x => x.ActorId == manager.Id && x.EntityId == E1).ToList();
        Check(mv.Count == 1 && mv[0].Detail == "回答一覧の閲覧（5設問・7件）" && mv[0].At == h.Clock.Now.ToUnixTimeSeconds(), "担当管理者の閲覧は種類＋イベントIDと件数だけの固定要約で1行");
        Check(views.Count(x => x.ActorId == admin.Id && x.EntityId == E1) == 1, "全体管理者の閲覧は別の行（操作者ごと）");
        Check(views.All(x => x.Detail is { } dt && System.Text.RegularExpressions.Regex.IsMatch(dt, @"^回答一覧の閲覧（\d+設問・\d+件）$")), "Detailは件数だけの固定要約");
        var first = mv[0].At;
        Check(Diff(before, await Counts(h)) == "Audits:+3", "閲覧で増えるのはAuditsだけ（取得で3回目までの管理者・失効前の全体管理者）");
        Check(ansBefore == await AnsFp(h) && qBefore == await QFp(h), "回答・設問の行を変更しない");
        var c0 = (await Views(h)).Count;
        for (var i = 0; i < 5; i++) Check((await m.Get(Path(E1))).Code == 200, "再取得は200");
        Check((await Views(h)).Count == c0, "同じ管理者・同じイベントの連打（10分以内）は監査行を増やさない");
        h.Clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Check((await m.Get(Path(E1))).Code == 200 && (await Views(h)).Count == c0, "9分59秒後の再取得も増やさない");
        Check((await m.Get(Path(E3))).Code == 200 && (await Views(h)).Count == c0 + 1, "別のイベントは別に1行");
        Check((await a.Get(Path(E1))).Code == 200 && (await Views(h)).Count == c0 + 1, "別の管理者は自分の10分以内なら増やさない（全体管理者は先に閲覧済み）");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Check((await m.Get(Path(E1))).Code == 200 && (await Views(h)).Count == c0 + 2, "10分後の再取得は新しい行を1つ書く");
        var again = (await Views(h)).Where(x => x.ActorId == manager.Id && x.EntityId == E1).OrderBy(x => x.At).ToList();
        Check(again.Count == 2 && again[1].At - again[0].At == 600 && again[0].At == first, "新しい行は10分後の時刻（時計だけに依存）");
        // 回答が増えた後の要約は件数の更新を反映する（新しい行のDetail）。
        await h.Db(async d => { d.EventQuestionAnswers.Add(A("al-q4", a3.Id, "追加の回答")); await d.SaveChangesAsync(); });
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        var r2 = await m.Get(Path(E1));
        Check(r2.Code == 200 && (await Views(h)).Where(x => x.ActorId == manager.Id && x.EntityId == E1).OrderBy(x => x.At).Last().Detail == "回答一覧の閲覧（5設問・8件）", "回答が増えると次の閲覧の要約の件数も増える");
        var rename = await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == a1.Id)).DisplayName = "改名後の回答者"; await d.SaveChangesAsync(); return 0; });
        var r3 = await m.Get(Path(E1));
        Check(r3.Json().GetProperty("questions")[0].GetProperty("answers")[0].GetProperty("displayName").GetString() == "改名後の回答者", "表示名は常に現在の名前");
        // 監査ログ（既存の閲覧API）へ載り、名前・回答は載らない。
        var audit = await m.Get($"/api/ui/events/{E1}/audit");
        var viewRows = audit.Json().GetProperty("rows").EnumerateArray().Where(x => x.GetProperty("action").GetString() == "回答一覧の閲覧").ToArray();
        Check(audit.Code == 200 && viewRows.Length >= 2 && viewRows.All(x => x.GetProperty("detail").GetString()!.StartsWith("回答一覧の閲覧（")) && !audit.Body.Contains("改名後の回答者") && !audit.Body.Contains(Sentinel), "イベント監査ログに「回答一覧の閲覧」が件数だけの要約で載る");

        // ---- 権限は毎回DBで確認 -----------------------------------------------------------------------------
        await h.Db(async d => { d.EventAdmins.RemoveRange(await d.EventAdmins.Where(x => x.EventId == E3 && x.UserId == manager.Id).ToListAsync()); await d.SaveChangesAsync(); });
        var cBefore = (await Views(h)).Count;
        Check((await m.Get(Path(E3))).Code == 404 && (await Views(h)).Count == cBefore, "担当を外された直後は404（監査も増えない）");

        // ---- 監査の書込み失敗：回答を返さない ----------------------------------------------------------------
        await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER al_fail BEFORE INSERT ON Audits WHEN NEW.Action = 'EventAnswersViewed' BEGIN SELECT RAISE(ABORT, 'synthetic'); END"));
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        var failed = await m.Get(Path(E1));
        Check(failed.Code == 500 && !failed.Body.Contains("回答者") && !failed.Body.Contains("出席") && !failed.Body.Contains(Html) && !failed.Body.Contains("synthetic") && !failed.Body.Contains("Audits"), "監査を書けないときは回答を返さず500（内部情報・回答をechoしない）");
        Check((await Views(h)).Count == cBefore, "失敗時は巻き戻す（監査行を書かない）");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER al_fail"));
        Check((await m.Get(Path(E1))).Code == 200 && (await Views(h)).Count == cBefore + 1, "復旧後は通常どおり返し、監査を書く");
        Check(new[] { "回答者", "onerror", "一行目", Sentinel, "@example.invalid" }.All(s => !h.Logs.Text.Contains(s)), "失敗時もログへ名前・回答・メールを出さない（フレームワークのDB失敗ログに載る合成のトリガー文言は対象外）");

        // ---- 空のイベント -----------------------------------------------------------------------------------
        var re = await m.Get(Path(EE));
        Check(re.Code == 200 && re.Json().GetProperty("questions").GetArrayLength() == 0 && !re.Json().GetProperty("truncated").GetBoolean() && (await Views(h)).Single(x => x.EntityId == EE).Detail == "回答一覧の閲覧（0設問・0件）", "設問が無いイベントは空の一覧・0件の要約");
        h.Clock.Now = clock0;
    }

    /// <summary>件数上限（設問ごと200件・全体1000件）と流量制限。</summary>
    public static async Task RunLimitsAsync()
    {
        await using (var h = await Harness.StartAsync())
        {
            var mgr = await h.SeedUser("al-lim-mgr", "上限 担当"); const string E = "al-lim";
            await SeedEvent(h, E, mgr);
            await h.Db(async d =>
            {
                for (var i = 0; i < 201; i++)
                {
                    var id = "lim-user-" + i.ToString("D3");
                    d.Users.Add(new ApplicationUser { Id = id, UserName = id, NormalizedUserName = id.ToUpperInvariant(), Email = id + "@example.invalid", NormalizedEmail = (id + "@example.invalid").ToUpperInvariant(), EmailConfirmed = true, Enabled = true, DisplayName = "上限 " + i.ToString("D3"), SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N") });
                }
                for (var q = 0; q < 7; q++) d.EventQuestions.Add(Q("lim-q" + q, E, "上限の設問 " + q, "Text", q));
                await d.SaveChangesAsync();
                for (var q = 0; q < 7; q++)
                    for (var i = 0; i < 201; i++)
                        d.EventQuestionAnswers.Add(A("lim-q" + q, "lim-user-" + i.ToString("D3"), "回答 " + i, $"2031-01-01T00:{i / 60:D2}:{i % 60:D2}.000Z"));
                await d.SaveChangesAsync();
            });
            var (c, _) = await h.Login(mgr);
            var r = await c.Get(Path(E));
            var j = r.Json(); var qs = j.GetProperty("questions").EnumerateArray().ToArray();
            var lens = qs.Select(q => q.GetProperty("answers").GetArrayLength()).ToArray();
            Check(r.Code == 200 && lens.SequenceEqual([200, 200, 200, 200, 200, 0, 0]), "設問ごとは最大200件・全体で最大1000件（以降の設問は0件）");
            Check(qs.All(q => q.GetProperty("truncated").GetBoolean()) && j.GetProperty("truncated").GetBoolean(), "上限に達した設問と全体に truncated を付ける");
            var firstAnswers = qs[0].GetProperty("answers").EnumerateArray().ToArray();
            Check(firstAnswers[0].GetProperty("value").GetString() == "回答 200" && firstAnswers[199].GetProperty("value").GetString() == "回答 1", "新しい回答から200件（古い1件を省く）");
            var views = await Views(h);
            Check(views.Count == 1 && views[0].Detail == "回答一覧の閲覧（7設問・1000件）", "要約は返した件数");
        }
        await using (var limited = await Harness.StartAsync(o => o.AnswerListUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("al-ulimit"); await SeedEvent(limited, "al-ul", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Get(Path("al-ul"))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（4回目から429）");
            var views = await Views(limited);
            Check(views.Count == 1, "429では監査を増やさない（10分以内は1行）");
        }
        await using (var limited = await Harness.StartAsync(productReadLimit: true))
        {
            var mgr = await limited.SeedUser("al-rlimit"); await SeedEvent(limited, "al-rl", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 183; i++) codes.Add((await c.Get(Path("al-rl"))).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "製品の読取用の流量制限（固定窓180/分。181回目から429）");
        }
    }
}
