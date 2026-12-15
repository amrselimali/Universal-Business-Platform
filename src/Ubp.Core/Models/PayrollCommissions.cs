namespace Ubp.Core.Models;

/// <summary>طرق حساب عمولة الصنف (0287): بالكمية، بنسبة إيراد مركّبة، أو كلاهما.</summary>
public static class PayrollCommissionMethods
{
    public const string Quantity = "quantity";
    public const string Revenue = "revenue";
    public const string Both = "both";
    public static IReadOnlyList<string> All { get; } = new[] { Quantity, Revenue, Both };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>أساس كمية العمولة: الكمية المنفذة أو وحدات العدّاد (مثل النبضات).</summary>
public static class PayrollCommissionQuantityBases
{
    public const string Quantity = "quantity";
    public const string MeterUnits = "meter_units";
    public static IReadOnlyList<string> All { get; } = new[] { Quantity, MeterUnits };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>
/// علاقة محرك العمولات بمزوّد التنفيذ القائم (EXECUTION_TOTAL): المزوّد يقرأ
/// قيمة التنفيذ نفسها، فجمعه في معادلة مع عمولة المحرك ازدواج. الوضع
/// zero_when_commission يصفّر متغير المزوّد لمن دخلته عمولة المحرك في الدورة،
/// وkeep يبقيه كما هو على مسؤولية المستخدم (0287).
/// </summary>
public static class PayrollCommissionProviderModes
{
    public const string ZeroWhenCommission = "zero_when_commission";
    public const string Keep = "keep";
    public static IReadOnlyList<string> All { get; } = new[] { ZeroWhenCommission, Keep };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>أساس إيراد العمولة: الصافي بلا ضريبة (أساس المزوّد القائم) أو الإجمالي.</summary>
public static class PayrollCommissionRevenueBases
{
    public const string Net = "net";
    public const string Total = "total";
    public static IReadOnlyList<string> All { get; } = new[] { Net, Total };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>حارس أجر الجلسة مع مرتب مفعَّل في الفترة نفسها: إيقاف/تنبيه/ملاحظة مانعة.</summary>
public static class PayrollSessionFeeGuardModes
{
    public const string Off = "off";
    public const string Warning = "warning";
    public const string Blocking = "blocking";
    public static IReadOnlyList<string> All { get; } = new[] { Off, Warning, Blocking };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
    public static string Normalize(string? value) => IsValid(value) ? value! : Warning;
}

/// <summary>حالات دفتر العمولة (0287).</summary>
public static class PayrollCommissionEntryStatuses
{
    public const string Included = "included";
    public const string HeldUnlisted = "held_unlisted";
    public const string HeldUncollected = "held_uncollected";
    public const string Excluded = "excluded";
}

/// <summary>
/// إعدادات محرك عمولات التنفيذ وأجر الجلسة (صف واحد — 0287). معطّلة
/// افتراضياً: لا يتغير أي حساب حتى يفعّلها المستخدم من الشاشة ويختار بند
/// المرتبات الذي تدخل فيه العمولة ويُفعّله للموظفين من ملفاتهم.
/// </summary>
public sealed class PayrollCommissionSettings
{
    public bool IsEnabled { get; set; }
    public Guid? PayrollItemId { get; set; }
    public string? PayrollItemCode { get; set; }
    public bool HoldUncollectedEnabled { get; set; }
    public string ExecutionProviderMode { get; set; } =
        PayrollCommissionProviderModes.ZeroWhenCommission;
    public string RevenueBasis { get; set; } = PayrollCommissionRevenueBases.Net;
    public decimal CollectionTolerance { get; set; }
    public string SessionFeeGuardMode { get; set; } = PayrollSessionFeeGuardModes.Warning;
}

/// <summary>قاعدة عمولة صنف من الشاشة (0287). النسب قيم مئوية: 50 تعني 50٪.</summary>
public sealed class PayrollCommissionItemRule
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemNameAr { get; set; } = "";
    /// <summary>بند المرتبات المستهدف؛ فارغ = البند العام (0299)، والكود للعرض بضم.</summary>
    public Guid? PayrollItemId { get; set; }
    public string? PayrollItemCode { get; set; }
    public string Method { get; set; } = PayrollCommissionMethods.Revenue;
    public string QuantityBasis { get; set; } = PayrollCommissionQuantityBases.Quantity;
    public decimal ProfitPercent { get; set; } = 100m;
    public decimal EmployeePercent { get; set; }
    public decimal UnitValue { get; set; }
    /// <summary>حد أقصى اختياري كنسبة من إيراد العملية؛ فارغ = بلا حد (0298).</summary>
    public decimal? MaxPercentOfRevenue { get; set; }
    public bool IsExcluded { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// استثناء موظف على صنف (0287): نسبة و/أو قيمة وحدة خاصة تتغلب على العامة؛
/// الحقل الفارغ يقع على القيمة العامة في القاعدة.
/// </summary>
public sealed class PayrollCommissionEmployeeException
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeNameAr { get; set; } = "";
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemNameAr { get; set; } = "";
    public decimal? EmployeePercent { get; set; }
    public decimal? UnitValue { get; set; }
    /// <summary>حد أقصى خاص كنسبة من الإيراد يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0298).</summary>
    public decimal? MaxPercentOfRevenue { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>سطر تنفيذ مرشح للعمولة كما يقرأه المحرك من التنفيذ الفعلي المرحَّل.</summary>
public sealed class PayrollCommissionCandidate
{
    public Guid ExecutionLineId { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemNameAr { get; set; } = "";
    /// <summary>تصنيف الصنف وقت القراءة — نطاق قاعدة التصنيف (0290).</summary>
    public Guid? CategoryId { get; set; }
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    public Guid BranchId { get; set; }
    public DateOnly ExecutionDate { get; set; }
    public decimal Quantity { get; set; }
    public decimal MeterUnits { get; set; }
    public decimal Revenue { get; set; }
    public decimal BookingRemaining { get; set; }
    /// <summary>حالة صف الدفتر القائم إن وُجد (استبعاد يدوي يبقى مستبعداً).</summary>
    public string? ExistingStatus { get; set; }
    public string? ExistingNotes { get; set; }
}

/// <summary>صف دفتر العمولة بلقطة حسابه وحالته (0287) — للعرض في قوائم المتابعة.</summary>
public sealed class PayrollCommissionEntry
{
    public Guid Id { get; set; }
    public Guid ExecutionLineId { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeNameAr { get; set; } = "";
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemNameAr { get; set; } = "";
    public Guid? CategoryId { get; set; }
    public string? CategoryNameAr { get; set; }
    public Guid BookingId { get; set; }
    public string? BookingNo { get; set; }
    public Guid BranchId { get; set; }
    public DateOnly ExecutionDate { get; set; }
    public decimal Quantity { get; set; }
    public decimal Revenue { get; set; }
    public string? Method { get; set; }
    public decimal? ProfitPercent { get; set; }
    public decimal? EmployeePercent { get; set; }
    public decimal? UnitValue { get; set; }
    /// <summary>لقطة نسبة الحد الأقصى من الإيراد والحد المحسوب وقبل الحد (0298).</summary>
    public decimal? MaxPercentOfRevenue { get; set; }
    public decimal? MaxAmount { get; set; }
    public decimal? UncappedAmount { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = PayrollCommissionEntryStatuses.HeldUnlisted;
    public Guid? PayrollRunId { get; set; }
    /// <summary>نطاق القاعدة التي حسمت السطر: item أو category (0290).</summary>
    public string? RuleScope { get; set; }
    public Guid? RuleId { get; set; }
    /// <summary>manual = استبعاد يدوي من الشاشة، rule = استبعاد بقاعدة الصنف.</summary>
    public string? Notes { get; set; }
    public Guid? PayrollItemId { get; set; }
}

/// <summary>نوع صرف موظف بحساب مصروف؛ IsSessionFee يميّز أجر الجلسة (0287).</summary>
public sealed class PayrollEmployeeExpenseType
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? NameEn { get; set; }
    public Guid AccountId { get; set; }
    public string AccountName { get; set; } = "";
    public bool IsSessionFee { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>صرف مصروف موظف (أجر جلسة وغيره) — قيد مصروف/خزينة بلا خصم مرتب.</summary>
public sealed class PayrollEmployeeExpense
{
    public Guid Id { get; set; }
    public Guid BranchId { get; set; }
    public string? DocNo { get; set; }
    public DateOnly DocDate { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeNameAr { get; set; } = "";
    public Guid ExpenseTypeId { get; set; }
    public string ExpenseTypeNameAr { get; set; } = "";
    public bool IsSessionFee { get; set; }
    public Guid TreasuryId { get; set; }
    public string TreasuryNameAr { get; set; } = "";
    public Guid? TreasuryMethodId { get; set; }
    public decimal? SessionsCount { get; set; }
    public decimal? UnitAmount { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "posted";
    public Guid? JournalEntryId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>مدخل صرف مصروف موظف من شاشة السلف والجزاءات.</summary>
public sealed class PayrollEmployeeExpenseInput
{
    public Guid BranchId { get; set; }
    public DateOnly DocDate { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid ExpenseTypeId { get; set; }
    public Guid TreasuryId { get; set; }
    public Guid? TreasuryMethodId { get; set; }
    public decimal? SessionsCount { get; set; }
    public decimal? UnitAmount { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}

/// <summary>
/// حساب العمولة النقي (0287): بالكمية = الكمية (أو وحدات العدّاد) × قيمة
/// الوحدة الفعالة؛ بنسبة الإيراد = الإيراد × نسبة ربح الصنف٪ × نسبة
/// الموظف٪؛ وكلاهما مجموع الجزأين. الاستثناء الخاص بالموظف على الصنف
/// يتغلب على النسبة/قيمة الوحدة العامة، والحقل الفارغ فيه يقع على العام.
/// الإشارات محفوظة: سطر عكس التنفيذ بكمية/إيراد سالبين يخصم عمولته.
/// </summary>
public static class PayrollCommissionMath
{
    public sealed record EffectiveRates(decimal EmployeePercent, decimal UnitValue);

    public static EffectiveRates ResolveRates(PayrollCommissionItemRule rule,
        PayrollCommissionEmployeeException? exception) => new(
        exception is { IsActive: true, EmployeePercent: { } percent }
            ? percent : rule.EmployeePercent,
        exception is { IsActive: true, UnitValue: { } unitValue }
            ? unitValue : rule.UnitValue);

    public static decimal QuantityOf(PayrollCommissionItemRule rule,
        PayrollCommissionCandidate candidate) =>
        string.Equals(rule.QuantityBasis, PayrollCommissionQuantityBases.MeterUnits,
            StringComparison.OrdinalIgnoreCase)
            ? candidate.MeterUnits : candidate.Quantity;

    public static decimal Compute(PayrollCommissionItemRule rule,
        PayrollCommissionEmployeeException? exception,
        PayrollCommissionCandidate candidate)
    {
        var rates = ResolveRates(rule, exception);
        var amount = 0m;
        if (rule.Method is PayrollCommissionMethods.Quantity or PayrollCommissionMethods.Both)
            amount += QuantityOf(rule, candidate) * rates.UnitValue;
        if (rule.Method is PayrollCommissionMethods.Revenue or PayrollCommissionMethods.Both)
            amount += candidate.Revenue * rule.ProfitPercent / 100m
                      * rates.EmployeePercent / 100m;
        return ApplyCap(decimal.Round(amount, 2), candidate.Revenue,
            ResolveMaxPercentOfRevenue(rule, exception));
    }

    /// <summary>
    /// نسبة الحد الأقصى الفعالة من الإيراد (0298): استثناء الموظف إن وُجد،
    /// وإلا القاعدة العامة، وغيابهما يعني بلا حد أقصى افتراضياً.
    /// </summary>
    public static decimal? ResolveMaxPercentOfRevenue(PayrollCommissionItemRule rule,
        PayrollCommissionEmployeeException? exception) =>
        exception is { IsActive: true, MaxPercentOfRevenue: { } max } ? max
        : rule.MaxPercentOfRevenue;

    /// <summary>الحد المحسوب: النسبة المئوية من قيمة إيراد العملية نفسها.</summary>
    public static decimal? CapAmount(decimal revenue, decimal? maxPercentOfRevenue) =>
        maxPercentOfRevenue is { } percent
            ? decimal.Round(Math.Abs(revenue) * percent / 100m, 2) : null;

    /// <summary>إيقاف العمولة عند نسبتها من الإيراد مع حفظ إشارة سطر العكس.</summary>
    public static decimal ApplyCap(decimal amount, decimal revenue,
        decimal? maxPercentOfRevenue) =>
        CapAmount(revenue, maxPercentOfRevenue) is { } cap
        && Math.Abs(amount) > cap
            ? Math.Sign(amount) * cap : amount;

    /// <summary>اكتمال تحصيل الحجز: المتبقي (إجمالي − مقدمة − دفعات − مسوّى) ضمن السماح.</summary>
    public static bool IsCollected(decimal bookingRemaining, decimal tolerance) =>
        bookingRemaining <= Math.Max(0m, tolerance);
}
