using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>全体管理者向けの全体の監査履歴API（GET /api/ui/admin/audit。T63）の検査。実HTTP経路・合成DB。読取専用（何も書かない）。</summary>
static class GlobalAuditChecks
{
    const string Path = "/api/ui/admin/audit";

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("ga-admin", "全体監査 管理者", admin: true);
        var manager = await h.SeedUser("ga-manager", "全体監査 担当");
        var general = await h.SeedUser("ga-general", "全体監査 一般");
        const string E1 = "ga-e1", E2 = "ga-e2";
        await h.Db(async d =>
        {
            foreach (var (id, title, mgr) in new[] { (E1, "全体監査の合成イベント1", manager.Id), (E2, "全体監査の合成イベント2", manager.Id) })
                d.SessionEvents.Add(new SessionEvent
                {
                    Id = id, Title = title, Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成",
                    ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                    Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                    Admins = [new EventAdmin { EventId = id, UserId = mgr, GrantedAt = "2026-01-01T00:00:00.000Z" }]
                });
            d.Audits.Add(new Audit { Id = "ga-a1", ActorId = manager.Id, Action = EventCreationService.AuditAction, EntityId = E1, At = 4_100_000_100 });
            d.Audits.Add(new Audit { Id = "ga-a2", ActorId = manager.Id, Action = EventCreationService.AuditAction, EntityId = E2, At = 4_100_000_200 });
            // 認証・初期設定の監査（QN04＝A）。サービスの定数と同じ操作名・対象
            d.Audits.Add(new Audit { Id = "ga-a3", ActorId = general.Id, Action = "JoinCompleted", EntityId = "invitation:ga-inv", At = 4_100_000_300, Detail = "招待からの登録を完了（メール確認・パスキー登録・有効化・招待の人数を1人分消費）" });
            d.Audits.Add(new Audit { Id = "ga-a4", ActorId = admin.Id, Action = "PrivilegedSetupCompleted", EntityId = "setup:privileged", At = 4_100_000_400, Detail = "特権アカウントの初期設定を完了（メール確認・最初のパスキー登録・有効化・初期化の完了）" });
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin); var (m, _) = await h.Login(manager); var (g, _) = await h.Login(general);

        Check((await anon.Get(Path)).Code == 401, "未認証の全体監査履歴は401");
        var denied = new[] { await m.Get(Path), await g.Get(Path) };
        Check(denied.All(r => r.Code == 404) && denied.Select(r => r.Body).Distinct().Count() == 1, "担当管理者・一般利用者は同じ404（存在を明かさない）");
        Check((await a.Get(Path + "?x=1")).Code == 400, "クエリ文字列は400");

        var ok = await a.Get(Path);
        Check(ok.Code == 200 && ok.Headers.Contains("no-store"), "全体管理者は200・no-store");
        var root = ok.Json();
        var rows = root.GetProperty("rows").EnumerateArray().ToArray();
        Check(root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["rows", "truncated"]), "応答の項目は rows・truncated だけ");
        Check(rows.Length >= 2 && rows.Select(r => r.GetProperty("eventTitle").GetString()).Contains("全体監査の合成イベント1") && rows.Select(r => r.GetProperty("eventTitle").GetString()).Contains("全体監査の合成イベント2"), "イベントをまたいだ記録が、イベント名つきで出る");
        Check(rows.Any(r => r.GetProperty("action").GetString() == "招待からの登録の完了" && r.GetProperty("entityKind").GetString() == "招待" && r.GetProperty("actorDisplayName").GetString() == "全体監査 一般")
              && rows.Any(r => r.GetProperty("action").GetString() == "特権アカウントの初期設定の完了" && r.GetProperty("entityKind").GetString() == "初期設定"), "招待からの登録・特権の初期設定の監査が、操作名つきで全体の監査履歴に出る");
        Check(!ok.Body.Contains("ga-inv") && !ok.Body.Contains("invitation:"), "招待の内部IDを応答に含めない");
        var times = rows.Select(r => r.GetProperty("at").GetString()!).ToArray();
        Check(times.SequenceEqual(times.OrderByDescending(x => x, StringComparer.Ordinal)), "新しい順");
        Check(!ok.Body.Contains(manager.Id) && !ok.Body.Contains(admin.Id), "操作者の内部IDを応答に含めない（表示名だけ）");
    }
}
