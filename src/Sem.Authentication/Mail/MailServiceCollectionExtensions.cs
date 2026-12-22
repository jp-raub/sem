using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sem.Authentication.Mail;

public static class MailServiceCollectionExtensions
{
    // 実配置（authenticated）だけで呼ぶ。demoでは登録しない。
    // 送信器は ConfiguredEmailSender（DBの有効設定→無ければ NotConfigured。環境変数 SEM_MAIL_* は読まない）。
    public static IServiceCollection AddSemMail(this IServiceCollection services)
    {
        services.TryAddSingleton<ISemEmailSender>(sp => new ConfiguredEmailSender(sp));
        return services;
    }
}
