#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;
using static EntryChecks;

/// <summary>
/// 詳細（GET /api/ui/events/{id}）へ足した「登録者向けの設問と本人の保存済み回答」（entryQuestions／ownAnswers。WP15 PR③a）の検査。
/// 有効な設問（削除・使用停止・他イベントを除く）を並び順どおりに返し、回答は本人の分だけ。氏名・メール・他人の回答は決して出ない。
/// </summary>
static class QuestionReadChecks
{
    const string Mine = "SENTINEL-OWN-71aa", Theirs = "SENTINEL-OTHER-93cc", Gone = "SENTINEL-GONE-2e5d", OtherEv = "SENTINEL-OTHEREVENT-58b0";
    static string Q(string e, string n) => e + ":" + n;

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("qr-a", "合成 アルファ"); var ub = await h.SeedUser("qr-b", "合成 ブラボー"); var uadm = await h.SeedUser("qr-adm", "合成 全体管理者", admin: true);
        const string E = "qr1", EH = "qr-hidden", EO = "qr-other", EN = "qr-none";
        await SeedEvent(h, E); await SeedEvent(h, EH, active: "hidden"); await SeedEvent(h, EO); await SeedEvent(h, EN);
        await h.Db(async d =>
        {
            EventQuestion Qn(string e, string n, string type, bool req, bool pub, int sort, bool disabled = false, bool deleted = false) =>
                new() { Id = Q(e, n), EventId = e, Text = "合成の設問 " + e + n, Type = type, Required = req, Public = pub, PublicText = pub && type == "Text", Disabled = disabled, SortOrder = sort, DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };
            // 並び順は SortOrder（同順はId）。非公開・必須も返る。停止・削除は返らない。
            d.EventQuestions.AddRange(Qn(E, "q3", "Text", false, false, 3), Qn(E, "q1", "YesNo", true, false, 1), Qn(E, "q2", "Text", false, false, 2), Qn(E, "q4", "Text", true, true, 4, disabled: true), Qn(E, "q5", "YesNo", false, true, 5, deleted: true),
                Qn(EO, "q1", "Text", true, true, 1), Qn(EH, "q1", "YesNo", true, false, 1));
            await d.SaveChangesAsync();
            EventQuestionAnswer An(string q, string u, string? v) => new() { QuestionId = q, UserId = u, Value = v, UpdatedAt = "2026-10-01T00:00:00.000Z" };
            d.EventQuestionAnswers.AddRange(An(Q(E, "q1"), ua.Id, "YES"), An(Q(E, "q2"), ua.Id, Mine), An(Q(E, "q1"), ub.Id, "NO"), An(Q(E, "q2"), ub.Id, Theirs), An(Q(E, "q3"), ub.Id, Theirs),
                An(Q(E, "q4"), ua.Id, Gone), An(Q(E, "q5"), ua.Id, Gone), An(Q(EO, "q1"), ua.Id, OtherEv), An(Q(E, "q3"), ua.Id, null), An(Q(EH, "q1"), ub.Id, "NO"));
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient(); var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (adm, _) = await h.Login(uadm);

        // ---- 本人の設問と回答 ----------------------------------------------------------------------------------------------
        var ra = await a.Get($"/api/ui/events/{E}");
        var ja = ra.Json();
        var qs = ja.GetProperty("entryQuestions");
        Check(ra.Code == 200 && NoStore(ra) && qs.GetArrayLength() == 3 && qs.EnumerateArray().Select(x => x.GetProperty("id").GetString()).SequenceEqual([Q(E, "q1"), Q(E, "q2"), Q(E, "q3")]),
              "有効な設問だけをSortOrder順で返す（停止・削除は返らない。非公開の設問も返る）");
        Check(string.Join(",", qs[0].EnumerateObject().Select(p => p.Name)) == "id,text,type,required" && qs[0].GetProperty("type").GetString() == "YesNo" && qs[0].GetProperty("required").GetBoolean() &&
              qs[1].GetProperty("type").GetString() == "Text" && !qs[1].GetProperty("required").GetBoolean() && qs[1].GetProperty("text").GetString() == "合成の設問 qr1q2",
              "設問は id／text／type／required だけ（Public等の管理情報は返さない）");
        var own = ja.GetProperty("ownAnswers");
        Check(own.EnumerateObject().Count() == 2 && own.GetProperty(Q(E, "q1")).GetString() == "YES" && own.GetProperty(Q(E, "q2")).GetString() == Mine, "ownAnswers は本人の有効な設問への回答だけ（値が空・停止・削除・他イベントの行は含めない）");
        Check(!ra.Body.Contains(Theirs) && !ra.Body.Contains(Gone) && !ra.Body.Contains(OtherEv) && !ra.Body.Contains("合成 ブラボー") && !ra.Body.Contains("@example.invalid") && !ra.Body.Contains("event-admin-"), "他人・停止・削除・他イベントの回答や、メールが応答に出ない");
        Check(!ra.Body.Contains(Q(EO, "q1")), "他イベントの設問は返らない");
        var props = ja.EnumerateObject().Select(p => p.Name).ToArray();
        Check(props[^9] == "phaseId" && props[^8] == "selfState" && props[^7] == "entryQuestions" && props[^6] == "ownAnswers" && props[^5] == "managedSpectators" && props[^4] == "proxyChanges" && props[^3] == "selfReleaseAllowed" && props[^2] == "waitlist" && props[^1] == "entryLock" && props[0] == "id" && props.Contains("publicAnswers") && props.Contains("canComment"), "新しい項目は既存項目の末尾へ追加（既存項目の並び・名前は不変）");

        // 2人目：本人の分だけ
        var rb = await b.Get($"/api/ui/events/{E}");
        var jb = rb.Json().GetProperty("ownAnswers");
        Check(jb.EnumerateObject().Count() == 3 && jb.GetProperty(Q(E, "q1")).GetString() == "NO" && jb.GetProperty(Q(E, "q2")).GetString() == Theirs && jb.GetProperty(Q(E, "q3")).GetString() == Theirs, "別の利用者には本人の回答だけ（2人で相互に漏れない）");
        Check(!rb.Body.Contains(Mine) && !rb.Body.Contains("合成 アルファ"), "別の利用者の応答に他人の回答が出ない");

        // 管理者でも本人の回答だけ
        var radm = await adm.Get($"/api/ui/events/{E}");
        Check(radm.Code == 200 && radm.Json().GetProperty("entryQuestions").GetArrayLength() == 3 && !radm.Json().GetProperty("ownAnswers").EnumerateObject().Any() && !radm.Body.Contains(Mine) && !radm.Body.Contains(Theirs), "全体管理者でも返すのは本人の回答だけ（他人の回答は返さない）");
        var rEmpty = await a.Get($"/api/ui/events/{EN}");
        Check(rEmpty.Code == 200 && rEmpty.Json().GetProperty("entryQuestions").GetArrayLength() == 0 && !rEmpty.Json().GetProperty("ownAnswers").EnumerateObject().Any(), "設問のないイベントは空");

        // ---- 認可（既存の詳細読取と同じ） ------------------------------------------------------------------------------------
        var an = await anon.Get($"/api/ui/events/{E}");
        Check(an.Code == 401 && NoStore(an) && !an.Body.Contains("entryQuestions"), "未認証は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}")).Code == 200, "限定Cookie準備 " + kind);
            var lr = await limited.Get($"/api/ui/events/{E}");
            Check(lr.Code is 401 or 403 && !lr.Body.Contains(Mine) && !lr.Body.Contains("entryQuestions"), "限定Cookie(" + kind + ")では設問も回答も返らない");
        }
        var nf1 = await a.Get("/api/ui/events/qr-unknown"); var nf2 = await a.Get($"/api/ui/events/{EH}");
        Check(nf1.Code == 404 && nf2.Code == 404 && nf1.Body == nf2.Body && !nf2.Body.Contains("合成の設問") && NoStore(nf2), "不明と非公開（非管理者）は同じ404で設問を返さない");
        var rh = await adm.Get($"/api/ui/events/{EH}");
        Check(rh.Code == 200 && rh.Json().GetProperty("entryQuestions").GetArrayLength() == 1 && !rh.Json().GetProperty("ownAnswers").EnumerateObject().Any() && !rh.Body.Contains("\"NO\""), "非公開イベントも管理者は設問を読めるが、他人の回答は返らない");

        // ---- 有効な設問が50件を超える保存データは422（読取の判定不能と同じ扱い。回答値の2000文字はDBのCHECK制約が保証するため読取側は二重に守るだけ） ---
        await h.Db(async d => { for (var i = 0; i < 51; i++) d.EventQuestions.Add(new EventQuestion { Id = Q(EN, "m" + i), EventId = EN, Text = "多", Type = "Text", SortOrder = i }); await d.SaveChangesAsync(); });
        var many = await a.Get($"/api/ui/events/{EN}");
        Check(many.Code == 422 && NoStore(many), "有効な設問が50件を超える保存データは422");
        await h.Db(async d => { await d.EventQuestions.Where(x => x.EventId == EN).ExecuteDeleteAsync(); });
        Check((await a.Get($"/api/ui/events/{EN}")).Code == 200, "上限内へ戻せば200");

        // ---- 読取は何も書かない ---------------------------------------------------------------------------------------------
        var before = await State(h);
        await a.Get($"/api/ui/events/{E}"); await b.Get($"/api/ui/events/{E}");
        Check(before == await State(h), "設問・回答の読取でDBは変わらない");
    }
}
