using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Data;
using static Checks;

/// <summary>
/// 承認・否認の履歴（<c>ApprovalRecords</c>。サービス管理の「監査履歴」）の検査。実HTTP経路・合成DB。
/// 書込み（招待の依頼の判断が、判断と同じコミットで1行を残す）・読取（権限・列・並び・詳細・削除済みの申請者）・申請者の削除による理由の消去を確かめる。
/// </summary>
static class ApprovalHistoryChecks
{
    const string List = "/api/ui/admin/approval-history";

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("ah-admin", "承認履歴 管理者", admin: true);
        var applicant = await h.SeedUser("ah-applicant", "承認履歴 申請者");
        var gone = await h.SeedUser("ah-gone", "承認履歴 削除済み");
        var manager = await h.SeedUser("ah-manager", "承認履歴 担当");
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin); var (m, _) = await h.Login(manager);

        // ---- 書込み：招待の依頼を判断すると、申請理由・判断理由つきの1行が残る -----------------------------------------------------------
        var rid = Guid.NewGuid().ToString();
        await h.Db(async d =>
        {
            d.InvitationRequests.Add(new InvitationRequest { Id = rid, UserId = applicant.Id, Reason = "合成の申請理由です", Count = 2, Days = 3, Status = "Pending", Created = h.Clock.Now.ToUnixTimeSeconds() - 60 });
            await d.SaveChangesAsync();
        });
        var decide = await a.Post($"/api/ui/administration/invitations/requests/{rid}/decision", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["decision"] = "Rejected", ["comment"] = "合成の\r\n否認理由" });
        Check(decide.Code == 200, "招待の依頼を否認できる。実際：" + decide.Code + decide.Body);
        var rec = await h.Db(d => d.ApprovalRecords.AsNoTracking().SingleAsync(r => r.RequestId == rid));
        Check(rec.Kind == "InvitationRequest" && rec.ApplicantId == applicant.Id && rec.ReviewerId == admin.Id && rec.Result == "Rejected" && rec.Summary == "招待リンクの発行（2人・3日）"
              && rec.ApplicantReason == "合成の申請理由です" && rec.DecisionReason == "合成の 否認理由" && rec.DecidedAt >= rec.RequestedAt, "判断と同時に承認履歴が1行残る（申請理由・判断理由つき。改行は空白）");
        var retry = await a.Post($"/api/ui/administration/invitations/requests/{rid}/decision", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["decision"] = "Approved", ["comment"] = "" });
        Check(retry.Code != 200 && await h.Db(d => d.ApprovalRecords.AsNoTracking().CountAsync(r => r.RequestId == rid)) == 1, "判断済みの依頼を再び判断できず、履歴も増えない");

        // 削除済みの申請者の行と、イベントに属する申請の行を直接入れる（他の種類の書込みは各サービスの検査で確かめる）
        var goneId = Guid.NewGuid().ToString(); var eventId = "ah-e1";
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = eventId, Title = "承認履歴の合成イベント", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成",
                ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                Phases = [new EventPhase { Id = eventId + ":hidden", EventId = eventId, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                Admins = [new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }]
            });
            var t = h.Clock.Now.ToUnixTimeSeconds();
            d.ApprovalRecords.Add(new ApprovalRecord { Id = goneId, Kind = "SelfRelease", RequestId = "ah-req-gone", EventId = eventId, ApplicantId = gone.Id, ReviewerId = manager.Id, Result = "Approved", RequestedAt = t - 500, DecidedAt = t - 400, Summary = "イベント「承認履歴の合成イベント」の演奏パートの取り消し", ApplicantReason = "削除前の申請理由", DecisionReason = null });
            d.AccountDeletionRequests.Add(new AccountDeletionRequest { Id = "ah-del", UserId = gone.Id, Reason = "", Status = "Approved", CreatedAt = t - 350, DecidedAt = t - 300, DecidedBy = admin.Id });
            await d.SaveChangesAsync();
            d.DeletedAccounts.Add(new DeletedAccount { UserId = gone.Id, DeletedAt = t - 300, RecoveryKeyHash = new string('a', 64), RequestId = "ah-del" });
            await d.SaveChangesAsync();
        });

        // ---- 読取：権限 -----------------------------------------------------------------------------------------------------------------
        Check((await anon.Get(List)).Code == 401, "未認証の承認履歴は401");
        var denied = new[] { await m.Get(List), await m.Get(List + "/" + rec.Id) };
        Check(denied[0].Code == 404 && denied[1].Code == 404, "担当管理者は404（全体管理者だけ）");
        Check((await a.Get(List + "?x=1")).Code == 400 && (await a.Get(List + "?before=1.2&before=3.4")).Code == 400 && (await a.Get(List + "?from=2031-02-01&to=2031-01-01")).Code == 400, "未知・重複の問合せ・逆順の期間は400");

        var badQ = new[] { "?limit=7", "?result=Other", "?applicant=", "?actor=x", "?scope=システム", "?reviewer=%00", "?action=x" };
        Check((await Task.WhenAll(badQ.Select(q => a.Get(List + q)))).All(r => r.Code == 400), "監査履歴の絞り込みは 件数・申請者・申請事項・確認者・結果だけ（操作履歴用の指定は400）");

        // ---- 読取：一覧 -----------------------------------------------------------------------------------------------------------------
        var ok = await a.Get(List);
        Check(ok.Code == 200 && ok.Headers.Contains("no-store"), "全体管理者は200・no-store");
        var root = ok.Json();
        Check(root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["next", "recordedSince", "rows", "truncated"]), "応答の項目は next・recordedSince・rows・truncated だけ");
        var rows = root.GetProperty("rows").EnumerateArray().ToArray();
        Check(rows.All(r => r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["applicant", "at", "id", "result", "reviewer", "summary"])), "行の項目は 時刻・申請者・申請事項・確認者・承認／否認（と詳細用のid）だけ");
        var mine = rows.Single(r => r.GetProperty("id").GetString() == rec.Id.ToString());
        Check(mine.GetProperty("applicant").GetString() == "承認履歴 申請者" && mine.GetProperty("reviewer").GetString() == "承認履歴 管理者" && mine.GetProperty("result").GetString() == "Rejected", "申請者・確認者は表示名で出る");
        var goneRow = rows.Single(r => r.GetProperty("id").GetString() == goneId);
        Check(goneRow.GetProperty("applicant").GetString() == "削除済みユーザー" && !ok.Body.Contains("承認履歴 削除済み"), "削除済みの申請者は表示名を出さず「削除済みユーザー」");
        // ---- 列の絞り込みと件数 -------------------------------------------------------------------------------------------------------------
        static JsonElement[] Rows(Resp r) => r.Json().GetProperty("rows").EnumerateArray().ToArray();
        var rej = Rows(await a.Get(List + "?result=Rejected")); var app = Rows(await a.Get(List + "?result=Approved"));
        Check(rej.Length > 0 && app.Length > 0 && rej.All(r => r.GetProperty("result").GetString() == "Rejected") && app.All(r => r.GetProperty("result").GetString() == "Approved") && rej.Length + app.Length == rows.Length, "承認・否認で絞り込める");
        var byApplicant = Rows(await a.Get(List + "?applicant=" + Uri.EscapeDataString("申請者")));
        Check(byApplicant.Length > 0 && byApplicant.All(r => r.GetProperty("applicant").GetString()!.Contains("申請者")) && byApplicant.All(r => r.GetProperty("id").GetString() != goneId), "申請者の部分一致で絞り込める（削除済みユーザーは表示名で当たらない）");
        Check(Rows(await a.Get(List + "?applicant=" + Uri.EscapeDataString("削除済み"))).Any(r => r.GetProperty("id").GetString() == goneId), "削除済みユーザーは「削除済みユーザー」で絞り込める");
        Check(Rows(await a.Get(List + "?reviewer=" + Uri.EscapeDataString("履歴 管理者"))).Length > 0 && Rows(await a.Get(List + "?reviewer=zzzz")).Length == 0, "確認者の部分一致で絞り込める");
        Check(Rows(await a.Get(List + "?summary=" + Uri.EscapeDataString("招待リンク"))).All(r => r.GetProperty("summary").GetString()!.Contains("招待リンク")) && Rows(await a.Get(List + "?summary=" + Uri.EscapeDataString("招待リンク"))).Length > 0, "申請事項の部分一致で絞り込める");
        Check(Rows(await a.Get(List + "?limit=20&result=Rejected&applicant=" + Uri.EscapeDataString("申請者"))).All(r => r.GetProperty("result").GetString() == "Rejected" && r.GetProperty("applicant").GetString()!.Contains("申請者")), "複数の列の指定はすべて満たす行だけ（AND）");
        Check(Rows(await a.Get(List + "?limit=20")).Length <= 20, "件数を指定できる");
        var times = rows.Select(r => r.GetProperty("at").GetString()!).ToArray();
        Check(times.SequenceEqual(times.OrderByDescending(x => x, StringComparer.Ordinal)), "判断の新しい順");
        Check(!ok.Body.Contains(applicant.Id) && !ok.Body.Contains(admin.Id) && !ok.Body.Contains("合成の申請理由") && !ok.Body.Contains("否認理由") && !ok.Body.Contains("@"), "一覧にID・メール・理由を出さない");
        Check(root.GetProperty("recordedSince").GetString() is { Length: > 0 }, "記録の開始時刻を返す（それ以前は記録なしと示すため）");

        // ---- 読取：詳細 -----------------------------------------------------------------------------------------------------------------
        var detail = await a.Get(List + "/" + rec.Id);
        var dj = detail.Json();
        Check(detail.Code == 200 && dj.GetProperty("kind").GetString() == "招待リンクの依頼" && dj.GetProperty("applicantReason").GetString() == "合成の申請理由です" && dj.GetProperty("decisionReason").GetString() == "合成の 否認理由"
              && !dj.GetProperty("applicantReasonErased").GetBoolean() && dj.GetProperty("eventTitle").ValueKind == System.Text.Json.JsonValueKind.Null, "詳細は申請の種類・申請理由・判断理由を返す");
        var gd = (await a.Get(List + "/" + goneId)).Json();
        Check(gd.GetProperty("eventTitle").GetString() == "承認履歴の合成イベント" && gd.GetProperty("applicantReason").ValueKind == System.Text.Json.JsonValueKind.Null && gd.GetProperty("applicantReasonErased").GetBoolean()
              && gd.GetProperty("decisionReason").ValueKind == System.Text.Json.JsonValueKind.Null, "削除済みの申請者の理由は出さず、消去されたことを示す。理由が無い判断理由は null");
        Check((await a.Get(List + "/not-a-guid")).Code == 404 && (await a.Get(List + "/" + Guid.NewGuid())).Code == 404 && (await a.Get(List + "/" + rec.Id + "?x=1")).Code == 400, "IDの形式違いも404・存在しない404・問合せ400");

        // ---- 申請者の削除で、理由が消える（履歴の行は残る） ---------------------------------------------------------------------------------
        await h.Db(async d =>
        {
            foreach (var st in AccountErasure.Statements(applicant.Id).Where(s => s.Sql.Contains("ApprovalRecords")))
                await d.Database.ExecuteSqlRawAsync(st.Sql, st.Parameters.Select(p => (object)new SqliteParameter(p.Name, p.Value)).ToArray());
        });
        var after = await h.Db(d => d.ApprovalRecords.AsNoTracking().SingleAsync(r => r.RequestId == rid));
        Check(after.ApplicantReason is null && after.DecisionReason is null && after.Summary == rec.Summary && after.Result == "Rejected", "申請者の削除で2つの理由だけ消え、履歴の行（申請事項・結果）は残る");
    }
}
