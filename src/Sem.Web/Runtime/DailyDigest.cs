using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者向け日次ダイジェスト（WP25 PR⑪。サーバーのみ）の作成と集計。休眠していた <c>DailyDigestRuns</c>（Day単位の実行記録）・<c>DailyDigestMails</c>（Day×UserId で一意の送信行）を使う。
/// 日は日本時間（JST）。<c>Day</c>＝集計対象の前日（T）。送信日（T+1）の 08:00 JST 以降の最初の周期で、<see cref="DailyDigestPlanner.RunAsync"/> が BEGIN IMMEDIATE の1トランザクションで Run と宛先ごとの Mail を作る
/// （同時に動く別ワーカーは待たされ、読み直して同じ結果＝1日1通・重複しない）。送信日の 24:00 JST 以降は作らない・送らない（過去の日を遡って作らない。上限は直近1日分）。
/// 集計は確定済みの <c>RegistrationOperations</c>（Kind＝Register／Release）の件数だけ（失敗・拒否・取消・冪等再送は記録されない＝含まれない）。宛先＝有効かつメール確認済みの全体管理者、およびそのイベントの担当管理者（自分が管理できるイベントの分だけ）。件数が0の管理者には作らない。
/// 氏名・メール・曲名などの個人情報は含めない（イベント名と件数だけ）。送信行に payload 列は無く、件名・本文は送信時に集計し直して組み立てる（保存しない）。
/// </summary>
public static class DailyDigestPlanner
{
    public const int SendHourJst = 8;
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>送信日（JST）の 08:00〜24:00 だけ作る対象日（前日）。範囲外は null。</summary>
    public static string? TargetDay(DateTimeOffset now, int hour = SendHourJst, int minute = 0)
    {
        var jst = now.ToOffset(Jst);
        return jst.Hour * 60 + jst.Minute < hour * 60 + minute ? null : jst.Date.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    static DateTimeOffset StartOf(string day) => new(DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), Jst);
    /// <summary>送信予定（翌日の送信時刻〔既定 08:00 JST。全体管理者が変更できる〕）の Unix 秒。</summary>
    public static long DueOf(string day, int hour = SendHourJst, int minute = 0) => StartOf(day).AddHours(24 + hour).AddMinutes(minute).ToUnixTimeSeconds();
    /// <summary>期限（送信日の終わり＝翌々日 00:00 JST）の Unix 秒。</summary>
    public static long DeadlineOf(string day) => StartOf(day).AddHours(48).ToUnixTimeSeconds();
    public static string MailId(string day, string userId) => "dd:" + day + ":" + userId;

    public sealed record Line(string EventId, string Title, int Registered, int Released);

    /// <summary>対象日（JST）に確定した登録・解除の件数。イベントIdごと（Register, Release）。</summary>
    public static async Task<Dictionary<string, (int Registered, int Released)>> TallyAsync(ApplicationDbContext db, string day, CancellationToken ct)
    {
        var lo = ProfileQrService.Format(StartOf(day)); var hi = ProfileQrService.Format(StartOf(day).AddDays(1));
        var groups = await db.RegistrationOperations.AsNoTracking().Where(o => (o.Kind == "Register" || o.Kind == "Release") && o.At.CompareTo(lo) >= 0 && o.At.CompareTo(hi) < 0)
            .GroupBy(o => new { o.EventId, o.Kind }).Select(g => new { g.Key.EventId, g.Key.Kind, N = g.Count() }).ToListAsync(ct);
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var g in groups.OrderBy(g => g.EventId, StringComparer.Ordinal))
        {
            var (r, l) = result.GetValueOrDefault(g.EventId);
            result[g.EventId] = g.Kind == "Register" ? (r + g.N, l) : (r, l + g.N);
        }
        return result;
    }

    /// <summary>管理者が管理できるイベントの行（イベント名の順→Id）。全体管理者は全イベント、担当管理者は担当のイベントだけ。存在しないイベントは含めない。</summary>
    public static async Task<List<Line>> LinesAsync(ApplicationDbContext db, Dictionary<string, (int Registered, int Released)> tally, string userId, bool isAdmin, CancellationToken ct)
    {
        var ids = tally.Keys.ToList();
        var allowed = isAdmin ? ids : await db.Set<EventAdmin>().AsNoTracking().Where(a => a.UserId == userId && ids.Contains(a.EventId)).Select(a => a.EventId).ToListAsync(ct);
        var titles = await db.SessionEvents.AsNoTracking().Where(e => allowed.Contains(e.Id)).Select(e => new { e.Id, e.Title }).ToListAsync(ct);
        return titles.Select(t => new Line(t.Id, BusinessMailOutbox.Clean(t.Title), tally[t.Id].Registered, tally[t.Id].Released))
            .Where(l => l.Registered + l.Released > 0).OrderBy(l => l.Title, StringComparer.Ordinal).ThenBy(l => l.EventId, StringComparer.Ordinal).ToList();
    }

    /// <summary>1周期の作成。送信日の 08:00 JST 以降だけ。対象日の Run が既にあれば何もしない。</summary>
    public static async Task RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        var nowAt = clock.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // 送信時刻は全体管理者が変えられる設定（ServiceSettings.DailyDigestHourJst。行がなければ既定の8時）。
        var at = await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.DailyDigestHourJst, x.DailyDigestMinuteJst }).SingleOrDefaultAsync(ct);
        if (TargetDay(nowAt, at?.DailyDigestHourJst ?? SendHourJst, at?.DailyDigestMinuteJst ?? 0) is not { } day) return;
        if (await db.DailyDigestRuns.AsNoTracking().AnyAsync(r => r.Day == day, ct)) return;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            await using var tx = await db.Database.UseTransactionAsync(transaction, ct);
            try { await CoreAsync(db, day, nowAt, ct); await transaction.CommitAsync(ct); }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static async Task CoreAsync(ApplicationDbContext db, string day, DateTimeOffset nowAt, CancellationToken ct)
    {
        if (await db.DailyDigestRuns.AsNoTracking().AnyAsync(r => r.Day == day, ct)) return; // 待たされている間に別ワーカーが作った
        var at = await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.DailyDigestHourJst, x.DailyDigestMinuteJst }).SingleOrDefaultAsync(ct);
        var hour = at?.DailyDigestHourJst ?? SendHourJst; var minute = at?.DailyDigestMinuteJst ?? 0; // 送信予定の時刻（作成時点の設定を Due に固定する）
        db.DailyDigestRuns.Add(new DailyDigestRun { Day = day, CreatedAt = nowAt.ToUnixTimeSeconds() });
        var tally = await TallyAsync(db, day, ct);
        var recipients = new List<string>();
        if (tally.Count > 0)
        {
            var candidates = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed && u.Email != null && u.Email != "").Select(u => new { u.Id, u.IsAdmin }).ToListAsync(ct);
            foreach (var u in candidates.OrderBy(u => u.Id, StringComparer.Ordinal))
                if ((await LinesAsync(db, tally, u.Id, u.IsAdmin, ct)).Count > 0)
                {
                    db.DailyDigestMails.Add(new DailyDigestMail { Id = MailId(day, u.Id), Day = day, UserId = u.Id, Due = DueOf(day, hour, minute), Status = "Pending" });
                    recipients.Add(u.Id);
                }
        }
        await db.SaveChangesAsync(ct);
        // プッシュ（QNT41＝A）：本人が種類ごとの設定でプッシュをオンにした人だけ。受信箱へ固定の知らせを載せ、プッシュを受け付ける（メールは従来の送信行のまま。件数・イベント名はプッシュに載せない）。
        if (recipients.Count == 0) return;
        var wanted = new List<string>();
        foreach (var id in recipients) if (await NoticeDeliveryPlanner.PushWantedAsync(db, NoticeDeliveryPlanner.DigestKind, id, ct)) wanted.Add(id);
        if (wanted.Count == 0) return;
        var now = nowAt.ToUnixTimeSeconds();
        await InboxNotifications.AddAsync(db, NoticeDeliveryPlanner.DigestKind, day, wanted, "日次ダイジェストができました", "前日に確定した演奏登録・解除の件数のまとめができました。件数はイベントページで確認できます。", now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, NoticeDeliveryPlanner.DigestKind, NoticeDeliveryPlanner.DigestKind, day, wanted, now, null, ct);
    }
}

/// <summary>日次ダイジェストの文面。固定の日本語＋対象日（日本時間）＋イベント名ごとの件数だけ。氏名・メール・曲名・URL は含めない。Message-ID は送信行のIdから一定。</summary>
public static class DailyDigestComposer
{
    public const string MessagePurpose = "sem-daily-digest";

    /// <summary>既定文面（<paramref name="template"/>＝null）または渡された編集文面をレンダラー（T30）で展開する。展開できなければ既定文面→現行の直書き文面へ安全側に倒す（送信は止めない）。</summary>
    public static OutgoingEmail Compose(string mailId, string day, string to, IReadOnlyList<DailyDigestPlanner.Line> lines, MailTemplateOverride? template = null, MailTemplateCommon? common = null, bool global = false)
    {
        var (id, values) = MailTemplateValues.ForDigest(day, lines.Select(l => (l.Title, l.Registered, l.Released)).ToList(), global);
        var (subject, body) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(mailId, day, to, lines, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, mailId), to, subject, body);
    }

    /// <summary>現行の直書き文面（レンダラーが使えないときの退避先、および既定文面の同一出力を確かめる検査の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string mailId, string day, string to, IReadOnlyList<DailyDigestPlanner.Line> lines, string service = ServiceName.Default)
    {
        var date = DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var label = date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)date.DayOfWeek] + "）";
        var body = new StringBuilder();
        body.Append(service).Append(" です。\n\n").Append(label).Append("（日本時間）に確定した演奏登録・解除の件数です。成功した操作だけを数えています。\n\n");
        foreach (var l in lines) body.Append("■ ").Append(l.Title).Append("\n  登録 ").Append(l.Registered).Append("件・解除 ").Append(l.Released).Append("件\n");
        body.Append("\n合計：登録 ").Append(lines.Sum(l => l.Registered)).Append("件・解除 ").Append(lines.Sum(l => l.Released)).Append("件\n")
            .Append("\n詳しくは ").Append(service).Append(" のイベントページで確認できます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, mailId), to, $"【{service}】日次ダイジェスト：{date.ToString("M月d日", CultureInfo.InvariantCulture)}の演奏登録・解除", body.ToString());
    }
}
