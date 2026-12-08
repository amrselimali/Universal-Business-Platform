using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CustomerApp.Services;

/// <summary>خطأ برسالة عربية جاهزة للعرض؛ Unauthorized يعني الرجوع لشاشة الدخول.</summary>
public sealed class ApiException(string message, bool unauthorized = false, bool mustChangePassword = false)
    : Exception(message)
{
    public bool Unauthorized { get; } = unauthorized;
    public bool MustChangePassword { get; } = mustChangePassword;
}

public sealed class ApiClient(HttpClient http, SessionStore session)
{
    private const string Base = "api/v1/customer-app/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<AppConfigDto> GetConfigAsync()
    {
        session.Config ??= await SendAsync<AppConfigDto>(HttpMethod.Get, "config", null, auth: false);
        return session.Config;
    }

    public async Task<LoginDto> LoginAsync(string phone, string password)
    {
        var result = await SendAsync<LoginDto>(HttpMethod.Post, "login",
            new { phone, password }, auth: false);
        await session.SetTokenAsync(result.Token);
        session.Name = result.Name;
        session.MustChangePassword = result.MustChangePassword;
        return result;
    }

    public async Task ChangePasswordAsync(string current, string next)
    {
        await SendAsync<JsonElement>(HttpMethod.Post, "password",
            new { currentPassword = current, newPassword = next });
        session.MustChangePassword = false;
    }

    public async Task LogoutAsync()
    {
        try { await SendAsync<JsonElement>(HttpMethod.Post, "logout", null); }
        catch (ApiException) { }
        session.Clear();
    }

    public Task<HomeDto> HomeAsync() => SendAsync<HomeDto>(HttpMethod.Get, "home", null);
    public Task<List<PackageDto>> PackagesAsync() => SendAsync<List<PackageDto>>(HttpMethod.Get, "packages", null);
    public Task<List<SessionDto>> SessionsAsync() => SendAsync<List<SessionDto>>(HttpMethod.Get, "sessions", null);
    public Task<List<PaymentDto>> PaymentsAsync() => SendAsync<List<PaymentDto>>(HttpMethod.Get, "payments", null);
    public Task<List<AppointmentDto>> AppointmentsAsync() =>
        SendAsync<List<AppointmentDto>>(HttpMethod.Get, "appointments", null);

    public Task<List<BranchDto>> BranchesAsync() => SendAsync<List<BranchDto>>(HttpMethod.Get, "branches", null);
    public Task<List<DateTimeOffset>> SlotsAsync(Guid branchId, DateOnly day) =>
        SendAsync<List<DateTimeOffset>>(HttpMethod.Get, $"slots?branchId={branchId}&day={day:yyyy-MM-dd}", null);
    public Task<IdDto> RequestBookingAsync(Guid branchId, DateTimeOffset start, string? service, string? notes) =>
        SendAsync<IdDto>(HttpMethod.Post, "requests/booking", new { branchId, start, service, notes });
    public Task<IdDto> RequestPurchaseAsync(Guid branchId, Guid? catalogId, Guid? offerId, string? notes) =>
        SendAsync<IdDto>(HttpMethod.Post, "requests/purchase", new { branchId, catalogId, offerId, notes });
    public Task<List<RequestDto>> RequestsAsync() => SendAsync<List<RequestDto>>(HttpMethod.Get, "requests", null);
    public Task CancelRequestAsync(Guid id) => SendAsync<JsonElement>(HttpMethod.Post, $"requests/{id}/cancel", null);
    public Task<List<CatalogDto>> CatalogAsync() => SendAsync<List<CatalogDto>>(HttpMethod.Get, "catalog", null);
    public Task<List<OfferDto>> OffersAsync() => SendAsync<List<OfferDto>>(HttpMethod.Get, "offers", null);
    public Task<CalculatorDto> CalculatorAsync() => SendAsync<CalculatorDto>(HttpMethod.Get, "calculator", null);
    public Task<MembershipDto> MembershipAsync() => SendAsync<MembershipDto>(HttpMethod.Get, "membership", null);
    public Task ReferAsync(string name, string phone) =>
        SendAsync<JsonElement>(HttpMethod.Post, "referrals", new { name, phone });

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, bool auth = true)
    {
        using var request = new HttpRequestMessage(method, Base + path);
        if (auth)
        {
            var token = await session.GetTokenAsync();
            if (string.IsNullOrEmpty(token)) throw new ApiException("سجّل الدخول من فضلك", unauthorized: true);
            request.Headers.Add("X-Customer-Token", token);
        }
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        HttpResponseMessage response;
        try { response = await http.SendAsync(request); }
        catch (Exception) { throw new ApiException("تعذّر الاتصال بالسيرفر. تأكد من الإنترنت وحاول مرة أخرى."); }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return (await response.Content.ReadFromJsonAsync<T>(Json))!;

            string? code = null;
            try { code = (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("error").GetString(); }
            catch { }
            if (code == "customer_app.unauthorized") session.Clear();
            throw new ApiException(Message(code, response.StatusCode),
                unauthorized: code == "customer_app.unauthorized",
                mustChangePassword: code == "customer_app.must_change_password");
        }
    }

    private static string Message(string? code, HttpStatusCode status) => code switch
    {
        "customer_app.invalid_credentials" => "رقم الموبايل أو كلمة المرور غير صحيحة.",
        "customer_app.locked" => "تم إيقاف الدخول مؤقتًا بسبب محاولات خاطئة. حاول بعد ربع ساعة أو تواصل مع العيادة.",
        "customer_app.disabled" => "حسابك موقوف. تواصل مع العيادة.",
        "customer_app.not_enabled" => "التطبيق غير متاح حاليًا.",
        "customer_app.unauthorized" => "انتهت الجلسة. سجّل الدخول مرة أخرى.",
        "customer_app.must_change_password" => "غيّر كلمة المرور المؤقتة أولًا.",
        "customer_app.password_too_short" => "كلمة المرور الجديدة يجب ألا تقل عن 6 حروف أو أرقام.",
        "customer_app.current_password_wrong" => "كلمة المرور الحالية غير صحيحة.",
        "customer_app.password_same" => "اختر كلمة مرور مختلفة عن الحالية.",
        "customer_app.section_disabled" => "هذه الشاشة غير متاحة.",
        "customer_app.slot_unavailable" => "المعاد ده اتحجز أو مبقاش متاح. اختاري معاد تاني.",
        "customer_app.too_many_requests" => "عندك طلبات كتير مستنية رد العيادة. استني الرد أو الغي طلب.",
        "customer_app.request_not_pending" => "الطلب ده اتعامل معاه خلاص.",
        "customer_app.item_unavailable" => "الباقة دي مش متاحة دلوقتي.",
        "customer_app.offer_expired" => "العرض ده خلص.",
        "customer_app.offer_tier" => "العرض ده لمستوى عضوية أعلى.",
        "customer_app.branch_invalid" => "اختاري الفرع.",
        "customer_app.friend_name_required" => "اكتبي اسم صاحبتك.",
        "customer_app.phone_invalid" => "رقم الموبايل غير صحيح.",
        "customer_app.refer_self" => "ماينفعش تدعي نفسك 🙂",
        "customer_app.friend_exists" => "الرقم ده متسجل قبل كده.",
        _ when status == HttpStatusCode.TooManyRequests => "محاولات كثيرة. انتظر دقيقة وحاول مرة أخرى.",
        _ => "حدث خطأ غير متوقع. حاول مرة أخرى."
    };
}
