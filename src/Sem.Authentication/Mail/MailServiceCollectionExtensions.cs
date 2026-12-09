using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sem.Authentication.Mail;

public static class MailServiceCollectionExtensions
{
    // 実配置（authenticated）だけで呼ぶ。demoでは登録しない。
    // 送信器は ConfiguredEmailSender（DBの有効設定→無ければ環境変数の設定→無ければ NotConfigured。MAIL-SETTINGS-WEB-DESIGN 10章②）。
    // DBに有効設定が無い間は、環境変数の設定があれば現行と同じ SmtpEmailSender で送り、無ければ常に NotConfigured を返す。
    public static IServiceCollection AddSemMail(this IServiceCollection services, MailSettings? settings)
    {
        if (settings is not null) services.TryAddSingleton(settings);
        services.TryAddSingleton<ISemEmailSender>(sp => new ConfiguredEmailSender(sp, settings));
        return services;
    }
}
