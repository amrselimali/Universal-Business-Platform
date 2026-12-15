using System.Text.Json;

namespace Ubp.Core.Models;

/// <summary>أكواد بنود النظام: تُحسب تلقائياً (حضور/سلف/جزاءات) ولا تحمل خلية يدوية ولا سياسة يدوية.</summary>
public static class PayrollSystemItemCodes
{
    public const string Overtime = "OVERTIME";
    public const string AbsenceDeduction = "ABSENCE_DEDUCTION";
    /// <summary>بند خصم التأخير المفصول عن الغياب (0295) — يغذّيه متغير LATE_DEDUCTION.</summary>
    public const string LateDeduction = "LATE_DEDUCTION";
    public const string LoanDeduction = "LOAN_DEDUCTION";
    public const string PenaltyDeduction = "PENALTY_DEDUCTION";
    /// <summary>بند خصم جلسات الموظفين (0301) — جلسات مرحّلة غير مسوّاة تُخصم تلقائياً.</summary>
    public const string EmployeeSessionDeduction = "EMPLOYEE_SESSION_DEDUCTION";

    public static IReadOnlyList<string> All { get; } =
        new[] { Overtime, AbsenceDeduction, LateDeduction, LoanDeduction, PenaltyDeduction,
            EmployeeSessionDeduction };

    public static bool IsSystemItem(string? code) => code is not null &&
        All.Contains(code, StringComparer.OrdinalIgnoreCase);
}

/// <summary>تفعيل بند مرتب لموظف + قيمة الخلية اليدوية (المبلغ الشهري) — 0270.</summary>
public sealed class PayrollEmployeeItem
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid PayrollItemId { get; set; }
    /// <summary>كود البند للعرض — يُملأ بضم payroll_items (ليس عموداً).</summary>
    public string ItemCode { get; set; } = "";
    /// <summary>اسم البند للعرض — يُملأ بضم payroll_items (ليس عموداً).</summary>
    public string ItemNameAr { get; set; } = "";
    public bool IsActive { get; set; }
    /// <summary>قيمة الخلية اليدوية (المبلغ الشهري للبند) — 0 افتراضياً.</summary>
    public decimal Amount { get; set; }
    public int Version { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>طرق حساب سياسة بند المرتب — 0270.</summary>
public static class PayrollItemPolicyMethods
{
    public const string Fixed = "fixed";
    public const string Percentage = "percentage";
    public const string Formula = "formula";
    public const string Overtime = "overtime";
    public const string Absence = "absence";
    public static IReadOnlyList<string> All { get; } =
        new[] { Fixed, Percentage, Formula, Overtime, Absence };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>أسس طريقة النسبة المئوية: إجمالي العقد أو الراتب التأميني فقط —
/// أساس «بند آخر» يُنفَّذ بطريقة المعادلة (المحرك يدعم أكواد البنود كمتغيرات).
/// GROSS قيمة قديمة محفوظة فقط (لا تعرضها الشاشة) وتطابق CONTRACT_GROSS
/// حسابياً: كلاهما مجموع البنود الثابتة المفعّلة المنسَّب — تسمية الشاشة
/// «إجمالي العقد (مجموع البنود الثابتة)» هي الوصف الدقيق لهما معاً.</summary>
public static class PayrollItemPolicyBases
{
    public const string ContractGross = "CONTRACT_GROSS";
    public const string Gross = "GROSS";
    public const string Insurable = "INSURABLE";
    public static IReadOnlyList<string> All { get; } =
        new[] { ContractGross, Gross, Insurable };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>سياسة حساب بند مرتب في نافذة سريان — 0270.</summary>
public sealed class PayrollItemPolicy
{
    public Guid Id { get; set; }
    public Guid PayrollItemId { get; set; }
    /// <summary>كود البند للعرض — يُملأ بضم payroll_items (ليس عموداً).</summary>
    public string ItemCode { get; set; } = "";
    /// <summary>اسم البند للعرض — يُملأ بضم payroll_items (ليس عموداً).</summary>
    public string ItemNameAr { get; set; } = "";
    public string Method { get; set; } = PayrollItemPolicyMethods.Fixed;
    /// <summary>بارامترات الطريقة JSON: percentage ← {"percent": n, "base": "..."}،
    /// وovertime/absence ← حقول قاعدة الحضور، وباقي الطرق {}.</summary>
    public string Parameters { get; set; } = "{}";
    public string? FormulaCode { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>قاعدة الغياب لليوم بلا صف حضور (0271) — تخص طريقة absence فقط؛ false افتراضياً.</summary>
    public bool MissingDayAsAbsence { get; set; }
    /// <summary>القاعدة تطبق فقط على الخاضعين لإدارة الوقت (0271).</summary>
    public bool OnlyTimeManaged { get; set; }
    /// <summary>عطلات نهاية الأسبوع لا تُحسب غياباً (0271).</summary>
    public bool ExcludeWeekends { get; set; }
    /// <summary>أيام الإجازات المعتمدة لا تُحسب غياباً (0271).</summary>
    public bool ExcludeApprovedLeaves { get; set; }
    public int Version { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>بارامترات سياسة بند المرتب بعد تحليل JSON — قيم null تعني «غير مضبوطة» (يُؤخذ الافتراضي العام).</summary>
public sealed class PayrollItemPolicyParams
{
    public decimal? Percent { get; init; }
    public string? Base { get; init; }
    public decimal? OvertimeMultiplier { get; init; }
    public decimal? HoursPerDay { get; init; }
    public string? ProrationMethod { get; init; }
    public string? WeekendDays { get; init; }
    public bool? AbsenceEnabled { get; init; }
    public string? AbsenceBasis { get; init; }

    public static PayrollItemPolicyParams Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new PayrollItemPolicyParams();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new PayrollItemPolicyParams();
            return new PayrollItemPolicyParams
            {
                Percent = Number(root, "percent"),
                Base = Text(root, "base"),
                OvertimeMultiplier = Number(root, "overtime_multiplier"),
                HoursPerDay = Number(root, "hours_per_day"),
                ProrationMethod = Text(root, "proration_method"),
                WeekendDays = Text(root, "weekend_days"),
                AbsenceEnabled = Bool(root, "absence_enabled"),
                AbsenceBasis = Text(root, "absence_basis")
            };
        }
        catch (JsonException)
        {
            return new PayrollItemPolicyParams();
        }
    }

    public static string ToJson(decimal? percent, string? @base) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["percent"] = percent, ["base"] = @base
        });

    public static string ToJson(PayrollAttendanceSettings settings, bool includeAbsence)
    {
        var values = new Dictionary<string, object?>
        {
            // خانة «ساعات يوم العمل» الفاضية تُحفظ null لا 8: الصفر يعني «غير
            // مضبوطة» فيبقى الحساب على ساعات وردية الموظف (PayrollShiftModels:159-164).
            ["hours_per_day"] = settings.HoursPerDay > 0 ? settings.HoursPerDay : (decimal?)null,
            ["proration_method"] = settings.ProrationMethod,
            ["weekend_days"] = settings.WeekendDays,
            ["overtime_multiplier"] = settings.OvertimeMultiplier
        };
        if (includeAbsence)
        {
            values["absence_enabled"] = settings.AbsenceDeductionEnabled;
            values["absence_basis"] = settings.AbsenceBasis;
        }
        return JsonSerializer.Serialize(values);
    }

    private static decimal? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDecimal(out var number) ? number : null;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool? Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean() : null;
}
