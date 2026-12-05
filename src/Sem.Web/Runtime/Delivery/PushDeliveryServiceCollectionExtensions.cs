using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Sem.Web.Runtime.PushDelivery;

public static class PushDeliveryServiceCollectionExtensions
{
    /// <summary>
    /// 実認証モードだけで呼ぶ（<c>AddSemEventReads</c> の中。demoでは登録しない）。VAPID設定（鍵ファイル・件名・公開鍵）が揃っていれば <see cref="HttpPushSender"/>、無ければ常に NotConfigured の <see cref="DisabledPushSender"/>。
    /// 本番のDIは <see cref="ProductionPushEndpointPolicy"/> 固定の構成だけを使う（検査用の規則は tests 内にだけある）。
    /// </summary>
    public static IServiceCollection AddSemPushDelivery(this IServiceCollection services)
    {
        services.TryAddSingleton<IPushSender>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            return PushVapidSettings.Load(name => configuration[name]) is { } settings
                ? new HttpPushSender(settings, sp.GetRequiredService<TimeProvider>())
                : new DisabledPushSender();
        });
        services.TryAddSingleton<NotificationWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationWorker>());
        return services;
    }
}
