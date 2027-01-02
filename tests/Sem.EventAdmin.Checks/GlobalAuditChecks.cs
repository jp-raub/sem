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
            // 操作履歴の詳細：操作前後の状態データありの行（サイト設定）・新規作成（操作前なし）・状態データなしの行（導入前の行を想定）
            d.Audits.Add(new Audit { Id = "ga-s1", ActorId = admin.Id, Action = "SiteSettingsUpdated", EntityId = "site", At = 4_100_000_500, BeforeState = AuditState.Build(("サイト名", "旧サイト"), ("保持日数", 90)), AfterState = AuditState.Build(("サイト名", "新サイト\n改行"), ("保持日数", 30)) });
            d.Audits.Add(new Audit { Id = "ga-s2", ActorId = admin.Id, Action = "SystemThemeCreated", EntityId = "thm:ga", At = 4_100_000_600, AfterState = AuditState.Build(("名前", "新しい配色")) });
            d.Audits.Add(new Audit { Id = "ga-m1", ActorId = Sem.Hosting.MigrationApplier.AutoActorId, Action = Sem.Hosting.MigrationApplier.AuditAction, EntityId = "20261230000000_Sample", At = 4_100_000_650, Detail = "count=3 backup=pre-migrate-sample trigger=auto" });
            d.Audits.Add(new Audit { Id = "ga-m2", ActorId = Sem.Authentication.HostEmergencyRecovery.ActorId, Action = Sem.Hosting.BackupRestorer.AuditAction, EntityId = "sample", At = 4_100_000_660 });
            d.Audits.Add(new Audit { Id = "ga-s3", ActorId = admin.Id, Action = "BackupManualRun", EntityId = "backup", At = 4_100_000_700 });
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
        Check(root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["next", "rows", "truncated"]), "応答の項目は next・rows・truncated だけ");
        Check(rows.Length >= 2 && rows.Select(r => r.GetProperty("eventTitle").GetString()).Contains("全体監査の合成イベント1") && rows.Select(r => r.GetProperty("eventTitle").GetString()).Contains("全体監査の合成イベント2"), "イベントをまたいだ記録が、イベント名つきで出る");
        Check(rows.Any(r => r.GetProperty("action").GetString() == "招待からの登録の完了" && r.GetProperty("entityKind").GetString() == "招待" && r.GetProperty("actorDisplayName").GetString() == "全体監査 一般")
              && rows.Any(r => r.GetProperty("action").GetString() == "特権アカウントの初期設定の完了" && r.GetProperty("entityKind").GetString() == "初期設定"), "招待からの登録・特権の初期設定の監査が、操作名つきで全体の監査履歴に出る");
        Check(!ok.Body.Contains("ga-inv") && !ok.Body.Contains("invitation:"), "招待の内部IDを応答に含めない");
        var times = rows.Select(r => r.GetProperty("at").GetString()!).ToArray();
        Check(times.SequenceEqual(times.OrderByDescending(x => x, StringComparer.Ordinal)), "新しい順");
        Check(!ok.Body.Contains(manager.Id) && !ok.Body.Contains(admin.Id), "操作者の内部IDを応答に含めない（表示名だけ）");

        // ---- 5Wの列と詳細（操作前後の状態データ） ----------------------------------------------------------------------------------------
        var site = rows.Single(r => r.GetProperty("id").GetString() == "ga-s1");
        Check(site.GetProperty("scope").GetString() == "システム" && site.GetProperty("item").GetString() == "共通設定／サイトの設定" && site.GetProperty("action").GetString() == "サービス名・説明などの変更" && site.GetProperty("stateRecorded").GetBoolean(), "システムの操作は 操作項目1＝システム・操作項目2＝設定項目・操作内容・状態データあり");
        var ev = rows.First(r => r.GetProperty("id").GetString() == "ga-a1");
        Check(ev.GetProperty("scope").GetString() == "イベント" && ev.GetProperty("item").GetString() == "全体監査の合成イベント1" && !ev.GetProperty("stateRecorded").GetBoolean(), "イベントの操作は 操作項目1＝イベント・操作項目2＝イベント名・状態データなし");
        var d1 = await a.Get(Path + "/ga-s1"); var j1 = d1.Json();
        Check(d1.Code == 200 && j1.GetProperty("stateRecorded").GetBoolean()
              && j1.GetProperty("before").EnumerateArray().Select(x => x.GetProperty("key").GetString() + "=" + x.GetProperty("value").GetString()).SequenceEqual(["サイト名=旧サイト", "保持日数=90"])
              && j1.GetProperty("after").EnumerateArray().Select(x => x.GetProperty("key").GetString() + "=" + x.GetProperty("value").GetString()).SequenceEqual(["サイト名=新サイト 改行", "保持日数=30"]), "詳細は操作前・操作後の状態データを項目名と値で返す（改行は空白）。実際：" + d1.Body);
        var j2 = (await a.Get(Path + "/ga-s2")).Json();
        Check(j2.GetProperty("stateRecorded").GetBoolean() && j2.GetProperty("before").ValueKind == JsonValueKind.Null && j2.GetProperty("after").GetArrayLength() == 1, "新規作成は操作前なし（null）・操作後あり");
        var j3 = (await a.Get(Path + "/ga-s3")).Json();
        Check(!j3.GetProperty("stateRecorded").GetBoolean() && j3.GetProperty("before").ValueKind == JsonValueKind.Null && j3.GetProperty("after").ValueKind == JsonValueKind.Null, "状態データが無い操作（導入前・未接続）は stateRecorded=false で、前後とも null");
        Check((await anon.Get(Path + "/ga-s1")).Code == 401 && (await m.Get(Path + "/ga-s1")).Code == 404 && (await a.Get(Path + "/no-such-id")).Code == 404 && (await a.Get(Path + "/ga-s1?x=1")).Code == 400, "詳細の権限：未認証401・担当管理者404・存在しないID 404・問合せ400");

        // ---- ページ送り・期間 -----------------------------------------------------------------------------------------------------------------
        Check((await a.Get(Path + "?before=abc")).Code == 400 && (await a.Get(Path + "?from=2031-02-31")).Code == 400 && (await a.Get(Path + "?x=1")).Code == 400, "ページ送り・期間の形式違いは400");
        var first = rows[0].GetProperty("at").GetString();
        var past = await a.Get(Path + "?before=4100000300.999999");
        Check(past.Code == 200 && past.Json().GetProperty("rows").EnumerateArray().All(r => DateTimeOffset.Parse(r.GetProperty("at").GetString()!).ToUnixTimeSeconds() <= 4_100_000_300), "before より古い行だけを返す");

        var mig = rows.Single(r => r.GetProperty("id").GetString() == "ga-m1"); var rest = rows.Single(r => r.GetProperty("id").GetString() == "ga-m2");
        Check(GlobalAuditReader.AutoMigrationActorId == Sem.Hosting.MigrationApplier.AutoActorId, "自動適用の操作者の値がSem.Hostingと一致する");
        Check(mig.GetProperty("action").GetString() == "マイグレーションの適用（データベースの更新）" && mig.GetProperty("scope").GetString() == "システム" && mig.GetProperty("actorDisplayName").GetString() == "サーバー（起動時の自動更新）" && mig.GetProperty("item").GetString() == "サービスの運用／データベースの更新", "マイグレーションの適用は名前が付き、操作者は「サーバー（起動時の自動更新）」");
        Check(rest.GetProperty("action").GetString() == "バックアップからのサービス全体の復旧" && rest.GetProperty("actorDisplayName").GetString() == "運用者（サーバーでの操作）" && !mig.GetProperty("actorDisplayName").GetString()!.Contains("不明"), "サービス全体の復旧も名前が付き、サーバー側の操作者は「不明なユーザー」にしない");
        // ---- 名前の付いていない操作が無い：Audits へ書く Action の定数は、すべて表示名（EventAuditReader の表）かシステムの設定項目（OperationHistoryCatalog）に載せる ----
        {
            var assemblies = new[] { typeof(EventAuditReader).Assembly, typeof(Sem.Authentication.JoinService).Assembly, typeof(Sem.Hosting.AccountErasure).Assembly }.Distinct();
            var actions = assemblies.SelectMany(asm => asm.GetTypes()).SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
                .Where(f => f.IsLiteral && f.FieldType == typeof(string) && System.Text.RegularExpressions.Regex.IsMatch(f.Name, "Action$|^Audit[A-Za-z]*$") && f.GetRawConstantValue() is string v && System.Text.RegularExpressions.Regex.IsMatch(v, "^[A-Z][A-Za-z]+$|^mail-settings\\.[a-z-]+$"))
                .Select(f => (Name: f.DeclaringType!.Name + "." + f.Name, Value: (string)f.GetRawConstantValue()!)).DistinctBy(x => x.Value).ToArray();
            var unnamed = actions.Where(x => EventAuditReader.ActionLabel(x.Value) == EventAuditReader.OtherAction && OperationHistoryCatalog.SystemOperation(x.Value) is null).Select(x => x.Value + "（" + x.Name + "）").Order().ToArray();
            Check(unnamed.Length == 0, "Audits へ書く操作の名前は、すべて表示名か設定項目に載っている。載っていない操作：" + string.Join(", ", unnamed));
        }

        // ---- 列の絞り込みと件数 -------------------------------------------------------------------------------------------------------------
        static JsonElement[] Rows(Resp r) => r.Json().GetProperty("rows").EnumerateArray().ToArray();
        var bad = new[] { "?limit=7", "?limit=abc", "?limit=50&limit=20", "?scope=その他", "?actor=", "?actor=" + new string('あ', 51), "?result=Approved", "?applicant=x", "?item=%00" };
        Check((await Task.WhenAll(bad.Select(q => a.Get(Path + q)))).All(r => r.Code == 400), "件数は 20/50/100/200 だけ・列の指定は形式を守る（監査履歴用の指定や制御文字は400）");
        var sys = Rows(await a.Get(Path + "?scope=" + Uri.EscapeDataString("システム"))); var evs = Rows(await a.Get(Path + "?scope=" + Uri.EscapeDataString("イベント")));
        Check(sys.Length > 0 && evs.Length > 0 && sys.All(r => r.GetProperty("scope").GetString() == "システム") && evs.All(r => r.GetProperty("scope").GetString() == "イベント"), "操作項目1（システム／イベント）で絞り込める");
        var byItem = Rows(await a.Get(Path + "?item=" + Uri.EscapeDataString("合成イベント1")));
        Check(byItem.Length > 0 && byItem.All(r => r.GetProperty("item").GetString()!.Contains("合成イベント1")), "操作項目2（イベント名・設定項目）の部分一致で絞り込める");
        var firstAction = rows[0].GetProperty("action").GetString()!;
        var byAction = Rows(await a.Get(Path + "?action=" + Uri.EscapeDataString(firstAction)));
        Check(byAction.Length > 0 && byAction.All(r => r.GetProperty("action").GetString()!.Contains(firstAction)), "操作内容の部分一致で絞り込める");
        var firstActor = rows[0].GetProperty("actorDisplayName").GetString()!;
        var byActor = Rows(await a.Get(Path + "?actor=" + Uri.EscapeDataString(firstActor.ToUpperInvariant())));
        Check(byActor.Length > 0 && byActor.All(r => r.GetProperty("actorDisplayName").GetString()!.Contains(firstActor, StringComparison.OrdinalIgnoreCase)), "操作者の部分一致（大小無視）で絞り込める");
        var both = Rows(await a.Get(Path + "?scope=" + Uri.EscapeDataString("イベント") + "&item=" + Uri.EscapeDataString("合成イベント1")));
        Check(both.Length > 0 && both.All(r => r.GetProperty("scope").GetString() == "イベント" && r.GetProperty("item").GetString()!.Contains("合成イベント1")), "複数の列の指定はすべて満たす行だけ（AND）");
        Check(Rows(await a.Get(Path + "?actor=" + Uri.EscapeDataString("存在しない操作者zzz"))).Length == 0, "一致が無ければ空");
        var two = await a.Get(Path + "?limit=20");
        Check(two.Code == 200 && Rows(two).Length <= 20, "件数を指定できる");
        var lim = await a.Get(Path + "?limit=20&scope=" + Uri.EscapeDataString("システム"));
        var all = Rows(await a.Get(Path + "?scope=" + Uri.EscapeDataString("システム")));
        if (all.Length > 1)
        {
            // 件数を小さくしても「続き」で同じ並びを取り切れる（絞り込み付き）。
            var seen = new List<string>(); string? cursor = null;
            for (var guard = 0; guard < 50; guard++)
            {
                var pg = await a.Get(Path + "?limit=20&scope=" + Uri.EscapeDataString("システム") + (cursor is null ? "" : "&before=" + cursor));
                seen.AddRange(Rows(pg).Select(r => r.GetProperty("id").GetString()!));
                cursor = pg.Json().GetProperty("next").ValueKind == JsonValueKind.Null ? null : pg.Json().GetProperty("next").GetString();
                if (cursor is null) break;
            }
            Check(seen.Take(all.Length).SequenceEqual(all.Select(r => r.GetProperty("id").GetString()!)) && seen.Distinct().Count() == seen.Count && seen.Count >= all.Length, "絞り込み付きでも続きを取ると同じ行を重複・欠落なく並べる");
        }

        // ---- 状態データの安全：秘密に当たる項目名は組み立てられず、長い値・全体は上限に収まる ------------------------------------------------------------
        var threw = new[] { "password", "SmtpPassword", "apiKey", "Token", "email", "mailAddress", "secret", "passwordHash" }.All(k => { try { AuditState.Build((k, "x")); return false; } catch (ArgumentException) { return true; } });
        Check(threw, "秘密に当たる項目名（パスワード・トークン・鍵・メール・アドレスなど）は状態データへ入れられない");
        var big = AuditState.Build(Enumerable.Range(0, 30).Select(i => ("項目" + i, (object?)new string('あ', 400))).ToArray())!;
        Check(big.Length <= 4000 && AuditState.Parse(big) is { Count: > 0 }, "全体が4000字を超える状態データは値を短くして上限へ収める");
        Check(AuditState.Parse("[1,2]") is null && AuditState.Parse("{bad") is null && AuditState.Parse(new string('x', 4001)) is null, "壊れた・オブジェクトでない・長すぎる保存値は読まない");
    }
}
