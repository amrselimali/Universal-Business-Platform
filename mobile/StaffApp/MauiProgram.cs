using StaffApp.Services;
using Microsoft.Extensions.Logging;

namespace StaffApp;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        // الكوكيز تُدار يدويًا (رمز التجديد محفوظ في SecureStorage ويُرسل عند الحاجة فقط).
        builder.Services.AddSingleton(new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = new Uri(AppConfig.ServerUrl),
            Timeout = TimeSpan.FromSeconds(30)
        });
        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddSingleton<ApiClient>();
        return builder.Build();
    }
}
