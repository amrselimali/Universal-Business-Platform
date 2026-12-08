namespace CustomerApp.Services;

/// <summary>رمز الجلسة محفوظ في SecureStorage (مشفّر بمفاتيح Android Keystore).</summary>
public sealed class SessionStore
{
    private const string TokenKey = "customer_token";
    private string? _token;
    private bool _loaded;

    public string? Name { get; set; }
    public bool MustChangePassword { get; set; }
    public AppConfigDto? Config { get; set; }

    public async Task<string?> GetTokenAsync()
    {
        if (_loaded) return _token;
        try { _token = await SecureStorage.Default.GetAsync(TokenKey); }
        catch { _token = null; }
        _loaded = true;
        return _token;
    }

    public async Task SetTokenAsync(string token)
    {
        _token = token; _loaded = true;
        try { await SecureStorage.Default.SetAsync(TokenKey, token); } catch { /* يبقى في الذاكرة فقط */ }
    }

    public void Clear()
    {
        _token = null; _loaded = true; Name = null; MustChangePassword = false;
        try { SecureStorage.Default.Remove(TokenKey); } catch { }
    }
}
