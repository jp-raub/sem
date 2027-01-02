using System.Net;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス名の読み出し（読み取り専用）。画面・メール・Pushのどれも、共通設定の1か所（<c>ServiceSettings.Name</c>）の名前を使う。
/// 行が無ければ既存の読取と同じ <c>SiteStates.Name</c>。どちらも無い・規則を外れる値なら、送信側はアプリの名前（<see cref="Default"/>）にする。
/// </summary>
public static class ServiceName
{
    public const string Default = "SEM";

    public static async Task<string?> FindAsync(ApplicationDbContext db, CancellationToken ct) => ServiceNameRules.Normalize(
        await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Name).SingleOrDefaultAsync(ct)
        ?? await db.SiteStates.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Name).SingleOrDefaultAsync(ct));

    /// <summary>読めないときも例外にしない（表示・送信を止めない。内容は記録しない）。</summary>
    public static async Task<string?> TryFindAsync(ApplicationDbContext db, CancellationToken ct)
    {
        try { return await FindAsync(db, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>メール・Pushに載せる名前。</summary>
    public static async Task<string> ForMessagesAsync(ApplicationDbContext db, CancellationToken ct) => await TryFindAsync(db, ct) ?? Default;

    /// <summary>製品の最初のHTMLのタイトルと見出しへサービス名を入れる（ログイン前の画面でも出す）。名前が無ければ固定の既定のまま。</summary>
    public static string Brand(string html, string? name)
    {
        if (name is null) return html.Replace("Session Room — UI Mock", "Session Room");
        var text = WebUtility.HtmlEncode(name);
        return html.Replace("Session Room — UI Mock", text).Replace("<span>SESSION ROOM<small>", "<span>" + text + "<small>");
    }
}
