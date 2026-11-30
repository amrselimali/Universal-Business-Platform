using Ubp.Application.Services;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Web.Startup;

/// <summary>تسجيل خدمات أبلكيشن الموظفين — 0225 (منفصل عن ServiceRegistration لحد الـ 300 سطر).</summary>
public static class MobileAppRegistration
{
    public static IServiceCollection AddMobileApp(this IServiceCollection services)
    {
        services.AddScoped<IMobileAppRepository, MobileAppRepository>();
        services.AddScoped<MobileAppService>();
        return services;
    }
}
