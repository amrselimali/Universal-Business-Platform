namespace Ubp.Core.Models;

public sealed class Branch
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>يشترط حجزاً مؤكداً للعميل مع الموظف في نفس اليوم قبل تنفيذ الخدمة — 0213.</summary>
    public bool RequireConfirmedBookingForExecution { get; set; }
    /// <summary>يشترط دوام/موعد اليوم التالي لموظفي إدارة الوقت قبل إقفال الشفت اليدوي — 0329. افتراضياً مفعّل كما كان.</summary>
    public bool RequireNextDayScheduleBeforeShiftClose { get; set; } = true;
    /// <summary>يشترط إدخال النقد المعدود وقراءة الأجهزة قبل إقفال الشفت اليدوي — 0348. افتراضياً مقفول.</summary>
    public bool RequireCountedCashAndMeterReadingBeforeShiftClose { get; set; }
    public Dictionary<string, object?> CustomFields { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; } = 1;
}

public sealed class BranchInput
{
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public bool IsActive { get; set; } = true;
    public bool RequireConfirmedBookingForExecution { get; set; }
    public bool RequireNextDayScheduleBeforeShiftClose { get; set; } = true;
    public bool RequireCountedCashAndMeterReadingBeforeShiftClose { get; set; }
    public Dictionary<string, object?> CustomFields { get; set; } = new();
}
