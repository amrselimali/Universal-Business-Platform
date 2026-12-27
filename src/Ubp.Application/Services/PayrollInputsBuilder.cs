using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>نتيجة بناء مدخلات البنود: قاموس المتغيرات + مجموع تسويات كل بند
/// (بإشارتها) + مبالغ التسويات غير الخاضعة للضريبة/التأمين لكل بند.</summary>
public sealed record PayrollCalculationInputs(
    Dictionary<string, decimal> Values,
    IReadOnlyDictionary<string, decimal> NonTaxableAdjustments,
    IReadOnlyDictionary<string, decimal> NonInsurableAdjustments,
    IReadOnlyDictionary<string, decimal> ItemAdjustments);

/// <summary>
/// بناء مدخلات البنود — مسار واحد مشترك بين التشغيل والمحاكاة حتى لا يختلفا.
/// الأساس (BASE/GROSS/CONTRACT_GROSS) هو الراتب المنسَّب دائماً (أيام تقويمية)،
/// وقسط السلفة والجزاء كمبالغ مستحقة (الإصلاح 1)، وخصم الغياب والإضافي بالقاعدة
/// الموثقة في <see cref="PayrollAttendanceSettings"/>.
/// </summary>
public static class PayrollInputsBuilder
{
    public const string OvertimeItemCode = "OVERTIME";
    public const string AbsenceDeductionItemCode = "ABSENCE_DEDUCTION";
    /// <summary>بند خصم التأخير المفصول عن الغياب (0295).</summary>
    public const string LateDeductionItemCode = "LATE_DEDUCTION";

    /// <summary>
    /// مدخلات البنود: الأساس المنسَّب + الحضور + التسويات (مرتبطة بالبند إن وُجد)
    /// + قسط السلفة + الجزاء + خصم الغياب + الإضافي.
    /// قاعدة الغياب/الإضافي (أيام تقويمية):
    /// الأجر اليومي = راتب الأساس المنسَّب ÷ أيام الفترة؛ الأجر الساعي = اليومي ÷ ساعات يوم العمل؛
    /// خصم الغياب = ساعات الغياب × الأجر الساعي مقفولاً بالراتب الإجمالي المنسَّب،
    /// ومبلغ الإضافي = ساعات الإضافي × الأجر الساعي × معامل الإضافي.
    /// قيمة يدوية مدخلة لبند الإضافي (تسوية مرتبطة بالبند) تغلب على المحسوب.
    /// (0275) أفعال الوردية — حضور العطلة إضافي، ومعامل العطلة، ومفتاحا «لا إضافي»/«لا خصم
    /// تأخيرات» — تُطبَّق في <see cref="PayrollShiftService"/> الذي يكتب **لقطة** ساعات
    /// العطلة ومعاملها على صف اليومية؛ وهنا تُسعَّر تلك الساعات بمعاملها المسجَّل، وتُقرأ
    /// ساعات اليوم كما هي (الساعات المصفَّرة لا تُخصم ولا تُدفع).
    /// قاعدة الغياب بلا سجل (موثقة — فخ 5): التقييم يدور على صفوف
    /// attendance_daily فقط؛ يوم بلا صف يومية وبلا إجازة معتمدة لا يُعامل
    /// غياباً (قد يعني غير مجدول أو بلا بيانات، وخصمه ظلم)، ويوم إجازة
    /// معتمدة بلا أثر مالي تلقائي: leave_requests بلا علامة مدفوع/غير مدفوع
    /// ولا جدول أنواع إجازات أصلاً (leave_type_code نص حر)، فلا يمكن تمييز
    /// إجازة مدفوعة عن غير مدفوعة. الحل الصحيح مستقبلاً: علامة مدفوع/غير
    /// مدفوع على نوع الإجازة. والمسار الصحيح اليوم لتسجيل الغياب هو صف
    /// يومية (إدخال يدوي أو تطبيق قواعد الوردية PayrollShiftService.ApplyAsync
    /// الذي يملأ AbsenceHours/OvertimeHours على صفوف موجودة) — واعتماد
    /// الإجازة (PayrollLeaveService.ApproveAsync) لا ينشئ صف يومية.
    /// الاستثناء (0271): إن فعّل المستخدم قاعدة «يوم بلا صف = غياب» في سياسة
    /// بند خصم الغياب، تُضاف ساعات الأيام المفقودة (محسوبة في
    /// PayrollManualItems.ComputeMissingAbsenceHours) إلى ساعات الغياب هنا —
    /// بنفس الأجر الساعي ونفس القفل بالراتب المنسَّب — وبلا تفعيل تبقى صفراً.
    /// </summary>
    public static PayrollCalculationInputs BuildInputs(
        decimal proratedGross, decimal? proratedInsurable, int periodDays,
        PayrollAttendanceSettings settings,
        IReadOnlyList<PayrollItem> items,
        IReadOnlyList<PayrollAttendanceDaily> attendance,
        IReadOnlyList<PayrollAdjustment> adjustments,
        IReadOnlyList<DueAdvanceInstallmentRow> dueAdvanceInstallments,
        IReadOnlyList<DuePenaltyRow> duePenalties,
        decimal missingAbsenceHours = 0m,
        decimal? explicitHourlyRate = null,
        bool latenessDeductionEnabled = true,
        decimal meterUnitsTotal = 0m,
        IReadOnlyList<DueEmployeeSessionRow>? dueEmployeeSessions = null,
        IReadOnlyList<RunPayrollSettlementRow>? runSettlements = null)
    {
        // التسويات اليدوية المعتمدة فقط تدخل الحساب (المرحلة 1) — المسودة
        // تبقى ظاهرة في شاشتها لكنها لا تؤثر في الدورة ولا المحاكاة.
        // (0303) المعتمدة، ومعها المحسوبة في الدورة نفسها عند إعادة حسابها.
        adjustments = adjustments
            .Where(x => PayrollAdjustmentStatuses.IsUsable(x.Status)).ToList();
        var days = Math.Max(1, periodDays);
        var basis = PayrollAttendanceBases.Normalize(settings.AbsenceBasis);
        var basisSalary = string.Equals(basis, PayrollAttendanceBases.Insurable, StringComparison.OrdinalIgnoreCase)
            && proratedInsurable is { } insurable
                ? insurable
                : proratedGross;
        // ساعات يوم العمل إلزامية: بلا قيمة محفوظة يفشل الحساب بصوت عالٍ يسمّي
        // الإعداد الناقص، ولا يُستعمل 8 افتراضياً أبداً (الـ 8 قيمة أولية للحقل
        // في شاشة الحضور فقط، لا بديل حسابي).
        if (settings.HoursPerDay <= 0)
            throw new InvalidOperationException(
                "ساعات يوم العمل غير مضبوطة في قاعدة خصم الغياب والإضافي (إعدادات الحضور) — أدخل قيمة أكبر من صفر قبل الحساب.");
        var hoursPerDay = settings.HoursPerDay;
        // أساس خصم اليوم (0286): أيام الفترة الفعلية (القائم) أو مقسوم ثابت
        // يحدده المستخدم من سياسة الوردية (مثال 30) — يغيّر الأجر اليومي/الساعي
        // المشتق فقط، ولا يمسّ التنسيب ولا أي آلية أخرى.
        var divisorDays = PayrollDayDeductionBases.ResolveDivisor(
            settings.DayDeductionBasis, settings.DayDeductionDivisor, days);
        // سعر ساعة صريح في ملف الموظف (0286) يغلب الاشتقاق إن ضُبط؛ وبلاه
        // يبقى الاشتقاق القائم كما هو تماماً.
        var hourlyRate = explicitHourlyRate is > 0
            ? explicitHourlyRate.Value
            : basisSalary / divisorDays / hoursPerDay;
        var overtimeMultiplier = Math.Max(0, settings.OvertimeMultiplier);

        // خصم الغياب — يُحسب فقط عند التفعيل، ومقفول بالراتب الإجمالي المنسَّب كحد أقصى.
        // ساعات الأيام المفقودة (0271) تُضاف إلى ساعات الغياب المسجلة — نفس الحساب والقفل.
        // المفتاح العام «لا يوجد خصم تأخيرات» (0274) يلغي الخصم كلياً.
        // (0295) خصم الغياب وخصم التأخير: ساعتان منفصلتان وسقف واحد على مجموعهما كما
        // كان قبل الفصل على الرقم المدمج — فمجموع الخصمين = الرقم القديم بالقرش.
        var absenceDeduction = 0m;
        var lateDeduction = 0m;
        var totalAbsenceHours = attendance.Sum(x => x.AbsenceHours) + missingAbsenceHours;
        var totalLateHours = attendance.Sum(x => x.LateHours);
        var mergedHours = totalAbsenceHours + totalLateHours;
        if (settings.AbsenceDeductionEnabled || latenessDeductionEnabled)
        {
            var mergedAmount = Math.Min(decimal.Round(mergedHours * hourlyRate, 2),
                Math.Max(0, proratedGross));
            // توزيع المبلغ على الساعتين بنسبة ساعاتهما (والباقي للغياب) فلا يضيع قرش
            // في التقريب، وبلا ساعات تأخير يبقى الخصم كله غياباً كما قبل تماماً.
            lateDeduction = latenessDeductionEnabled && mergedHours > 0
                ? decimal.Round(mergedAmount * totalLateHours / mergedHours, 2)
                : 0m;
            absenceDeduction = settings.AbsenceDeductionEnabled
                ? mergedAmount - lateDeduction
                : 0m;
        }

        // الإضافي — قيمة يدوية مدخلة لبند الإضافي تغلب على المحسوب (لا تُكسر سلوك الإدخال اليدوي).
        // «لا يوجد إضافي» (0274) يصفّر المبلغ كلياً بما فيه المدخل يدوياً.
        var overtimeAmount = 0m;
        var overtimeHours = attendance.Sum(x => x.OvertimeHours);
        var weekendOvertimeHours = attendance.Sum(x => x.WeekendOvertimeHours);
        var weekendWeightedHours = attendance.Sum(x =>
            x.WeekendOvertimeHours * Math.Max(0, x.WeekendOvertimeMultiplier));
        var overtimeItem = items.FirstOrDefault(x =>
            string.Equals(x.Code, OvertimeItemCode, StringComparison.OrdinalIgnoreCase));
        var manualOvertime = overtimeItem is null
            ? 0m
            : adjustments.Where(x => x.PayrollItemId == overtimeItem.Id).Sum(x => x.Amount);
        // شريحة إضافي ثانية (0286): ساعات الإضافي العادية حتى الحدّ بالمعامل
        // الأول وما زاد بمعامل الشريحة الثانية — بلا حدّ/معامل مضبوطين يبقى
        // الحساب القائم كما هو. ساعات العطلة الموزونة بمعاملها المسجَّل كما قبل.
        var weightedOvertimeHours = overtimeHours * overtimeMultiplier;
        if (settings.OvertimeTier2ThresholdHours is { } tier2Threshold
            && settings.OvertimeTier2Multiplier is { } tier2Multiplier)
        {
            var firstTier = Math.Min(overtimeHours, Math.Max(0, tier2Threshold));
            var secondTier = Math.Max(0, overtimeHours - firstTier);
            weightedOvertimeHours = firstTier * overtimeMultiplier
                + secondTier * Math.Max(0, tier2Multiplier);
        }
        overtimeAmount = manualOvertime != 0m
            ? manualOvertime
            : decimal.Round(
                (weightedOvertimeHours + weekendWeightedHours) * hourlyRate, 2);

        var inputs = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["BASE"] = proratedGross,
            ["GROSS"] = proratedGross,
            ["CONTRACT_GROSS"] = proratedGross,
            ["WORKED_HOURS"] = attendance.Sum(x => x.WorkedHours),
            ["OVERTIME_HOURS"] = overtimeHours + weekendOvertimeHours,
            ["ABSENCE_HOURS"] = totalAbsenceHours,
            ["ADJUSTMENTS"] = adjustments.Where(x => x.Amount > 0).Sum(x => x.Amount),
            ["DEDUCTIONS"] = adjustments.Where(x => x.Amount < 0).Sum(x => -x.Amount),
            // قسط السلفة = مجموع أقساط السلف الحية المستحقة في شهر الدورة — الإصلاح 1.
            ["LOAN_DEDUCTION"] = dueAdvanceInstallments.Sum(x => x.DueAmount),
            // الجزاء المستحق = المتبقي كاملاً بلا خطة، أو أقساط الفترة بخطة — الإصلاح 1.
            ["PENALTY_DEDUCTION"] = duePenalties.Sum(x => x.DueAmount),
            // جلسات الموظفين المرحّلة غير المسوّاة حتى نهاية الفترة (0301).
            ["EMPLOYEE_SESSION_DEDUCTION"] =
                dueEmployeeSessions?.Sum(x => x.DueAmount) ?? 0m,
            ["ABSENCE_DEDUCTION"] = absenceDeduction,
            ["LATE_HOURS"] = totalLateHours,
            ["LATE_DEDUCTION"] = lateDeduction,
            ["OVERTIME_AMOUNT"] = overtimeAmount,
            // (0297) سعر الساعة الفعلي (الصريح في ملف الموظف أو المشتق) كمتغير
            // متاح للمعادلات — لا يغيّر أي بند لا يستخدمه.
            ["HOURLY_RATE"] = hourlyRate,
            // (0298) وحدات العدّاد المنفذة في نافذة المتغيرات — أساس عمولة البلصات.
            ["METER_UNITS_TOTAL"] = meterUnitsTotal
        };

        // مبالغ التسويات الموجبة غير الخاضعة للضريبة/التأمين لكل بند — تُخصم من وعاء سطر البند
        // في الحاسبة (PayrollAdjustment.IsTaxable/IsInsurable)؛ والسالبة خفّضت السطر والوعاء معاً أصلاً.
        var nonTaxable = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var nonInsurable = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        // مجموع تسويات كل بند بإشارتها منفصلاً: بند المعادلة/النسبة يستبدل
        // مدخله بنتيجة حسابه، فتُجمع تسويته فوق النتيجة في المنسّق من هنا
        // صراحةً — التسوية تؤثر في البند المحمّلة عليه أياً كان نوع حسابه.
        var itemAdjustments = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var adjustment in adjustments.Where(x => x.PayrollItemId is not null))
        {
            var item = items.FirstOrDefault(x => x.Id == adjustment.PayrollItemId!.Value);
            if (item is null) continue;
            inputs[item.Code] = inputs.GetValueOrDefault(item.Code) + adjustment.Amount;
            itemAdjustments[item.Code] =
                itemAdjustments.GetValueOrDefault(item.Code) + adjustment.Amount;
            if (adjustment.Amount <= 0) continue;
            if (!adjustment.IsTaxable)
                nonTaxable[item.Code] = nonTaxable.GetValueOrDefault(item.Code) + adjustment.Amount;
            if (!adjustment.IsInsurable)
                nonInsurable[item.Code] = nonInsurable.GetValueOrDefault(item.Code) + adjustment.Amount;
        }

        // تسوية يدوية «ضمن المرتب» مرتبطة بالدورة وبندها: تُجمع فوق مبلغ
        // البند كتسوية البند اليدوية تماماً (مدخلاً ومجموع تسويات)، فيدخلها
        // اليدوي بمدخله وتُجمع فوق نتيجة المعادلة/النسبة في المنسّق.
        // المتبقي المستحق من قسط/جزاء طرحها أصلاً فلا ازدواج مع خصمهما،
        // واستهلاك المحرك لا يصل هنا. بند غير مفعّل للموظف: لا تدخل —
        // وفحصها المسمّي هو الزيادة التالية.
        foreach (var settlement in runSettlements ?? Array.Empty<RunPayrollSettlementRow>())
        {
            var item = items.FirstOrDefault(x => x.Id == settlement.PayrollItemId);
            if (item is null) continue;
            inputs[item.Code] = inputs.GetValueOrDefault(item.Code) + settlement.Amount;
            itemAdjustments[item.Code] =
                itemAdjustments.GetValueOrDefault(item.Code) + settlement.Amount;
        }

        return new PayrollCalculationInputs(inputs, nonTaxable, nonInsurable, itemAdjustments);
    }
}
