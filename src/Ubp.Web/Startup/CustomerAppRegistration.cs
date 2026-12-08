using Ubp.Application.Services;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Web.Startup;

/// <summary>تسجيل خدمات تطبيق العملاء — 0278 (منفصل عن ServiceRegistration لحد الـ 300 سطر).</summary>
public static class CustomerAppRegistration
{
    public static IServiceCollection AddCustomerApp(this IServiceCollection services)
    {
        services.AddScoped<ICustomerAppRepository, CustomerAppRepository>();
        services.AddScoped<CustomerAppAdminService>();
        services.AddScoped<CustomerAppService>();
        services.AddScoped<ICustomerAppStoreRepository, CustomerAppStoreRepository>();
        services.AddScoped<CustomerAppStoreService>();
        services.AddScoped<CustomerAppStoreAdminService>();
        return services;
    }
}
