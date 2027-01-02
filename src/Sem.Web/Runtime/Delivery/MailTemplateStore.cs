using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
using Sem.Hosting;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// メール文面の共通項目（サービス名・署名）。送信側が <see cref="MailTemplateStore"/> から読み、全文面の <c>{{service_name}}</c>・<c>{{signature}}</c> へ差し込む。
/// 既定（行なし・読めない・壊れた値）は <see cref="Default"/>（サービス名 SEM・署名なし）。サービス名はサービス設定（<see cref="ServiceName"/>）の1か所から読み、メールだけの別名は持たない（<c>MailTemplateSettings.ServiceName</c> の列は使わない）。
/// </summary>
public sealed record MailTemplateCommon(string ServiceName, string Signature)
{
    public static readonly MailTemplateCommon Default = new(Runtime.ServiceName.Default, "");

    /// <summary>署名ブロックの値。空なら空文字、あれば前後に改行を足す（空行を増やさない）。</summary>
    public string SignatureBlock => Signature.Length == 0 ? "" : "\n" + Signature + "\n";

    /// <summary>保存された値を、送信に使える形へ直す。サービス名が規則（<see cref="ServiceNameRules"/>）を外れる、署名が201字以上・改行以外の制御文字・<c>{{</c>・<c>}}</c> を含むときは、その項目だけ既定へ戻す（壊れた値を差し込まない）。</summary>
    public static MailTemplateCommon From(string? serviceName, string? signature)
    {
        var name = ServiceNameRules.Normalize(serviceName) ?? Default.ServiceName;
        var sig = (signature ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        if (sig.Length > 200 || sig.Any(c => (char.IsControl(c) && c != '\n') || c is '\u2028' or '\u2029') || sig.Contains("{{", StringComparison.Ordinal) || sig.Contains("}}", StringComparison.Ordinal)) sig = Default.Signature;
        return new MailTemplateCommon(name, sig);
    }
}

/// <summary>
/// 送信側の、メール文面（<c>MailTemplates</c>）と共通項目（<c>MailTemplateSettings</c>）の読み出し（T30 ③-2。読み取り専用）。
/// 送信1通ごとに主キー検索2回だけ（キャッシュしない＝保存直後の送信にも新しい版が使われる）。<c>AsNoTracking</c> で読み、書かない。
/// 読めない（表が無い・DBの失敗など）ときは既定（編集文面なし・既定の共通項目）として扱い、送信は止めない。記録は固定語と種類IDだけ（文面・値・宛先は出さない）。
/// </summary>
public static class MailTemplateStore
{
    /// <summary>編集文面（件名・本文が両方 NULL でなく、カタログで編集可能な種類のとき）と共通項目を読む。</summary>
    public static async Task<(MailTemplateOverride? Template, MailTemplateCommon Common)> LoadAsync(ApplicationDbContext db, string kindId, CancellationToken ct)
        => (await FindAsync(db, kindId, ct), await CommonAsync(db, ct));

    public static async Task<MailTemplateOverride?> FindAsync(ApplicationDbContext db, string kindId, CancellationToken ct)
    {
        if (!MailTemplateCatalog.UserEditable(MailTemplateCatalog.Find(kindId))) return null;
        try
        {
            var row = await db.MailTemplates.AsNoTracking().Where(t => t.KindId == kindId).Select(t => new { t.SubjectTemplate, t.BodyTemplate }).SingleOrDefaultAsync(ct);
            return row is { SubjectTemplate: { } s, BodyTemplate: { } b } ? new MailTemplateOverride(s, b) : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("メール文面テンプレート：編集文面を読めないため既定の文面で送ります（" + kindId + "）");
            return null;
        }
    }

    public static async Task<MailTemplateCommon> CommonAsync(ApplicationDbContext db, CancellationToken ct)
    {
        try
        {
            var row = await db.MailTemplateSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => new { s.Signature }).SingleOrDefaultAsync(ct);
            return MailTemplateCommon.From(await Runtime.ServiceName.FindAsync(db, ct), row?.Signature);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("メール文面テンプレート：共通項目を読めないため既定の値で送ります");
            return MailTemplateCommon.Default;
        }
    }
}
