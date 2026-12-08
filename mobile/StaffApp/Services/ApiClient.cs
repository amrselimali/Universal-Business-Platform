using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace StaffApp.Services;

/// <summary>خطأ برسالة عربية جاهزة للعرض؛ Unauthorized يعني الرجوع لشاشة الدخول.</summary>
public sealed class ApiException(string message, bool unauthorized = false) : Exception(message)
{
    public bool Unauthorized { get; } = unauthorized;
}

/// <summary>
/// يكلّم نفس سيرفر الموقع: الدخول بـ /api/v1/auth (يوزر الموقع وصلاحياته)، والبيانات بـ /api/v1/mobile.
/// عند انتهاء رمز الدخول (401) يجدّده مرة واحدة بالرمز المحفوظ ثم يعيد الطلب.
/// </summary>
public sealed class ApiClient(HttpClient http, SessionStore session)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public async Task LoginAsync(string username, string password)
    {
        using var response = await SendRawAsync(HttpMethod.Post, "api/v1/auth/login",
            new { username, password }, auth: false);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response);
        var login = (await response.Content.ReadFromJsonAsync<LoginResponse>(Json))!;
        if (login.MustChangePassword)
            throw new ApiException("لازم تغيّر كلمة المرور من الموقع أولًا، وبعدها ادخل من الأبلكيشن.");
        await session.SaveAsync(login.AccessToken, login.RefreshToken);
        session.LastUsername = username;
    }

    /// <summary>يحدّث لون الأبلكيشن من إعدادات الويب؛ يرجّع true لو اللون اتغير.</summary>
    public async Task<bool> RefreshThemeAsync()
    {
        try
        {
            using var response = await SendRawAsync(HttpMethod.Get, "api/v1/mobile/theme", null, auth: false);
            if (!response.IsSuccessStatusCode) return false;
            var color = (await response.Content.ReadFromJsonAsync<ThemeDto>(Json))?.Color;
            if (color is null || !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$")
                || color == session.ThemeColor) return false;
            session.ThemeColor = color;
            return true;
        }
        catch { return false; }
    }

    private sealed class ThemeDto { public string? Color { get; set; } }

    /// <summary>استئناف الجلسة عند فتح الأبلكيشن بالرمز المحفوظ (بدون كتابة الباسورد).</summary>
    public async Task<bool> TryResumeAsync()
    {
        if (!string.IsNullOrEmpty(session.AccessToken)) return true;
        return await RefreshAsync();
    }

    public async Task LogoutAsync()
    {
        try { using var _ = await SendRawAsync(HttpMethod.Post, "api/v1/auth/logout", null, auth: true); }
        catch { }
        session.Clear();
    }

    public async Task<ProfileDto> ProfileAsync()
    {
        session.Profile = await GetAsync<ProfileDto>("api/v1/mobile/me");
        if (session.SelectedBranches.Count == 0)
            foreach (var b in session.Profile.Branches) session.SelectedBranches.Add(b.Id);
        return session.Profile;
    }

    public Task<ReservationPageDto> ReservationsAsync(string? search, IEnumerable<Guid> branches, int page)
    {
        var query = $"api/v1/mobile/reservations?page={page}&openOnly=true" +
                    $"&branches={string.Join(',', branches)}" +
                    (string.IsNullOrWhiteSpace(search) ? "" : "&search=" + Uri.EscapeDataString(search.Trim()));
        return GetAsync<ReservationPageDto>(query);
    }

    public Task<ExecutionFormDto> ExecutionFormAsync(Guid lineId) =>
        GetAsync<ExecutionFormDto>($"api/v1/mobile/reservations/{lineId}/execution");

    public async Task ExecuteAsync(Guid lineId, decimal quantity, Guid? employeeId, Guid? assetId,
        decimal meterUnits)
    {
        using var response = await SendWithRefreshAsync(HttpMethod.Post,
            $"api/v1/mobile/reservations/{lineId}/execute",
            new { quantity, employeeId, meteredAssetId = assetId, meterUnits });
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response);
    }

    private async Task<T> GetAsync<T>(string path)
    {
        using var response = await SendWithRefreshAsync(HttpMethod.Get, path, null);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private async Task<HttpResponseMessage> SendWithRefreshAsync(HttpMethod method, string path, object? body)
    {
        if (string.IsNullOrEmpty(session.AccessToken) && !await RefreshAsync())
            throw new ApiException("سجّل الدخول من فضلك.", unauthorized: true);
        var response = await SendRawAsync(method, path, body, auth: true);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        response.Dispose();
        if (!await RefreshAsync())
        {
            session.Clear();
            throw new ApiException("انتهت الجلسة. سجّل الدخول مرة أخرى.", unauthorized: true);
        }
        return await SendRawAsync(method, path, body, auth: true);
    }

    private async Task<bool> RefreshAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            var refresh = await session.GetRefreshAsync();
            if (string.IsNullOrEmpty(refresh)) return false;
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/auth/refresh");
            request.Headers.Add("Cookie", "ubp_refresh=" + refresh);
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) { session.Clear(); return false; }
            var tokens = (await response.Content.ReadFromJsonAsync<LoginResponse>(Json))!;
            await session.SaveAsync(tokens.AccessToken, tokens.RefreshToken);
            return true;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) { return false; }
        finally { _refreshLock.Release(); }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, object? body, bool auth)
    {
        var request = new HttpRequestMessage(method, path);
        if (auth && !string.IsNullOrEmpty(session.AccessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        try { return await http.SendAsync(request); }
        catch (Exception) { throw new ApiException("تعذّر الاتصال بالسيرفر. تأكد من الإنترنت وحاول مرة أخرى."); }
    }

    private static async Task<ApiException> ErrorAsync(HttpResponseMessage response)
    {
        string? code = null, message = null;
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
            if (json.TryGetProperty("error", out var e)) code = e.GetString();
            if (json.TryGetProperty("message", out var m)) message = m.GetString();
        }
        catch { }
        var text = code switch
        {
            "auth.invalid_credentials" => "اسم المستخدم أو كلمة المرور غير صحيحة.",
            "auth.no_branch" => "اليوزر غير مربوط بأي فرع. راجع مدير النظام.",
            "auth.session_expired" or "auth.invalid_refresh" => "انتهت الجلسة. سجّل الدخول مرة أخرى.",
            "auth.password_change_required" => "لازم تغيّر كلمة المرور من الموقع أولًا.",
            "error.forbidden" => "ليس لديك صلاحية لهذه العملية.",
            _ when !string.IsNullOrWhiteSpace(message) && message != code => message,
            _ when response.StatusCode == HttpStatusCode.TooManyRequests => "محاولات كثيرة. انتظر دقيقة وحاول مرة أخرى.",
            _ when response.StatusCode == HttpStatusCode.Forbidden => "ليس لديك صلاحية لهذه العملية.",
            _ => "حدث خطأ غير متوقع. حاول مرة أخرى."
        };
        return new ApiException(text, unauthorized: response.StatusCode == HttpStatusCode.Unauthorized);
    }
}
