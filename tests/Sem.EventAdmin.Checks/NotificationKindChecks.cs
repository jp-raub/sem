using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 種類ごとの通知設定（GET /api/ui/notification-kinds・POST /api/ui/notification-kinds/{id}。QNT9・36=A）の検査。実HTTP経路・合成DB。
/// 読取：行なしは既定、従来の「通知の既定」があればその値を引き継ぐ（オフにした設定を既定へ戻さない）。保存：版・入力検査・規則（プッシュのみの種類はメール不可）・従来の「通知の既定」への書き写し。
/// </summary>
static class NotificationKindChecks
{
    const string Route = "/api/ui/notification-kinds";
    static string Body(string version, string mail = "false", string push = "true", string lead = "null") =>
        "{\"expectedVersion\":" + version + ",\"mail\":" + mail + ",\"push\":" + push + ",\"leadMinutes\":" + lead + "}";
    static JsonElement Kind(Resp r, string id) => r.Json().GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("id").GetString() == id);

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var a = await h.SeedUser("nk-a"); var b = await h.SeedUser("nk-b");
        var anon = h.NewClient(); var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);

        Check((await anon.Get(Route)).Code == 401 && (await anon.Post(Route + "/opening", new Dictionary<string, object?>())).Code == 401, "未認証は読取も保存も401");

        // 行なし・端末なし：4種類。プッシュが使えないので届かない旨（notice）。版0。行は作らない。
        var g0 = await ca.Get(Route);
        Check(g0.Code == 200 && !g0.Json().GetProperty("pushUsable").GetBoolean() && g0.Json().GetProperty("kinds").GetArrayLength() == NotificationKindRules.All.Count - 1, "行なしは全種類（日次ダイジェストは管理者向けなので除く）を返し、端末がなければ pushUsable=false");
        Check(Kind(g0, "opening").GetProperty("version").GetInt64() == 0 && !Kind(g0, "opening").GetProperty("push").GetBoolean() && Kind(g0, "opening").GetProperty("notice").GetString() is { Length: > 0 }, "端末がなければプッシュは届かない旨を出す");
        Check(Kind(g0, "opening").GetProperty("savedPush").GetBoolean() && !Kind(g0, "opening").GetProperty("savedMail").GetBoolean(), "保存した値（savedPush・savedMail）は、プッシュが使えない間も別に返す（設定は保持される）");
        Check(Kind(g0, "opening").GetProperty("leadMinutes").GetInt32() == 120 && Kind(g0, "part-start").GetProperty("leadMinutes").GetInt32() == 5, "何分前の既定");
        Check(await h.Db(d => d.UserNotificationKindSettings.CountAsync()) == 0, "読取は行を作らない");
        Check((await ca.Get(Route + "?x=1")).Code == 400, "クエリ文字列は400");

        // 日次ダイジェスト（QNT41＝A）：管理者だけ。従来の「受け取らない」を引き継ぎ、メールのまま、プッシュは本人がオンにしたときだけ。
        Check(g0.Json().GetProperty("kinds").EnumerateArray().All(k => k.GetProperty("id").GetString() != "daily-digest") && (await ca.Send(HttpMethod.Post, Route + "/daily-digest", Body("0", mail: "true", push: "false"))).Code == 404, "管理者でない人には日次ダイジェストの設定がなく、保存もできない");
        var adm = await h.SeedUser("nk-adm", admin: true); var (cadm, _) = await h.Login(adm);
        var gd = await cadm.Get(Route);
        Check(gd.Json().GetProperty("kinds").GetArrayLength() == NotificationKindRules.All.Count && Kind(gd, "daily-digest").GetProperty("savedMail").GetBoolean() && !Kind(gd, "daily-digest").GetProperty("savedPush").GetBoolean() && Kind(gd, "daily-digest").GetProperty("mail").GetBoolean() && !Kind(gd, "daily-digest").GetProperty("push").GetBoolean(), "管理者の日次ダイジェストは、既定でメールだけ（プッシュは本人がオンにしたときだけ）");
        await h.Db(async d => { d.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = adm.Id, ManualPushOptedOut = false, DailyDigestOptedOut = true, ManualMailOptedIn = false, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
        var go = await cadm.Get(Route);
        Check(!Kind(go, "daily-digest").GetProperty("mail").GetBoolean() && !Kind(go, "daily-digest").GetProperty("push").GetBoolean() && Kind(go, "daily-digest").GetProperty("notice").ValueKind == JsonValueKind.Null, "従来の「受け取らない」は引き継ぐ（メールを強制しない）");
        var sd = await cadm.Send(HttpMethod.Post, Route + "/daily-digest", Body("0", mail: "true", push: "false"));
        Check(sd.Code == 200 && !await h.Db(d => d.Set<UserNotificationPreference>().Where(p => p.UserId == adm.Id).Select(p => p.DailyDigestOptedOut).SingleAsync()), "メールをオンにすると、従来の「受け取らない」も外れる（送信側と1つの値）");
        var sn = await cadm.Send(HttpMethod.Post, Route + "/daily-digest", Body("1", mail: "false", push: "false"));
        Check(sn.Code == 200 && await h.Db(d => d.Set<UserNotificationPreference>().Where(p => p.UserId == adm.Id).Select(p => p.DailyDigestOptedOut).SingleAsync()), "両方オフ（受け取らない）も保存できる");
        await h.Db(async d => { await d.UserNotificationKindSettings.Where(r => r.UserId == adm.Id).ExecuteDeleteAsync(); await d.Set<UserNotificationPreference>().Where(p => p.UserId == adm.Id).ExecuteDeleteAsync(); });

        // 端末あり：プッシュが使える。従来の「通知の既定」（曲準備をオフにしていた）を引き継ぐ。
        await h.Db(async d =>
        {
            d.PushDevices.Add(new PushDevice { Id = "nk-d1", UserId = a.Id, Endpoint = "https://push.invalid/nk", P256dh = "k", Auth = "a" });
            d.Set<UserEventNotificationDefault>().Add(new UserEventNotificationDefault { UserId = a.Id, PushOpening = true, PushPreparation = false, PushPartStart = true, Version = 4, ChangedAt = 1 });
            await d.SaveChangesAsync();
        });
        var g1 = await ca.Get(Route);
        Check(g1.Json().GetProperty("pushUsable").GetBoolean() && Kind(g1, "opening").GetProperty("push").GetBoolean() && !Kind(g1, "preparation").GetProperty("push").GetBoolean() && Kind(g1, "part-start").GetProperty("push").GetBoolean(), "従来の「通知の既定」の値（オフにした設定を含む）を引き継ぐ");
        Check(!Kind(g1, "opening").GetProperty("mail").GetBoolean() && !Kind(g1, "opening").GetProperty("mailCanChange").GetBoolean(), "プッシュのみの種類はメールの選択肢がない（QNT6）");

        // 保存：版の照合・入力検査・規則。
        var bad = new[]
        {
            await ca.Send(HttpMethod.Post, Route + "/opening", Body("-1")), await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", mail: "1")), await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", push: "\"x\"")),
            await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", lead: "\"5\"")), await ca.Send(HttpMethod.Post, Route + "/opening", "{\"expectedVersion\":0,\"mail\":false,\"push\":true}"),
            await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", mail: "true")), await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", lead: "0")), await ca.Send(HttpMethod.Post, Route + "/opening", Body("0", lead: "1441"))
        };
        Check(bad.All(r => r.Code == 400), "不正な入力は400（形式・メールを選べない種類へのメール・何分前の範囲外）");
        Check((await ca.Send(HttpMethod.Post, Route + "/nothing", Body("0"))).Code == 404, "未知の種類は404");
        Check(await h.Db(d => d.UserNotificationKindSettings.CountAsync()) == 0, "拒否では何も書かない");

        var s1 = await ca.Send(HttpMethod.Post, Route + "/part-start", Body("0", push: "false", lead: "15"));
        Check(s1.Code == 200 && s1.Json().GetProperty("version").GetInt64() == 1 && !s1.Json().GetProperty("push").GetBoolean() && s1.Json().GetProperty("leadMinutes").GetInt32() == 15, "保存は200・版1・値を返す");
        await h.Db(async d =>
        {
            var row = await d.UserNotificationKindSettings.AsNoTracking().SingleAsync(x => x.UserId == a.Id);
            var legacy = await d.Set<UserEventNotificationDefault>().AsNoTracking().SingleAsync(x => x.UserId == a.Id);
            Check(row is { Kind: "part-start", PushEnabled: false, MailEnabled: false, LeadMinutes: 15, Version: 1 }, "本人の行を保存");
            Check(!legacy.PushPartStart && legacy.PushOpening && !legacy.PushPreparation && legacy.Version == 5 && !legacy.MailPartStart, "従来の「通知の既定」へ書き写す（ほかの列は変えない・版+1）");
        });
        Check((await ca.Send(HttpMethod.Post, Route + "/part-start", Body("0", push: "true"))).Code == 409, "期待版が古ければ409");
        var s2 = await ca.Send(HttpMethod.Post, Route + "/part-start", Body("1", push: "true", lead: "null"));
        Check(s2.Code == 200 && s2.Json().GetProperty("version").GetInt64() == 2 && s2.Json().GetProperty("leadMinutes").GetInt32() == 5, "何分前を空にすると既定へ戻る（版+1）");

        // 従来の「通知の既定」が無い人：保存で新しく作る（ほかの列は既定）。他人の行は変えない。
        var s3 = await cb.Send(HttpMethod.Post, Route + "/preparation", Body("0", push: "false"));
        Check(s3.Code == 200, "従来の行がなくても保存できる");
        await h.Db(async d =>
        {
            var legacy = await d.Set<UserEventNotificationDefault>().AsNoTracking().SingleAsync(x => x.UserId == b.Id);
            Check(legacy.PushOpening && !legacy.PushPreparation && !legacy.PushPartStart && legacy.Version == 1, "従来の行は既定を土台に、その1列だけを変えて作る");
            Check(await d.UserNotificationKindSettings.CountAsync(x => x.UserId == a.Id) == 1 && await d.UserNotificationKindSettings.CountAsync(x => x.UserId == b.Id) == 1, "他人の行は変えない");
        });
    }
}
