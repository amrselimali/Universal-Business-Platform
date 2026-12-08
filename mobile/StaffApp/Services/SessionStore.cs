namespace StaffApp.Services;

/// <summary>
/// رمز الدخول (15 دقيقة) في الذاكرة، ورمز التجديد في SecureStorage (Android Keystore)
/// فيفضل الموظف داخلًا بعد قفل الأبلكيشن حتى تنتهي جلسته على السيرفر.
/// </summary>
public sealed class SessionStore
{
    private const string RefreshKey = "staff_refresh";
    private const string NameKey = "staff_name";
    private const string ThemeKey = "staff_theme";

    public string? AccessToken { get; set; }
    public ProfileDto? Profile { get; set; }
    public HashSet<Guid> SelectedBranches { get; } = new();

    public async Task<string?> GetRefreshAsync()
    {
        try { return await SecureStorage.Default.GetAsync(RefreshKey); } catch { return null; }
    }

    public async Task SaveAsync(string accessToken, string refreshToken)
    {
        AccessToken = accessToken;
        try { await SecureStorage.Default.SetAsync(RefreshKey, refreshToken); } catch { }
    }

    /// <summary>لون البرنامج من الويب (الإعدادات العامة)، محفوظ عشان يظهر من أول شاشة.</summary>
    public string ThemeColor
    {
        get => Preferences.Default.Get(ThemeKey, "#E91E8C");
        set => Preferences.Default.Set(ThemeKey, value);
    }

    public string? LastUsername
    {
        get => Preferences.Default.Get<string?>(NameKey, null);
        set => Preferences.Default.Set(NameKey, value);
    }

    public void Clear()
    {
        AccessToken = null; Profile = null; SelectedBranches.Clear();
        try { SecureStorage.Default.Remove(RefreshKey); } catch { }
    }
}
