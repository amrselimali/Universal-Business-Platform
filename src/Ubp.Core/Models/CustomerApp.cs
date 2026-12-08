namespace Ubp.Core.Models;

/// <summary>إعدادات تطبيق العملاء: ما يظهر للعميل من شاشات وحقول — 0278.</summary>
public sealed class CustomerAppSettings
{
    public bool Enabled { get; set; }
    public string AppName { get; set; } = "";
    public string PrimaryColor { get; set; } = "#E91E8C";
    /// <summary>رابط تنزيل التطبيق (يُرسل للعميل في رسالة التفعيل).</summary>
    public string? DownloadUrl { get; set; }

    public bool ShowPackages { get; set; } = true;
    public bool ShowSessions { get; set; } = true;
    public bool ShowPayments { get; set; } = true;
    public bool ShowAppointments { get; set; } = true;
    public bool ShowBalance { get; set; } = true;

    public bool ShowBranch { get; set; } = true;
    public bool ShowUnitPrice { get; set; }
    public bool ShowPackageValue { get; set; } = true;
    public bool ShowPaidAndDue { get; set; } = true;
    public bool ShowExpiry { get; set; } = true;
    public bool ShowEmployee { get; set; }
}

/// <summary>حالة حساب التطبيق لسجل عميل (تُعرض للاستقبال).</summary>
public sealed class CustomerAppAccountStatus
{
    public Guid CustomerId { get; set; }
    public string? Phone { get; set; }
    public Guid? AccountId { get; set; }
    public bool IsActive { get; set; }
    public bool MustChangePassword { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    /// <summary>عدد سجلات العميل (فروع) المربوطة بنفس الحساب.</summary>
    public int LinkedCustomers { get; set; }
}

/// <summary>نتيجة تفعيل/إعادة تعيين: كلمة المرور المؤقتة ورسالة واتساب جاهزة.</summary>
public sealed class CustomerAppActivation
{
    public string Phone { get; set; } = "";
    public string TemporaryPassword { get; set; } = "";
    public string WhatsAppUrl { get; set; } = "";
    public bool AccountExisted { get; set; }
}

/// <summary>حساب العميل كما يُقرأ عند الدخول (يحمل الهاش؛ لا يُعاد للتطبيق).</summary>
public sealed class CustomerAppAccount
{
    public Guid Id { get; set; }
    public string Phone { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool MustChangePassword { get; set; }
    public bool IsActive { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
}

/// <summary>هوية العميل المستخرجة من رمز جلسة التطبيق — المصدر الوحيد لنطاق بياناته.</summary>
public sealed class CustomerAppIdentity
{
    public Guid AccountId { get; init; }
    public Guid SessionId { get; init; }
    public string Phone { get; init; } = "";
    public bool MustChangePassword { get; init; }
    public IReadOnlyList<Guid> CustomerIds { get; init; } = Array.Empty<Guid>();
}

public sealed class CustomerAppLoginResult
{
    public bool Success { get; init; }
    public string? ErrorKey { get; init; }
    public string? Token { get; init; }
    public bool MustChangePassword { get; init; }
    public string? Name { get; init; }
}

public sealed class CustomerAppHome
{
    public string Name { get; set; } = "";
    public decimal RemainingSessions { get; set; }
    public int ActivePackages { get; set; }
    /// <summary>المستحق على العميل من خدماته (قيمة − مسدد)؛ null إذا كان مخفيًا بالإعدادات.</summary>
    public decimal? DueAmount { get; set; }
    public CustomerAppAppointment? NextAppointment { get; set; }
    public int ExpiringSoon { get; set; }
}

public sealed class CustomerAppPackage
{
    public string? BranchName { get; set; }
    public string? BookingNo { get; set; }
    public DateTime BookingDate { get; set; }
    public string ItemName { get; set; } = "";
    public decimal BookedQty { get; set; }
    public decimal ConsumedQty { get; set; }
    public decimal RemainingQty { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal? PackageValue { get; set; }
    public decimal? PaidAmount { get; set; }
    public decimal? DueAmount { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class CustomerAppSession
{
    public DateTime Date { get; set; }
    public string ItemName { get; set; } = "";
    public decimal Quantity { get; set; }
    public string? BranchName { get; set; }
    public string? EmployeeName { get; set; }
}

public sealed class CustomerAppPayment
{
    public DateTime Date { get; set; }
    public string? DocNo { get; set; }
    public decimal Amount { get; set; }
    public string? BranchName { get; set; }
}

public sealed class CustomerAppAppointment
{
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public string Status { get; set; } = "";
    public string? BranchName { get; set; }
    public string? EmployeeName { get; set; }
}
