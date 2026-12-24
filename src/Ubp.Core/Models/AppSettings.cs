namespace Ubp.Core.Models;

public sealed class AppSettings
{
    public Guid Id { get; set; }
    public string CompanyName { get; set; } = "Universal Business Platform";
    public string? LogoUrl { get; set; }
    public string DefaultLanguage { get; set; } = "ar";
    public string DateFormat { get; set; } = "dd/MM/yyyy";
    public string TimeFormat { get; set; } = "HH:mm";
    public string NumberFormat { get; set; } = "#,##0.00";
    /// <summary>منطقة IANA للعرض؛ التخزين يبقى UTC (الترحيل 0037).</summary>
    public string TimeZone { get; set; } = "Africa/Cairo";
    public short SessionTimeoutMinutes { get; set; } = 30;
    public short PasswordMinLength { get; set; } = 8;
    public short MaxFailedAttempts { get; set; } = 5;
    public short LockoutMinutes { get; set; } = 15;
    public bool AllowNegativeStock { get; set; }
    /// <summary>خضوع الشركة لضريبة المرتبات — 0268. الإطفاء يجعل شاشات إعدادات الضريبة للعرض فقط ويحسب المحرك الضريبة صفراً.</summary>
    public bool SubjectToPayrollTax { get; set; } = true;
    /// <summary>خضوع الشركة للتأمينات الاجتماعية — 0268. الإطفاء يجعل شاشات إعدادات التأمينات للعرض فقط ويحسب المحرك حصتي التأمين صفراً.</summary>
    public bool SubjectToSocialInsurance { get; set; } = true;
    /// <summary>خضوع الشركة للتأمين الصحي — 0268. الإطفاء يجعل شاشات إعدادات التأمين الصحي للعرض فقط ويحسب المحرك حصتي الصحة صفراً.</summary>
    public bool SubjectToHealthInsurance { get; set; } = true;
    public short BookingDefaultDueDays { get; set; } = 30;
    public bool BlockExpiredIssue { get; set; } = true;
    public short DeliveryRequiresCollection { get; set; }
    public bool ReserveStockOnBooking { get; set; } = true;
    public bool AutoInvoiceOnDelivery { get; set; } = true;
    public short InvoiceGroupingMode { get; set; }
    public short AppointmentSlotMinutes { get; set; } = 15;
    public string MeterUnitLabel { get; set; } = "عدد الوحدات";
    /// <summary>اللون العام (Primary) للبرنامج بصيغة #RRGGBB — 0090.</summary>
    public string ThemeColor { get; set; } = "#0F766E";
    public string? PosReceiptFooter { get; set; }
    public bool AutoFollowUpOverdue { get; set; }
    /// <summary>إظهار خلية «القناة» في شاشة متابعة العملاء — 0333. الافتراضي غير مفعّل،
    /// فلا تظهر الخلية حتى تُفعَّل يدوياً من إعدادات الشركة وتحفظ المتابعة «اتصال».</summary>
    public bool ShowFollowUpChannel { get; set; }
    /// <summary>إظهار أزرار شاشة مصروفات تشغيلية الحالية (0338): الافتراضي
    /// ظاهر كما هو الآن، وإطفاء زر يخفيه وسطر تسجيله من الشاشة.</summary>
    public bool ShowExpenseButton { get; set; } = true;
    public bool ShowCashHandoverButton { get; set; } = true;
    public bool ShowEmployeeAdvanceButton { get; set; } = true;
    public bool ShowItemTransferButton { get; set; } = true;
    public bool ShowPurchaseReturnButton { get; set; } = true;
    /// <summary>خلايا شاشة إضافة عميل المخفية من الإعدادات (0344)، مفصولة بفاصلة.
    /// فارغ = كل الخلايا الحالية ظاهرة كما كانت قبل التحديث.</summary>
    public string CustomerDialogHiddenFields { get; set; } = "";
    /// <summary>الدكتور الافتراضي لجلسات السيلفي — 0351.</summary>
    public Guid? SelfieDefaultEmployeeId { get; set; }
    /// <summary>صنف السيلفي المحدد — 0351.</summary>
    public Guid? SelfieItemId { get; set; }
    /// <summary>تبويب أصناف السيلفي — 0351.</summary>
    public Guid? SelfieCategoryId { get; set; }
    public bool IsSelfieItem(Guid itemId, Guid? categoryId) =>
        (SelfieItemId is { } i && i == itemId) ||
        (SelfieCategoryId is { } c && categoryId == c);
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; } = 1;

    /// <summary>نسخة مستقلة للتعديل في الواجهة دون المساس بالنسخة المخزنة في الكاش.</summary>
    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
