using CustomerApp.Services;
using Microsoft.Extensions.Logging;

namespace CustomerApp;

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
        builder.Services.AddSingleton(new HttpClient
        {
            BaseAddress = new Uri(AppConfig.ServerUrl),
            Timeout = TimeSpan.FromSeconds(30)
        });
        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddSingleton<ApiClient>();
        return builder.Build();
    }
}
