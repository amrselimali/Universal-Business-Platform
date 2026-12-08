using Microsoft.AspNetCore.Components.WebView.Maui;

namespace CustomerApp;

/// <summary>صفحة واحدة تستضيف واجهة Blazor (Razor + CSS) داخل WebView.</summary>
public sealed class MainPage : ContentPage
{
    public MainPage()
    {
        var webView = new BlazorWebView { HostPage = "wwwroot/index.html" };
        webView.RootComponents.Add(new RootComponent
        {
            Selector = "#app", ComponentType = typeof(Components.Routes)
        });
        Content = webView;
    }
}
