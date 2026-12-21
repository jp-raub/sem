using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 認証まわりの通知メールの文面を、保存された編集文面と共通項目（サービス名・署名）で作る（T30 ⑤）。業務通知と同じ <see cref="MailTemplateComposition.Build"/> を通る
/// （編集文面→既定文面→現行の直書き。安全の一文は常に付く）。読み込みの失敗は <see cref="MailTemplateStore"/> が既定へ倒す。
/// </summary>
public sealed class AuthMailTemplates(ApplicationDbContext db) : IAuthMailTemplates
{
    public async Task<(string Subject, string Body)> ComposeAsync(string kindId, IReadOnlyDictionary<string, string> values, Func<(string Subject, string Body)> legacy, CancellationToken ct)
    {
        var (template, common) = await MailTemplateStore.LoadAsync(db, kindId, ct);
        return MailTemplateComposition.Build(kindId, values, template, legacy, common);
    }
}
