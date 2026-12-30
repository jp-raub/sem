using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 個別通知の送付先の絞り込み条件（要確認通知 QRC6＝B＋C）。省略（null）は従来どおり「そのイベントの現在の参加登録者すべて」。
/// 条件はすべてANDで、母集団（既定＝そのイベントの参加登録者。<c>All</c>＝全登録ユーザーで全体管理者のみ）から順に絞る。
/// 保存はしない（migrationなし）：送信時に宛先を確定し、確定した宛先が操作の宛先表に残る。冪等性の照合には正規形を使う。
/// <c>Role</c>＝all／performer（演奏）／spectator（観覧）。<c>PartIds</c>＝演奏するパート定義（指定すると演奏者だけ）。
/// <c>FromOperationId</c>＋<c>FromState</c>＝同じイベントで以前送った通知の unconfirmed（未確認者）／unanswered（設問に1つも答えていない人）。
/// <c>UserIds</c>＝個別に選ぶ（母集団との共通部分）。母集団がイベントの参加登録者のとき Role／PartIds が使える。All のときは使えない。
/// </summary>
public sealed record ManualAudience(bool All, string Role, string[] PartIds, string? FromOperationId, string? FromState, string[] UserIds)
{
    public const string RoleAll = "all", RolePerformer = "performer", RoleSpectator = "spectator", Unconfirmed = "unconfirmed", Unanswered = "unanswered";
    public const int ListMax = 200;

    /// <summary>冪等照合用の正規形（項目順固定・ID並べ替え済み）。</summary>
    public string Canonical() => JsonSerializer.Serialize(new object?[] { All, Role, PartIds.Order(StringComparer.Ordinal), FromOperationId, FromState, UserIds.Order(StringComparer.Ordinal) });

    static readonly string[] Fields = ["scope", "role", "partIds", "from", "userIds"];

    /// <summary>入力検査。余分・重複・型違いは <c>audience</c> で拒否する。何も絞らない指定は null（従来と同じ）を返す。</summary>
    public static ManualAudience? Parse(JsonElement e)
    {
        const string code = "audience";
        if (e.ValueKind != JsonValueKind.Object) throw new ManualNotificationInputException(code);
        JsonProperty[] props;
        try { props = e.EnumerateObject().ToArray(); } catch (InvalidOperationException) { throw new ManualNotificationInputException(code); }
        if (props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != props.Length || props.Any(p => !Fields.Contains(p.Name))) throw new ManualNotificationInputException(code);
        JsonElement? P(string n) { var m = props.Where(p => p.Name == n).ToArray(); return m.Length == 0 ? null : m[0].Value; }
        string? Str(JsonElement? v, params string[] allowed)
        {
            if (v is null) return null;
            if (v.Value.ValueKind != JsonValueKind.String) throw new ManualNotificationInputException(code);
            string s; try { s = v.Value.GetString()!; } catch (InvalidOperationException) { throw new ManualNotificationInputException(code); }
            if (!allowed.Contains(s)) throw new ManualNotificationInputException(code);
            return s;
        }
        string[] Ids(JsonElement? v)
        {
            if (v is null) return [];
            if (v.Value.ValueKind != JsonValueKind.Array || v.Value.GetArrayLength() > ListMax) throw new ManualNotificationInputException(code);
            var list = new List<string>();
            foreach (var x in v.Value.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.String) throw new ManualNotificationInputException(code);
                string s; try { s = x.GetString()!; } catch (InvalidOperationException) { throw new ManualNotificationInputException(code); }
                if (s.Length is < 1 or > 128 || s.Any(char.IsControl)) throw new ManualNotificationInputException(code);
                list.Add(s);
            }
            if (list.Distinct(StringComparer.Ordinal).Count() != list.Count) throw new ManualNotificationInputException(code);
            return list.ToArray();
        }
        var all = Str(P("scope"), "event", "all") == "all";
        var role = Str(P("role"), RoleAll, RolePerformer, RoleSpectator) ?? RoleAll;
        var parts = Ids(P("partIds"));
        string? fromOp = null, fromState = null;
        if (P("from") is { } f)
        {
            if (f.ValueKind != JsonValueKind.Object) throw new ManualNotificationInputException(code);
            JsonProperty[] fp;
            try { fp = f.EnumerateObject().ToArray(); } catch (InvalidOperationException) { throw new ManualNotificationInputException(code); }
            if (fp.Length != 2 || fp.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 2 || !fp.Any(p => p.Name == "operationId") || !fp.Any(p => p.Name == "state")) throw new ManualNotificationInputException(code);
            fromState = Str(fp.Single(p => p.Name == "state").Value, Unconfirmed, Unanswered);
            var o = fp.Single(p => p.Name == "operationId").Value;
            if (o.ValueKind != JsonValueKind.String) throw new ManualNotificationInputException(code);
            try { fromOp = o.GetString(); } catch (InvalidOperationException) { throw new ManualNotificationInputException(code); }
            if (fromOp is not { Length: >= 1 and <= 128 }) throw new ManualNotificationInputException(code);
        }
        var users = Ids(P("userIds"));
        if (all && (role != RoleAll || parts.Length > 0)) throw new ManualNotificationInputException(code);
        if (role == RoleSpectator && parts.Length > 0) throw new ManualNotificationInputException(code);
        var a = new ManualAudience(all, parts.Length > 0 ? RolePerformer : role, parts, fromOp, fromState, users);
        return !a.All && a.Role == RoleAll && a.PartIds.Length == 0 && a.FromOperationId is null && a.UserIds.Length == 0 ? null : a;
    }

    /// <summary>条件を適用して宛先（有効・メール確認済み。順序固定）を返す。全体管理者でなければ <c>All</c> は使えない（<c>null</c>＝許可なし）。前の通知が見つからないときも <c>null</c>。</summary>
    public static async Task<string[]?> ResolveAsync(ApplicationDbContext db, string eventId, ManualAudience? a, bool isAdmin, CancellationToken ct)
    {
        IQueryable<string> population;
        if (a is { All: true })
        {
            if (!isAdmin) return null;
            population = db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).Select(u => u.Id);
        }
        else
        {
            var role = a?.Role ?? RoleAll;
            var performers = Enumerable.Empty<string>();
            if (role != RoleSpectator)
            {
                var parts = a?.PartIds ?? [];
                performers = await db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId != null && (parts.Length == 0 || parts.Contains(p.PartDefinitionId)) &&
                        db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                        db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null))
                    .Select(p => p.AssignedUserId!).Distinct().ToListAsync(ct);
            }
            var spectators = role == RolePerformer ? [] : await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct);
            var people = performers.Concat(spectators).Distinct(StringComparer.Ordinal).ToArray();
            population = db.Users.AsNoTracking().Where(u => people.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => u.Id);
        }
        var ids = await population.ToListAsync(ct);
        if (a?.FromOperationId is { } op)
        {
            var info = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.Id == op && o.EventId == eventId).Select(o => o.ConfirmMode).SingleOrDefaultAsync(ct);
            if (info is null || info == ManualNotificationRules.ConfirmNone) return null;
            var recips = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.OperationId == op).Select(r => new { r.UserId, r.ConfirmedAt }).ToListAsync(ct);
            HashSet<string> from;
            if (a.FromState == Unanswered)
            {
                if (info != ManualNotificationRules.ConfirmQuestion) return null;
                var answered = await db.NoticeAnswers.AsNoTracking().Where(x => db.NoticeOperationQuestions.Any(q => q.Id == x.QuestionId && q.OperationId == op) && x.Value != null && x.Value != "").Select(x => x.UserId).Distinct().ToListAsync(ct);
                from = recips.Select(r => r.UserId).Except(answered).ToHashSet(StringComparer.Ordinal);
            }
            else from = recips.Where(r => r.ConfirmedAt == null).Select(r => r.UserId).ToHashSet(StringComparer.Ordinal);
            ids = ids.Where(from.Contains).ToList();
        }
        if (a is { UserIds.Length: > 0 }) { var pick = a.UserIds.ToHashSet(StringComparer.Ordinal); ids = ids.Where(pick.Contains).ToList(); }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }
}
