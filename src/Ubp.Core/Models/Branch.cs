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
    /// <summary>يشترط دوام اليوم التالي في الشفت المسائي فقط (بعد 18:00 القاهرة) عند إطفاء الخيار العام — 0356. افتراضياً مقفول.</summary>
    public bool RequireNextDayScheduleInEveningShiftOnly { get; set; }
    /// <summary>يشترط إدخال النقد المعدود وقراءة الأجهزة قبل إقفال الشفت اليدوي — 0348. افتراضياً مقفول.</summary>
    public bool RequireCountedCashAndMeterReadingBeforeShiftClose { get; set; }
    /// <summary>الحساب الجاري لهذا الفرع مع باقي الفروع — 0378. فارغ حتى يُربط من إعدادات الفرع.</summary>
    public Guid? CurrentAccountId { get; set; }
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
    public bool RequireNextDayScheduleInEveningShiftOnly { get; set; }
    public bool RequireCountedCashAndMeterReadingBeforeShiftClose { get; set; }
    /// <summary>الحساب الجاري للفرع — 0378. اختياري، وحساب واحد لا يخدم فرعين.</summary>
    public Guid? CurrentAccountId { get; set; }
    public Dictionary<string, object?> CustomFields { get; set; } = new();
}

/// <summary>
/// قرار اشتراط دوام اليوم التالي عند إقفال الشفت اليدوي — 0356.
/// الخيار العام مفعّل = الشرط دائماً ويغلب؛ العام مطفأ والمسائي مفعّل =
/// الشرط فقط بعد 18:00 بتوقيت القاهرة (18:00 بالضبط لا تشترط)؛
/// الاثنان مطفآن = لا شرط.
/// </summary>
public static class BranchShiftCloseScheduleRules
{
    private static readonly TimeZoneInfo Cairo = ResolveCairo();

    public static bool IsRequired(bool requireAlways, bool requireEveningOnly,
        DateTimeOffset nowUtc)
    {
        if (requireAlways) return true;
        if (!requireEveningOnly) return false;
        var cairoNow = TimeZoneInfo.ConvertTime(nowUtc, Cairo);
        return cairoNow.TimeOfDay > TimeSpan.FromHours(18);
    }

    private static TimeZoneInfo ResolveCairo()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }
}
