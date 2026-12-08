using System.Security.Cryptography;
using System.Text;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;

namespace Ubp.Application.Services;

/// <summary>
/// خدمة تطبيق العملاء من جهة العميل: الدخول برقم الموبايل وكلمة المرور، والجلسات، وتغيير كلمة المرور.
/// مستقلة تمامًا عن دخول الموظفين: لا تصدر JWT ولا تُنشئ ActorContext، فلا يصل العميل لأي خدمة موظفين.
/// </summary>
public sealed partial class CustomerAppService
{
    public const int LockThreshold = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(90);
    public const int MinPasswordLength = 6;

    private readonly ICustomerAppRepository _repository;
    private readonly IReservationRepository _reservations;
    private readonly CustomerAppAdminService _admin;
    private readonly PasswordHasher _hasher;

    public CustomerAppService(ICustomerAppRepository repository,
        IReservationRepository reservations, CustomerAppAdminService admin, PasswordHasher hasher)
    {
        _repository = repository; _reservations = reservations; _admin = admin; _hasher = hasher;
    }

    /// <summary>إعدادات العرض العامة (الاسم واللون والشاشات) — تُقرأ قبل الدخول.</summary>
    public Task<CustomerAppSettings> GetPublicSettingsAsync(CancellationToken ct = default) =>
        _admin.GetSettingsCoreAsync(ct);

    public async Task<CustomerAppLoginResult> LoginAsync(string? phone, string? password,
        string? ip, CancellationToken ct = default)
    {
        var settings = await _admin.GetSettingsCoreAsync(ct);
        if (!settings.Enabled) return Fail("customer_app.not_enabled");

        var normalized = CustomerAppPhone.Normalize(phone);
        var secret = CustomerAppPhone.LatinDigits(password ?? "");
        var account = normalized is null ? null : await _repository.GetAccountByPhoneAsync(normalized, ct);
        if (account is null)
        {
            _hasher.FakeVerify(secret);
            return Fail("customer_app.invalid_credentials");
        }
        if (account.LockedUntil is { } until && until > DateTimeOffset.UtcNow)
            return Fail("customer_app.locked");
        if (!_hasher.Verify(secret, account.PasswordHash))
        {
            await _repository.RecordFailedLoginAsync(account.Id, LockThreshold, LockFor, ct);
            return Fail("customer_app.invalid_credentials");
        }
        if (!account.IsActive) return Fail("customer_app.disabled");

        var token = NewToken();
        var sessionId = Guid.CreateVersion7();
        await _repository.CreateSessionAsync(sessionId, account.Id, HashToken(token),
            DateTimeOffset.UtcNow.Add(SessionLifetime), ip, ct);
        var identity = await _repository.GetIdentityAsync(HashToken(token), ct);
        if (identity is null || identity.CustomerIds.Count == 0)
        {
            await _repository.RevokeSessionAsync(sessionId, ct);
            return Fail("customer_app.invalid_credentials");
        }
        await _repository.RecordSuccessfulLoginAsync(account.Id, ct);
        return new CustomerAppLoginResult
        {
            Success = true, Token = token, MustChangePassword = account.MustChangePassword,
            Name = await _repository.GetDisplayNameAsync(identity.CustomerIds, ct)
        };
    }

    /// <summary>يستخرج هوية العميل من رمز الجلسة؛ null إذا كان الرمز غير صالح أو التطبيق موقوفًا.</summary>
    public async Task<CustomerAppIdentity?> AuthenticateAsync(string? token,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;
        if (!(await _admin.GetSettingsCoreAsync(ct)).Enabled) return null;
        var identity = await _repository.GetIdentityAsync(HashToken(token), ct);
        return identity is { CustomerIds.Count: > 0 } ? identity : null;
    }

    public async Task ChangePasswordAsync(CustomerAppIdentity identity, string? current,
        string? next, CancellationToken ct = default)
    {
        var newPassword = CustomerAppPhone.LatinDigits(next ?? "");
        if (newPassword.Length < MinPasswordLength || newPassword.Length > 64)
            throw new ValidationAppException("customer_app.password_too_short");
        var account = await _repository.GetAccountByPhoneAsync(identity.Phone, ct)
                      ?? throw new NotFoundAppException();
        if (!_hasher.Verify(CustomerAppPhone.LatinDigits(current ?? ""), account.PasswordHash))
            throw new ValidationAppException("customer_app.current_password_wrong");
        if (_hasher.Verify(newPassword, account.PasswordHash))
            throw new ValidationAppException("customer_app.password_same");
        await _repository.ChangePasswordAsync(account.Id, _hasher.Hash(newPassword),
            identity.SessionId, ct);
    }

    public Task LogoutAsync(CustomerAppIdentity identity, CancellationToken ct = default) =>
        _repository.RevokeSessionAsync(identity.SessionId, ct);

    private static CustomerAppLoginResult Fail(string key) => new() { Success = false, ErrorKey = key };

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
