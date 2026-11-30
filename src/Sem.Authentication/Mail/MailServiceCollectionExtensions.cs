using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sem.Authentication.Mail;

public static class MailServiceCollectionExtensions
{
    // 実配置（authenticated）だけで呼ぶ。demoでは登録しない。
    // 設定があればSMTP、無ければ常にNotConfiguredを返す送信器を登録する。
    public static IServiceCollection AddSemMail(this IServiceCollection services, MailSettings? settings)
    {
        if (settings is not null) {
            services.TryAddSingleton(settings);
            services.TryAddSingleton<ISemEmailSender, SmtpEmailSender>();
        } else services.TryAddSingleton<ISemEmailSender, DisabledEmailSender>();
        return services;
    }
}
