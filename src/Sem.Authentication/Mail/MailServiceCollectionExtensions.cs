using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sem.Authentication.Mail;

public static class MailServiceCollectionExtensions
{
    // 実配置（authenticated）だけで呼ぶ。demoでは登録しない。
    // SMTP実装は後続のPRで接続する。それまでは設定の有無にかかわらずNotConfiguredを返す。
    public static IServiceCollection AddSemMail(this IServiceCollection services, MailSettings? settings)
    {
        if (settings is not null) services.TryAddSingleton(settings);
        services.TryAddSingleton<ISemEmailSender, DisabledEmailSender>();
        return services;
    }
}
