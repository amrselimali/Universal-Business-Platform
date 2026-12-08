using System.Security.Cryptography;
using System.Text.Json;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;

namespace Ubp.Application.Services;

/// <summary>
/// إدارة تطبيق العملاء من جهة الموظفين: تفعيل حساب العميل وإعادة تعيين كلمة مروره وإيقافه
/// (صلاحية MANAGE_CUSTOMER_APP على شاشة العملاء)، وإعدادات ما يظهر في التطبيق — 0278.
/// </summary>
public sealed class CustomerAppAdminService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ICustomerAppRepository _repository;
    private readonly IPartnerRepository _partners;
    private readonly PasswordHasher _hasher;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;

    public CustomerAppAdminService(ICustomerAppRepository repository, IPartnerRepository partners,
        PasswordHasher hasher, PermissionService permissions, AuditService audit)
    {
        _repository = repository; _partners = partners; _hasher = hasher;
        _permissions = permissions; _audit = audit;
    }

    public async Task<CustomerAppAccountStatus> GetStatusAsync(ActorContext actor, Guid customerId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Customers, ActionCodes.View, ct: ct);
        await GetCustomerAsync(actor, customerId, ct);
        return await _repository.GetStatusAsync(customerId, ct);
    }

    /// <summary>
    /// تفعيل الحساب أو إعادة تعيين كلمة المرور: كلمة مرور مؤقتة من 6 أرقام تُغيَّر عند أول دخول.
    /// إذا كان للرقم حساب قائم (من فرع آخر) ولم يُطلب إعادة تعيين، يُربط السجل به بلا تغيير كلمة المرور.
    /// </summary>
    public async Task<CustomerAppActivation> ActivateAsync(ActorContext actor, Guid customerId,
        bool resetPassword, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Customers, ActionCodes.ManageCustomerApp,
            ct: ct);
        var customer = await GetCustomerAsync(actor, customerId, ct);
        var phone = CustomerAppPhone.Normalize(customer.Phone)
                    ?? throw new ValidationAppException("customer_app.phone_invalid");

        var existing = await _repository.GetAccountByPhoneAsync(phone, ct);
        var issuePassword = resetPassword || existing is null;
        var password = issuePassword ? NewTemporaryPassword() : "";
        var (accountId, existed) = await _repository.ActivateAsync(customerId, phone,
            issuePassword ? _hasher.Hash(password) : null, actor.UserId, ct);
        await _audit.WriteAsync(actor, "customer_app_accounts", accountId.ToString(),
            issuePassword ? (existed ? "RESET_PASSWORD" : "INSERT") : "LINK", null,
            new { customer_id = customerId, phone }, ct);

        var settings = await GetSettingsCoreAsync(ct);
        return new CustomerAppActivation
        {
            Phone = phone, TemporaryPassword = password, AccountExisted = existed,
            WhatsAppUrl = issuePassword
                ? BuildWhatsAppUrl(customer.WhatsAppPhone ?? customer.Phone, customer.NameAr,
                    phone, password, settings)
                : ""
        };
    }

    public async Task SetActiveAsync(ActorContext actor, Guid customerId, bool active,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Customers, ActionCodes.ManageCustomerApp,
            ct: ct);
        await GetCustomerAsync(actor, customerId, ct);
        var status = await _repository.GetStatusAsync(customerId, ct);
        if (status.AccountId is not { } accountId)
            throw new ValidationAppException("customer_app.not_activated");
        await _repository.SetActiveAsync(accountId, active, ct);
        await _audit.WriteAsync(actor, "customer_app_accounts", accountId.ToString(), "UPDATE",
            new { is_active = status.IsActive }, new { is_active = active }, ct);
    }

    public async Task<CustomerAppSettings> GetSettingsAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.View, ct: ct);
        return await GetSettingsCoreAsync(ct);
    }

    public async Task SaveSettingsAsync(ActorContext actor, CustomerAppSettings settings,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.SettingsGeneral, ActionCodes.Edit, ct: ct);
        settings.AppName = (settings.AppName ?? "").Trim();
        settings.DownloadUrl = string.IsNullOrWhiteSpace(settings.DownloadUrl)
            ? null : settings.DownloadUrl.Trim();
        if (settings.AppName.Length > 60)
            throw new ValidationAppException("validation.name_too_long");
        if (!System.Text.RegularExpressions.Regex.IsMatch(settings.PrimaryColor ?? "",
                "^#[0-9A-Fa-f]{6}$"))
            throw new ValidationAppException("customer_app.color_invalid");
        if (settings.DownloadUrl is not null &&
            !(Uri.TryCreate(settings.DownloadUrl, UriKind.Absolute, out var uri) &&
              uri.Scheme == Uri.UriSchemeHttps))
            throw new ValidationAppException("customer_app.download_url_invalid");
        if (settings.PulsePrice < 0 || settings.SlotMinutes is < 15 or > 120 ||
            settings.BookingDaysAhead is < 1 or > 60)
            throw new ValidationAppException("customer_app.amount_invalid");
        if (settings.SilverFrom < 0 || settings.GoldFrom < settings.SilverFrom ||
            settings.PlatinumFrom < settings.GoldFrom)
            throw new ValidationAppException("customer_app.tiers_invalid");
        settings.ReferralRewardText = string.IsNullOrWhiteSpace(settings.ReferralRewardText)
            ? null : settings.ReferralRewardText.Trim();
        var old = await GetSettingsCoreAsync(ct);
        await _repository.SaveSettingsJsonAsync(JsonSerializer.Serialize(settings, Json),
            actor.UserId, ct);
        await _audit.WriteAsync(actor, "customer_app_settings", "1", "UPDATE", old, settings, ct);
    }

    internal async Task<CustomerAppSettings> GetSettingsCoreAsync(CancellationToken ct)
    {
        var json = await _repository.GetSettingsJsonAsync(ct);
        return string.IsNullOrWhiteSpace(json)
            ? new CustomerAppSettings()
            : JsonSerializer.Deserialize<CustomerAppSettings>(json, Json) ?? new CustomerAppSettings();
    }

    private async Task<Partner> GetCustomerAsync(ActorContext actor, Guid customerId,
        CancellationToken ct)
    {
        var customer = await _partners.GetAsync(PartnerKind.Customer, customerId, ct)
                       ?? throw new NotFoundAppException();
        if (customer.ScopeType == "BRANCH" && customer.BranchId is { } branch &&
            !actor.CanAccessBranch(branch))
            throw new ForbiddenException("error.branch_not_allowed");
        return customer;
    }

    private static string NewTemporaryPassword() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string BuildWhatsAppUrl(string? whatsApp, string name, string phone,
        string password, CustomerAppSettings settings)
    {
        var appName = string.IsNullOrWhiteSpace(settings.AppName) ? "تطبيق العملاء" : settings.AppName;
        var text = $"أهلاً {name}،\nتم تفعيل حسابك في {appName}.\n" +
                   $"رقم الدخول: {phone}\nكلمة المرور المؤقتة: {password}\n" +
                   "سيُطلب منك تغييرها عند أول دخول." +
                   (settings.DownloadUrl is null ? "" : $"\nتحميل التطبيق: {settings.DownloadUrl}");
        var target = PhoneNumberFormatter.ToWhatsApp(whatsApp) ?? "";
        return $"https://wa.me/{target}?text={Uri.EscapeDataString(text)}";
    }
}
