using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>أساس المرتب اليدوي لموظف في دورة: البنود المفعّلة + خلايا القيم المنسَّبة + إجمالي العقد الجديد.</summary>
public sealed record PayrollManualBasis(
    IReadOnlyList<PayrollItem> ActivatedItems,
    IReadOnlyDictionary<string, decimal> CellInputs,
    decimal ContractGross,
    decimal InsurableFixed);

/// <summary>
/// حلّ البنود اليدوية وسياساتها (0270) — منطق نقي مشترك بين التشغيل والمحاكاة.
/// ترتيب الحساب الموثق:
/// 1) البنود الثابتة (fixed) من خلايا الموظف أولاً — كل خلية مبلغ شهري يُنسَّب
///    بعامل التنسيب نفسه (Round لقروشين لكل خلية)؛
/// 2) إجمالي العقد = مجموع البنود الثابتة المفعّلة (استحقاق + مؤثر في الصافي +
///    غير متحمَّل من الشركة)، والتأميني = مجموع الخاضعة للتأمين منها؛
/// 3) بنود النسبة/المعادلات من هذا الأساس (النسبة تُحسب في المنسّق، والمعادلة
///    بترتيب التقييم الطوبولوجي القائم)؛
/// 4) الإضافي/الغياب من الأجر الساعي المشتق من الأساس (قاعدة الحضور المدمجة)؛
/// 5) بنود النظام (السلف/الجزاءات) بسلوكها الحالي من المدخلات.
/// بنود غير مفعّلة تُستبعد كلياً؛ وبند بلا سياسة يُعامل ثابتاً؛ وبلا إصدار مخزّن
/// يُصنع إصدار يدوي في الذاكرة (بلا كتابة) فلا يحتاج البند اليدوي إصداراً.
/// </summary>
public static partial class PayrollManualItems
{
    /// <summary>السياسة الفعالة لبند في تاريخ: مفعّلة وسارية، وأحدث سريان يفوز.</summary>
    public static PayrollItemPolicy? EffectivePolicy(IReadOnlyList<PayrollItemPolicy> policies,
        Guid itemId, DateOnly asOf) =>
        policies
            .Where(p => p.PayrollItemId == itemId && p.IsActive &&
                        p.EffectiveFrom <= asOf &&
                        (p.EffectiveTo is null || p.EffectiveTo >= asOf))
            .OrderByDescending(p => p.EffectiveFrom)
            .FirstOrDefault();

    /// <summary>الإصدار المخزّن الفعال لبند في تاريخ (أحدث سريان)، أو null.</summary>
    public static PayrollItemVersion? EffectiveDbVersion(
        IReadOnlyList<PayrollItemVersion> versions, Guid itemId, DateOnly asOf) =>
        versions
            .Where(v => v.PayrollItemId == itemId && v.EffectiveFrom <= asOf &&
                        (v.EffectiveTo is null || v.EffectiveTo >= asOf))
            .OrderByDescending(v => v.EffectiveFrom)
            .FirstOrDefault();

    /// <summary>
    /// قاعدة الحضور الفعالة: العامة أساساً، وتغلب عليها سياستا الإضافي وخصم الغياب
    /// (حقولهما المضبوطة فقط)؛ الغياب يُطبَّق بعد الإضافي فيغلبه في الحقول المشتركة
    /// (ساعات اليوم/التنسيب/العطلة). بلا سياسة يبقى السلوك العام كما قبل تماماً.
    /// </summary>
    public static PayrollAttendanceSettings ResolveAttendanceSettings(
        PayrollAttendanceSettings global, IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollItemPolicy> policies, DateOnly asOf)
    {
        var merged = new PayrollAttendanceSettings
        {
            AbsenceDeductionEnabled = global.AbsenceDeductionEnabled,
            AbsenceBasis = global.AbsenceBasis,
            HoursPerDay = global.HoursPerDay,
            OvertimeMultiplier = global.OvertimeMultiplier,
            ProrationMethod = global.ProrationMethod,
            WeekendDays = global.WeekendDays,
            // حقول المرحلة 1 (0286) من سياسة الوردية كما هي — سياسات البنود لا تغلبها.
            DayDeductionBasis = global.DayDeductionBasis,
            DayDeductionDivisor = global.DayDeductionDivisor,
            IncompletePunchEnabled = global.IncompletePunchEnabled,
            IncompleteThresholdTime = global.IncompleteThresholdTime,
            ApplyRulesInCycle = global.ApplyRulesInCycle,
            LatenessByArrivalEnabled = global.LatenessByArrivalEnabled,
            OvertimeTier2ThresholdHours = global.OvertimeTier2ThresholdHours,
            OvertimeTier2Multiplier = global.OvertimeTier2Multiplier,
            RestDayAllowance = global.RestDayAllowance,
            NoAttendanceAlertMode = global.NoAttendanceAlertMode,
            PaidLeaveClearsAbsence = global.PaidLeaveClearsAbsence
        };
        var byCode = items.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        if (byCode.TryGetValue(PayrollSystemItemCodes.Overtime, out var overtime) &&
            EffectivePolicy(policies, overtime.Id, asOf) is { } overtimePolicy &&
            string.Equals(overtimePolicy.Method, PayrollItemPolicyMethods.Overtime,
                StringComparison.OrdinalIgnoreCase))
        {
            var p = PayrollItemPolicyParams.Parse(overtimePolicy.Parameters);
            if (p.OvertimeMultiplier is { } multiplier) merged.OvertimeMultiplier = multiplier;
            if (p.HoursPerDay is { } hours && hours > 0) merged.HoursPerDay = hours;
            if (!string.IsNullOrWhiteSpace(p.ProrationMethod)) merged.ProrationMethod = p.ProrationMethod;
            if (!string.IsNullOrWhiteSpace(p.WeekendDays)) merged.WeekendDays = p.WeekendDays;
        }
        if (byCode.TryGetValue(PayrollSystemItemCodes.AbsenceDeduction, out var absence) &&
            EffectivePolicy(policies, absence.Id, asOf) is { } absencePolicy &&
            string.Equals(absencePolicy.Method, PayrollItemPolicyMethods.Absence,
                StringComparison.OrdinalIgnoreCase))
        {
            var p = PayrollItemPolicyParams.Parse(absencePolicy.Parameters);
            if (p.AbsenceEnabled is { } enabled) merged.AbsenceDeductionEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(p.AbsenceBasis)) merged.AbsenceBasis = p.AbsenceBasis;
            if (p.HoursPerDay is { } hours && hours > 0) merged.HoursPerDay = hours;
            if (!string.IsNullOrWhiteSpace(p.ProrationMethod)) merged.ProrationMethod = p.ProrationMethod;
            if (!string.IsNullOrWhiteSpace(p.WeekendDays)) merged.WeekendDays = p.WeekendDays;
        }
        return merged;
    }

    /// <summary>
    /// قاعدة الغياب لليوم بلا صف حضور (0271) — كل مفاتيحها يدوية من سياسة بند
    /// خصم الغياب، وكلها false افتراضياً (بلا سياسة غياب أو بلا تفعيل يبقى
    /// السلوك كما قبل: اليوم بلا صف لا يُعامل غياباً).
    /// </summary>
    public sealed record MissingAbsenceRule(bool Enabled, bool OnlyTimeManaged,
        bool ExcludeWeekends, bool ExcludeApprovedLeaves);

    /// <summary>قاعدة الغياب الفعالة: من سياسة بند خصم الغياب السارية (طريقة absence)؛ وبلاها كلها false.</summary>
    public static MissingAbsenceRule ResolveMissingAbsenceRule(IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollItemPolicy> policies, DateOnly asOf)
    {
        var byCode = items.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        if (byCode.TryGetValue(PayrollSystemItemCodes.AbsenceDeduction, out var absence) &&
            EffectivePolicy(policies, absence.Id, asOf) is { } policy &&
            string.Equals(policy.Method, PayrollItemPolicyMethods.Absence,
                StringComparison.OrdinalIgnoreCase))
        {
            return new MissingAbsenceRule(policy.MissingDayAsAbsence, policy.OnlyTimeManaged,
                policy.ExcludeWeekends, policy.ExcludeApprovedLeaves);
        }
        return new MissingAbsenceRule(false, false, false, false);
    }

    /// <summary>
    /// ساعات الغياب لأيام بلا صف يومية (0271): الأيام داخل نافذة المتغيرات
    /// المقصوصة بالتعيين/انتهاء الخدمة (حدود التنسيب نفسها) بلا صف يومية،
    /// مطروحاً منها العطلات والإجازات المعتمدة حسب مفاتيح القاعدة؛ كل يوم
    /// مفقود = ساعات يوم العمل من قاعدة الحضور الفعالة. بلا تفعيل أو بلا
    /// استيفاء الشروط (خاضع لإدارة الوقت) ترجع صفراً — بلا أي تغيير.
    /// </summary>
    public static decimal ComputeMissingAbsenceHours(
        DateOnly windowFrom, DateOnly windowTo,
        DateOnly? hireDate, DateOnly? serviceEndDate,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        IReadOnlyCollection<DateOnly> approvedLeaveDates,
        PayrollAttendanceSettings effectiveAttendance,
        bool timeManaged,
        MissingAbsenceRule rule,
        IReadOnlyCollection<DateOnly>? alwaysExcludeDates = null)
    {
        if (!rule.Enabled) return 0m;
        if (rule.OnlyTimeManaged && !timeManaged) return 0m;
        var start = hireDate is { } hire && hire > windowFrom ? hire : windowFrom;
        var end = serviceEndDate is { } serviceEnd && serviceEnd < windowTo ? serviceEnd : windowTo;
        if (start > end) return 0m;
        var present = attendance.Select(x => x.WorkDate).ToHashSet();
        var weekend = PayrollProration.ParseWeekendDays(effectiveAttendance.WeekendDays)
            ?? new HashSet<DayOfWeek> { DayOfWeek.Friday, DayOfWeek.Saturday };
        var missingDays = 0;
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            if (present.Contains(day)) continue;
            if (rule.ExcludeWeekends && weekend.Contains(day.DayOfWeek)) continue;
            if (rule.ExcludeApprovedLeaves && approvedLeaveDates.Contains(day)) continue;
            // أيام إجازة غير مدفوعة تُخصم بمسارها الخاص — لا تُحسب غياباً مفقوداً أيضاً.
            if (alwaysExcludeDates is not null && alwaysExcludeDates.Contains(day)) continue;
            missingDays++;
        }
        // عدّاد أيام الراحة (0286): أول N يوم مفقود في الفترة أيام راحة لا تُحسب
        // غياباً — 0 افتراضياً فلا يتغير شيء حتى يُضبط من سياسة الوردية.
        missingDays = Math.Max(0, missingDays - Math.Max(0, effectiveAttendance.RestDayAllowance));
        return missingDays * effectiveAttendance.HoursPerDay;
    }

    /// <summary>
    /// ساعات خصم الإجازة المعتمدة غير المدفوعة (0284) داخل نافذة المتغيرات،
    /// بنفس أساس خصم الغياب (ساعات يوم العمل). بلا خصم مضاعف: يوم له يومية
    /// بساعات غياب محسوبة أصلاً لا يُضاف، واليوم لا يُحسب مرتين بين إجازتين،
    /// ولا يتجاوز مجموع أيام الإجازة المسجلة.
    /// </summary>
    public static decimal ComputeUnpaidLeaveHours(
        DateOnly windowFrom, DateOnly windowTo,
        IReadOnlyList<PayrollLeaveRequest> leaves,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        decimal hoursPerDay)
    {
        var alreadyAbsent = attendance.Where(x => x.AbsenceHours > 0)
            .Select(x => x.WorkDate).ToHashSet();
        var counted = new HashSet<DateOnly>();
        var days = 0m;
        foreach (var leave in leaves.Where(l => !l.IsPaid &&
                     string.Equals(l.Status, "approved", StringComparison.OrdinalIgnoreCase)))
        {
            var start = leave.FromDate > windowFrom ? leave.FromDate : windowFrom;
            var end = leave.ToDate < windowTo ? leave.ToDate : windowTo;
            var leaveDays = 0m;
            for (var day = start; day <= end && leaveDays < leave.Days; day = day.AddDays(1))
            {
                if (alreadyAbsent.Contains(day) || !counted.Add(day)) continue;
                leaveDays += 1m;
            }
            days += leaveDays;
        }
        return days * hoursPerDay;
    }

    /// <summary>
    /// الإصدار الفعال لبند: السياسة تغلب على الإصدار المخزّن، والمخزّن يغلب اليدوي
    /// الافتراضي. طريقة overtime تعيد استخدام إصدار الصيغة المخزّن (OVERTIME_F)
    /// أو تصنعه إن وُجدت المعادلة، وإلا يدوي (قيمته من مدخل OVERTIME).
    /// </summary>
    public static PayrollItemVersion ResolveVersion(PayrollItem item,
        PayrollItemVersion? dbVersion, PayrollItemPolicy? policy,
        IReadOnlyList<PayrollFormula> formulas)
    {
        if (policy is not null)
        {
            var from = policy.EffectiveFrom;
            return policy.Method switch
            {
                PayrollItemPolicyMethods.Percentage => new PayrollItemVersion
                {
                    Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = from,
                    CalculationType = "percentage",
                    Percentage = PayrollItemPolicyParams.Parse(policy.Parameters).Percent,
                    PercentageBase = PayrollItemPolicyParams.Parse(policy.Parameters).Base,
                    RoundingMode = "none", IsApproved = true
                },
                PayrollItemPolicyMethods.Formula => new PayrollItemVersion
                {
                    Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = from,
                    CalculationType = "formula", FormulaCode = policy.FormulaCode,
                    RoundingMode = "none", IsApproved = true
                },
                PayrollItemPolicyMethods.Overtime => dbVersion is
                    {
                        CalculationType: var type
                    } && string.Equals(type, "formula", StringComparison.OrdinalIgnoreCase)
                    ? dbVersion
                    : formulas.Any(f => string.Equals(f.Code, "OVERTIME_F",
                        StringComparison.OrdinalIgnoreCase))
                        ? new PayrollItemVersion
                        {
                            Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = from,
                            CalculationType = "formula", FormulaCode = "OVERTIME_F",
                            RoundingMode = "none", IsApproved = true
                        }
                        : ManualVersion(item, from),
                PayrollItemPolicyMethods.Absence => ManualVersion(item, from),
                _ => ManualVersion(item, from)
            };
        }
        return dbVersion ?? ManualVersion(item, DateOnly.MinValue);
    }

    private static PayrollItemVersion ManualVersion(PayrollItem item, DateOnly from) =>
        new()
        {
            Id = Guid.NewGuid(), PayrollItemId = item.Id, EffectiveFrom = from,
            CalculationType = "manual", RoundingMode = "none", IsApproved = true
        };

    /// <summary>
    /// أساس موظف: البنود النظامية مفعّلة دائماً، وغيرها بمقدار صف بنود الموظف؛
    /// الخلايا الثابتة فقط تدخل الأساس (النسبة/المعادلات تُحسب منه لاحقاً).
    /// </summary>
    public static PayrollManualBasis ComputeBasis(IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems,
        IReadOnlyList<PayrollItemPolicy> policies, DateOnly asOf, decimal prorationFactor,
        Guid? excludeCellItemId = null) =>
        ComputeBasis(items, employeeItems, policies, asOf, prorationFactor,
            excludeCellItemId is { } only ? new HashSet<Guid> { only } : null);

    /// <summary>نفس الأساس مع استبعاد خلايا مجموعة بنود عمولة (عام + مستهدفة).</summary>
    public static PayrollManualBasis ComputeBasis(IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollEmployeeItem> employeeItems,
        IReadOnlyList<PayrollItemPolicy> policies, DateOnly asOf, decimal prorationFactor,
        IReadOnlySet<Guid>? excludeCellItemIds)
    {
        var activeRows = employeeItems
            .Where(r => r.IsActive)
            .ToDictionary(r => r.PayrollItemId);
        var activated = new List<PayrollItem>();
        var cells = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var gross = 0m;
        var insurable = 0m;
        foreach (var item in items)
        {
            var isSystem = PayrollSystemItemCodes.IsSystemItem(item.Code);
            if (!isSystem && !activeRows.ContainsKey(item.Id)) continue;
            activated.Add(item);
            if (isSystem) continue;
            // بند عمولة المحرك (0287) عند تفعيله: قيمته من المحرك لا من
            // الخلية، فلا تدخل خليته أساس العقد ولا تُضاف فوق مبلغ المحرك.
            if (excludeCellItemIds is not null && excludeCellItemIds.Contains(item.Id)) continue;
            var policy = EffectivePolicy(policies, item.Id, asOf);
            var method = policy?.Method ?? PayrollItemPolicyMethods.Fixed;
            if (!string.Equals(method, PayrollItemPolicyMethods.Fixed,
                    StringComparison.OrdinalIgnoreCase)) continue;
            var prorated = decimal.Round(activeRows[item.Id].Amount * prorationFactor, 2);
            cells[item.Code] = prorated;
            if (!string.Equals(item.CategoryCode, "earning", StringComparison.OrdinalIgnoreCase)
                || !item.AffectsNetSalary || item.EmployerBorne) continue;
            gross += prorated;
            if (item.IsInsurable) insurable += prorated;
        }
        return new PayrollManualBasis(activated, cells, gross, insurable);
    }
}
