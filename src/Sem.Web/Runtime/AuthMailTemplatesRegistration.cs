using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication.Mail;
namespace Sem.Web.Runtime;

public static class AuthMailTemplatesRegistration
{
    /// <summary>実配置だけで呼ぶ（demoでは登録しない）。登録が無い検査用ホストでは、各サービスが現行の直書き文面で送る。</summary>
    public static IServiceCollection AddSemAuthMailTemplates(this IServiceCollection services) => services.AddScoped<IAuthMailTemplates, PushDelivery.AuthMailTemplates>();
}
