using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum KindSettingStatus { Ok, Unauthorized, NotFound, Invalid, Conflict, Failed }

/// <summary>画面に返す1種類分。<c>Version</c> 0＝本人の行なし（既定または従来の「通知の既定」から導いた値）。</summary>
public sealed record NotificationKindView(NotificationKindInfo Info, NotificationKindEffective Effective, long Version, NotificationKindSavedSetting Setting);
public sealed record NotificationKindList(bool PushUsable, IReadOnlyList<NotificationKindView> Kinds);
public sealed record NotificationKindResult(KindSettingStatus Status, NotificationKindList? List = null, NotificationKindView? Kind = null);

/// <summary>
/// 種類ごとの通知設定（QNT9・36=A）の読取・保存。<c>UserNotificationKindSettings</c> を本人の「既定」の置き換えとして扱う。
/// 読取：本人の行があればその値、なければ従来の「通知の既定」（<c>UserEventNotificationDefaults</c>）の値（開催・曲準備・曲開始のプッシュ。すでに本人がオフにした設定を既定へ戻さない）、それもなければコードの既定。
/// 保存：BEGIN IMMEDIATE の1トランザクションで版を照合し、本人の行を書く。従来の3種類（開催・曲準備・曲開始）は、配信とイベントごとの「あなたへの通知」がまだ従来の表を見るため、
/// 同じトランザクションで「通知の既定」の該当列へ書き写す（プッシュは保存値、メールは廃止のため常にオフ。QNT6）。イベントごとの上書きは今のまま使える。
/// プッシュが使えるか＝本人に端末の購読が1つ以上あること。実効値は <see cref="NotificationKindRules.Resolve"/>。個人の好みのため監査・ログへは書かない。
/// </summary>
public sealed class NotificationKindService(ApplicationDbContext db, TimeProvider clock)
{
    sealed class Abort(NotificationKindResult result) : Exception { public NotificationKindResult Result { get; } = result; }

    async Task<bool> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    // 従来の3種類は、行がなければ従来の既定値（NotificationDefaults.Value。曲開始のプッシュはオフ）を使う。実際の配信・イベント作成時のコピーと画面の表示をそろえるため。
    internal static NotificationKindSavedSetting? Legacy(string kind, UserEventNotificationDefault? d) => kind switch
    {
        "opening" => new(false, d?.PushOpening ?? NotificationDefaults.Value.PushOpening, null),
        "preparation" => new(false, d?.PushPreparation ?? NotificationDefaults.Value.PushPreparation, null),
        "part-start" => new(false, d?.PushPartStart ?? NotificationDefaults.Value.PushPartStart, null),
        _ => null
    };

    async Task<NotificationKindList> LoadAsync(string userId, CancellationToken ct)
    {
        var pushUsable = await db.PushDevices.AsNoTracking().AnyAsync(p => p.UserId == userId, ct);
        var rows = await db.UserNotificationKindSettings.AsNoTracking().Where(r => r.UserId == userId).ToDictionaryAsync(r => r.Kind, StringComparer.Ordinal, ct);
        var legacy = await db.Set<UserEventNotificationDefault>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == userId, ct);
        var isAdmin = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.IsAdmin).SingleOrDefaultAsync(ct);
        var digestEligible = await NotificationPreferenceService.DigestEligibleAsync(db, userId, isAdmin, ct); // 日次ダイジェストは全体管理者・担当管理者だけ
        var digestOptedOut = await db.Set<UserNotificationPreference>().AsNoTracking().Where(p => p.UserId == userId).Select(p => p.DailyDigestOptedOut).SingleOrDefaultAsync(ct);
        var kinds = NotificationKindRules.All.Where(k => k.Id != NoticeDeliveryPlanner.DigestKind || digestEligible).Select(k =>
        {
            rows.TryGetValue(k.Id, out var row);
            var saved = row is not null ? new NotificationKindSavedSetting(row.MailEnabled, row.PushEnabled, row.LeadMinutes)
                : k.Id == NoticeDeliveryPlanner.DigestKind ? new NotificationKindSavedSetting(!digestOptedOut, false, null) : Legacy(k.Id, legacy);
            return new NotificationKindView(k, NotificationKindRules.Resolve(k, saved, pushUsable), row?.Version ?? 0, saved ?? NotificationKindRules.Default(k, pushUsable));
        }).ToList();
        return new(pushUsable, kinds);
    }

    public async Task<NotificationKindResult> GetAsync(AccountPasskeySession s, CancellationToken ct)
    {
        try
        {
            if (!await AuthorizeAsync(s, ct)) return new(KindSettingStatus.Unauthorized);
            return new(KindSettingStatus.Ok, await LoadAsync(s.UserId, ct));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(KindSettingStatus.Failed); }
        finally { db.ChangeTracker.Clear(); }
    }

    public async Task<NotificationKindResult> SaveAsync(AccountPasskeySession s, string kindId, long expectedVersion, bool mail, bool push, int? leadMinutes, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, kindId, expectedVersion, mail, push, leadMinutes, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct); // 失敗の詳細（SQL・値）は返さず記録もしない。
                return new(KindSettingStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<NotificationKindResult> CoreAsync(AccountPasskeySession s, string kindId, long expectedVersion, bool mail, bool push, int? leadMinutes, CancellationToken ct)
    {
        if (!await AuthorizeAsync(s, ct)) throw new Abort(new(KindSettingStatus.Unauthorized));
        var info = NotificationKindRules.Find(kindId) ?? throw new Abort(new(KindSettingStatus.NotFound));
        if (kindId == NoticeDeliveryPlanner.DigestKind)
        {
            var admin = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.IsAdmin).SingleOrDefaultAsync(ct);
            if (!await NotificationPreferenceService.DigestEligibleAsync(db, s.UserId, admin, ct)) throw new Abort(new(KindSettingStatus.NotFound)); // 日次ダイジェストの対象でない人には存在しない種類
        }
        var setting = new NotificationKindSavedSetting(mail, push, leadMinutes);
        if (!NotificationKindRules.IsValidToSave(info, setting)) throw new Abort(new(KindSettingStatus.Invalid));
        var userId = s.UserId; var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var current = await db.UserNotificationKindSettings.AsNoTracking().Where(r => r.UserId == userId && r.Kind == kindId).Select(r => new { r.Version }).SingleOrDefaultAsync(ct);
        var version = current?.Version ?? 0;
        if (version != expectedVersion) throw new Abort(new(KindSettingStatus.Conflict));
        if (current is null)
        {
            db.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = userId, Kind = kindId, MailEnabled = mail, PushEnabled = push, LeadMinutes = leadMinutes, Version = 1, ChangedAt = now });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(KindSettingStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var rows = await db.UserNotificationKindSettings.Where(r => r.UserId == userId && r.Kind == kindId && r.Version == version)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.MailEnabled, mail).SetProperty(r => r.PushEnabled, push).SetProperty(r => r.LeadMinutes, leadMinutes).SetProperty(r => r.Version, version + 1).SetProperty(r => r.ChangedAt, now), ct);
            if (rows != 1) throw new Abort(new(KindSettingStatus.Conflict));
        }
        await WriteThroughAsync(userId, kindId, mail, push, now, ct);
        var list = await LoadAsync(userId, ct);
        return new(KindSettingStatus.Ok, list, list.Kinds.Single(k => k.Info.Id == kindId));
    }

    // 日次ダイジェストのメールの可否は、送信側が従来の「受け取らない」を見るため、同じトランザクションで書き写す（書く経路は保存サービスに1つだけ。プッシュは種類ごとの設定の行を見る）。
    async Task WriteDigestAsync(string userId, bool mail, long now, CancellationToken ct)
    {
        if (!await NotificationPreferenceService.SetDigestOptOutAsync(db, userId, !mail, now, ct)) throw new Abort(new(KindSettingStatus.Failed));
    }

    // 従来の3種類だけ、「通知の既定」の該当列へ書き写す（配信・イベント作成時のコピーが従来の表を見ているため）。メールは廃止（QNT6）のため常にオフ。
    async Task WriteThroughAsync(string userId, string kindId, bool mail, bool push, long now, CancellationToken ct)
    {
        if (kindId == NoticeDeliveryPlanner.DigestKind) { await WriteDigestAsync(userId, mail, now, ct); return; }
        if (kindId is not ("opening" or "preparation" or "part-start")) return;
        var current = await db.Set<UserEventNotificationDefault>().AsNoTracking().Where(d => d.UserId == userId).Select(d => new { d.Version }).SingleOrDefaultAsync(ct);
        if (current is null)
        {
            var d0 = NotificationDefaults.Value;
            db.Set<UserEventNotificationDefault>().Add(new UserEventNotificationDefault
            {
                UserId = userId, PushOpening = kindId == "opening" ? push : d0.PushOpening, PushPreparation = kindId == "preparation" ? push : d0.PushPreparation, PushPartStart = kindId == "part-start" ? push : d0.PushPartStart,
                MailOpening = false, MailPreparation = false, MailPartStart = false, Version = 1, ChangedAt = now
            });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(KindSettingStatus.Failed));
            db.ChangeTracker.Clear();
            return;
        }
        var q = db.Set<UserEventNotificationDefault>().Where(d => d.UserId == userId && d.Version == current.Version);
        var rows = kindId switch
        {
            "opening" => await q.ExecuteUpdateAsync(u => u.SetProperty(d => d.PushOpening, push).SetProperty(d => d.MailOpening, false).SetProperty(d => d.Version, current.Version + 1).SetProperty(d => d.ChangedAt, now), ct),
            "preparation" => await q.ExecuteUpdateAsync(u => u.SetProperty(d => d.PushPreparation, push).SetProperty(d => d.MailPreparation, false).SetProperty(d => d.Version, current.Version + 1).SetProperty(d => d.ChangedAt, now), ct),
            _ => await q.ExecuteUpdateAsync(u => u.SetProperty(d => d.PushPartStart, push).SetProperty(d => d.MailPartStart, false).SetProperty(d => d.Version, current.Version + 1).SetProperty(d => d.ChangedAt, now), ct)
        };
        if (rows != 1) throw new Abort(new(KindSettingStatus.Failed));
    }
}
