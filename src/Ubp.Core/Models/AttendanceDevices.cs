namespace Ubp.Core.Models;

/// <summary>جهاز حضور/بصمة مسجَّل في النظام — محايد للبائع (بلا اسم بائع أو رابط).</summary>
public sealed class AttendanceDevice
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>نطاق الفرع؛ NULL = كل الفروع (معلومة تنظيمية، لا تُقيّد الاستقبال).</summary>
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    /// <summary>هاش SHA-256 (hex) لمفتاح API — المفتاح الخام لا يُخزَّن أبداً.</summary>
    public string ApiKeyHash { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>ربط كود موظف لدى ماكينة معينة بموظف النظام.</summary>
public sealed class AttendanceDeviceEmployeeCode
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string DeviceEmployeeCode { get; set; } = "";
    public Guid EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeName { get; set; }
    /// <summary>كود الماكينة/اسمها — لعرض ربط الموظف لكل ماكينة من شاشة الموظف.</summary>
    public string? DeviceCode { get; set; }
    public string? DeviceName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>سطر في سجل استقبال أحداث الحضور (مقبول أو مرفوض مع السبب).</summary>
public sealed class AttendanceIngestLogRow
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string DeviceEmployeeCode { get; set; } = "";
    public Guid? EmployeeId { get; set; }
    public DateTimeOffset EventTimestamp { get; set; }
    /// <summary>وقت البصمة المحلي كما أرسلته الماكينة بإزاحتها (0286).</summary>
    public TimeOnly? EventLocalTime { get; set; }
    public DateOnly WorkDate { get; set; }
    /// <summary>in = دخول، out = خروج.</summary>
    public string Direction { get; set; } = "";
    public string? DeviceRecordNo { get; set; }
    /// <summary>accepted | rejected.</summary>
    public string Status { get; set; } = "";
    /// <summary>سبب القبول/الرفض (accepted | duplicate | unknown_employee_code | invalid_direction | invalid_timestamp | future_timestamp).</summary>
    public string? Reason { get; set; }
    public string? Payload { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    /// <summary>دفعة الاستيراد (0292)؛ NULL للأحداث قبلها.</summary>
    public Guid? ImportBatchId { get; set; }
}

/// <summary>حدث مقبول يُستخدم لإعادة حساب يومية الحضور (الطابع UTC كما يعيده Npgsql).</summary>
public sealed record AcceptedAttendanceEvent(DateTime EventTimestamp, string Direction,
    TimeOnly? EventLocalTime = null);

// ===========================================================================
// مزامنة السحب عبر الإنترنت + استيراد الملفات — 0255.
// ===========================================================================

/// <summary>إعدادات سحب جهاز واحد (صف واحد لكل جهاز)؛ الاعتماد الصادر يُخزَّن كما هو
/// على سابقة توكن واتساب (branch_whatsapp_settings.access_token) لأنه يجب إرساله
/// كما هو عند كل سحب.</summary>
public sealed class AttendanceDeviceSyncSettings
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string SyncUrl { get; set; } = "";
    /// <summary>none | bearer | basic | header.</summary>
    public string AuthKind { get; set; } = "none";
    /// <summary>السر كما هو: bearer توكن، basic "user:password"، header قيمة الهيدر.</summary>
    public string? AuthSecret { get; set; }
    /// <summary>اسم الهيدر عند auth_kind = header (الافتراضي Authorization).</summary>
    public string? AuthHeaderName { get; set; }
    public string AdapterKey { get; set; } = "generic-http-json";
    public int IntervalMinutes { get; set; } = 60;
    public bool IsEnabled { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public string? LastSyncStatus { get; set; }
    public string? LastSyncMessage { get; set; }
    public int LastSyncAccepted { get; set; }
    public int LastSyncRejected { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>ملف تعريف ربط أعمدة: اسم عمود الملف لكل حقل موحد.</summary>
public sealed class AttendanceImportProfile
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string Name { get; set; } = "افتراضي";
    /// <summary>حقل موحد → اسم عمود في الملف (مثال: event_time → "الوقت").</summary>
    public Dictionary<string, string> Mapping { get; set; } = new();
    public bool IsDefault { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>سطر في سجل عمليات المزامنة.</summary>
public sealed class AttendanceSyncRun
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>scheduled | manual.</summary>
    public string TriggeredBy { get; set; } = "";
    /// <summary>ok | failed | disabled.</summary>
    public string Status { get; set; } = "";
    public int Accepted { get; set; }
    public int Rejected { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>دفعة استيراد بصمة واحدة قابلة للإلغاء كاملة (0292).</summary>
public sealed class AttendanceImportBatch
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string? DeviceCode { get; set; }
    public string? DeviceName { get; set; }
    /// <summary>file | pull | api.</summary>
    public string Source { get; set; } = "file";
    public string? FileName { get; set; }
    /// <summary>active | cancelled.</summary>
    public string Status { get; set; } = "active";
    public int AcceptedCount { get; set; }
    public int RejectedCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
}
