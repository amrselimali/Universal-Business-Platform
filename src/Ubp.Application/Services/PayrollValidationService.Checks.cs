using System.Globalization;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تقييم فحوصات قبل الاعتماد وبوابات قبل الحساب وصياغة نتائجها (0288 +
/// 0304): كل نتيجة رسالة عربية واضحة ورسالة إنجليزية واضحة بالاسم
/// والمبلغ والتاريخ والسبب — بلا أكواد أو صيغ تقنية في النص المعروض.
/// </summary>
public sealed partial class PayrollValidationService
{
    private async Task<IReadOnlyList<PayrollCheckFinding>> EvaluateAsync(
        PayrollCheckRule rule, PayrollRun run, string severity, CancellationToken ct,
        string? findingCode = null)
    {
        var executorsOnly = rule.AppliesTo == PayrollCheckAppliesTo.Executors;
        var rows = rule.CheckCode switch
        {
            PayrollCheckCodes.ExecutionWithoutRevenue =>
                await _repo.ExecutionWithoutRevenueAsync(run.BranchId,
                    run.VariablesFrom, run.VariablesTo,
                    rule.ThresholdValue ?? 0, executorsOnly, ct),
            PayrollCheckCodes.AttendanceWithoutExecution =>
                await _repo.AttendanceWithoutExecutionAsync(run.BranchId,
                    run.VariablesFrom, run.VariablesTo,
                    Math.Max(1, (int)(rule.ThresholdValue ?? 1)),
                    rule.ThresholdValue2 is > 0 ? rule.ThresholdValue2.Value : 5m,
                    executorsOnly, ct),
            PayrollCheckCodes.ExecutionWithoutAttendance =>
                await _repo.ExecutionWithoutAttendanceAsync(run.BranchId,
                    run.VariablesFrom, run.VariablesTo,
                    Math.Max(1, (int)(rule.ThresholdValue ?? 1)),
                    (int)(rule.ThresholdValue2 ?? 0), executorsOnly, ct),
            PayrollCheckCodes.UnitPriceOutOfRange =>
                await _repo.UnitPriceOutOfRangeAsync(run.BranchId,
                    run.VariablesFrom, run.VariablesTo,
                    rule.ThresholdValue, rule.ThresholdValue2, executorsOnly, ct),
            PayrollCheckCodes.SuspectDeductions =>
                await _repo.SuspectDeductionsAsync(run.Id,
                    rule.ThresholdValue ?? 0, rule.ThresholdValue2 ?? 0, ct),
            PayrollCheckCodes.NetChangeVsPrevious =>
                await _repo.NetChangeVsPreviousAsync(run,
                    rule.ThresholdValue ?? 0, rule.ThresholdValue2 ?? 0,
                    executorsOnly, ct),
            PayrollCheckCodes.ZeroPayWithActivity =>
                await _repo.ZeroPayWithActivityAsync(run, executorsOnly, ct),
            PayrollCheckCodes.AbnormalDayHours =>
                await _repo.AbnormalDayHoursAsync(run,
                    rule.ThresholdValue is > 0 ? rule.ThresholdValue.Value : 13m,
                    executorsOnly, ct),
            PayrollCheckCodes.ExecutedSessionWithoutCommission =>
                await _repo.ExecutedWithoutCommissionAsync(run, executorsOnly, ct),
            PayrollCheckCodes.TwoCommissionItemsSameCategory =>
                await _repo.TwoCommissionItemsSameCategoryAsync(run, executorsOnly, ct),
            PayrollCheckCodes.DuplicateEmployeeRecord =>
                await _repo.DuplicateEmployeeRecordsAsync(run, executorsOnly, ct),
            PayrollCheckCodes.ApprovedAdjustmentWithoutItem =>
                await _repo.ApprovedAdjustmentWithoutItemAsync(run, executorsOnly, ct),
            PayrollCheckCodes.AdjustmentInMultipleRuns =>
                await _repo.AdjustmentInMultipleRunsAsync(run, executorsOnly, ct),
            PayrollCheckCodes.CommissionOnUncollectedRevenue =>
                await _repo.CommissionOnUncollectedAsync(run,
                    await CollectionToleranceAsync(rule, ct), executorsOnly, ct),
            PayrollCheckCodes.CommissionOverCap =>
                await _repo.CommissionOverCapAsync(run,
                    rule.ThresholdValue ?? 0, executorsOnly, ct),
            PayrollCheckCodes.DueLoanInstallmentNotInRun =>
                await _repo.DueInstallmentNotInRunAsync(run, executorsOnly, ct),
            PayrollCheckCodes.HourlyEmployeeMissingRateOrHours =>
                await _repo.HourlyMissingRateOrHoursAsync(run, executorsOnly, ct),
            PayrollCheckCodes.ResultLinesTotalMismatch =>
                await _repo.ResultLinesMismatchAsync(run,
                    rule.ThresholdValue ?? 0.01m, executorsOnly, ct),
            PayrollCheckCodes.UnapprovedDraftsAffectingPayroll =>
                await DraftRowsAsync(rule, run, ct),
            PayrollCheckCodes.UnapprovedAttendanceDays =>
                await _repo.UnapprovedAttendanceDaysAsync(run, executorsOnly, ct),
            PayrollCheckCodes.ApprovedAdjustmentNotApplied =>
                await _repo.ApprovedAdjustmentNotAppliedAsync(run, executorsOnly, ct),
            PayrollCheckCodes.UnpostedMeterUnits =>
                await _repo.UnpostedMeterUnitsAsync(run, executorsOnly, ct),
            PayrollCheckCodes.ExecutionRuleWithoutCommissionEntry =>
                await _repo.ExecutionRuleWithoutEntryAsync(run, executorsOnly, ct),
            PayrollCheckCodes.RecordsWithoutCoveringRun =>
                await _repo.RecordsWithoutCoveringRunAsync(run, executorsOnly, ct),
            PayrollCheckCodes.ExecutedQuantityCategoryOverLimit =>
                rule.EffectiveItemCategoryIds() is { Count: > 0 } categoryIds
                && rule.ThresholdValue is { } quantityLimit
                    ? await _repo.ExecutedQuantityCategoryOverLimitAsync(
                        run, categoryIds, quantityLimit, executorsOnly, ct)
                    : new[]
                    {
                        new PayrollCheckEvidenceRow
                        {
                            Count = 0, Amount = 0, Amount2 = 0,
                            Sample = "unconfigured"
                        }
                    },
            _ => Array.Empty<PayrollCheckEvidenceRow>()
        };
        return rows.Select(row =>
        {
            var (ar, en) = CheckMessage(rule, row);
            return new PayrollCheckFinding(
                findingCode ?? rule.CheckCode, severity, row.EmployeeId, ar, en);
        }).ToList();
    }

    /// <summary>سماح التحصيل: حد الفحص إن ضُبط، وإلا سماح إعدادات العمولات.</summary>
    private async Task<decimal> CollectionToleranceAsync(PayrollCheckRule rule,
        CancellationToken ct)
    {
        if (rule.ThresholdValue is > 0) return rule.ThresholdValue.Value;
        return await _repo.CommissionCollectionToleranceAsync(ct);
    }

    /// <summary>مسودات 14: الحد الأول أقصى عدد مسموح به إجمالاً قبل التنبيه.</summary>
    private async Task<IReadOnlyList<PayrollCheckEvidenceRow>> DraftRowsAsync(
        PayrollCheckRule rule, PayrollRun run, CancellationToken ct)
    {
        var rows = (await _repo.UnapprovedDraftsAsync(run, ct))
            .Where(r => r.Count > 0).ToList();
        return rows.Sum(r => r.Count) <= (rule.ThresholdValue ?? 0)
            ? Array.Empty<PayrollCheckEvidenceRow>() : rows;
    }

    private static string Money(decimal value) =>
        value.ToString("N2", CultureInfo.InvariantCulture);

    private static string Num(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string WhoAr(PayrollCheckEvidenceRow row) =>
        string.IsNullOrWhiteSpace(row.EmployeeNameAr) ? "موظف" : row.EmployeeNameAr!;

    private static string WhoEn(PayrollCheckEvidenceRow row) =>
        !string.IsNullOrWhiteSpace(row.EmployeeNameEn) ? row.EmployeeNameEn!
        : string.IsNullOrWhiteSpace(row.EmployeeNameAr) ? "Employee"
        : row.EmployeeNameAr!;

    private static string SampleAr(PayrollCheckEvidenceRow row) =>
        string.IsNullOrWhiteSpace(row.Sample) ? "" : $" — {row.Sample}";

    private static string SampleEn(PayrollCheckEvidenceRow row) =>
        string.IsNullOrWhiteSpace(row.SampleEn ?? row.Sample)
            ? "" : $" — {row.SampleEn ?? row.Sample}";

    private static (string Ar, string En) CheckMessage(
        PayrollCheckRule rule, PayrollCheckEvidenceRow row) => rule.CheckCode switch
    {
        PayrollCheckCodes.ExecutionWithoutRevenue => (
            $"{WhoAr(row)}: نفّذ {row.Count} جلسة إيراد كل منها صفر أو أقل " +
            $"من السقف المضبوط {Money(row.Amount2)} (إجمالي الإيراد " +
            $"{Money(row.Amount)}){SampleAr(row)}. راجع تسعير هذه الجلسات " +
            "أو إيرادها أو سقف الفحص قبل الاعتماد.",
            $"{WhoEn(row)}: performed {row.Count} session(s) whose revenue " +
            $"is zero or at or below the set ceiling of {Money(row.Amount2)} " +
            $"(total revenue {Money(row.Amount)}){SampleEn(row)}. Review " +
            "the pricing or revenue of these sessions, or the check " +
            "ceiling, before approval."),
        PayrollCheckCodes.AttendanceWithoutExecution => (
            $"{WhoAr(row)}: حضر {row.Count} يوم ({Num(row.Amount)} ساعة) " +
            $"في الفترة ونفّذ {Num(row.Amount2)} جلسة فقط، أي تنفيذاً أقل " +
            "كثيراً من أيام حضوره. راجع حضوره وتوزيع الجلسات عليه.",
            $"{WhoEn(row)}: attended {row.Count} day(s) ({Num(row.Amount)} " +
            $"hours) in the period and performed only {Num(row.Amount2)} " +
            "session(s), far less execution than attendance days. Review " +
            "attendance and how sessions were assigned."),
        PayrollCheckCodes.ExecutionWithoutAttendance => (
            $"{WhoAr(row)}: نفّذ {row.Count} جلسة بإيراد {Money(row.Amount2)} " +
            $"وحضوره المسجل {Num(row.Amount)} يوم فقط في الفترة. " +
            "راجع تسجيل الحضور والانصراف.",
            $"{WhoEn(row)}: performed {row.Count} session(s) with revenue " +
            $"{Money(row.Amount2)} while recorded attendance is only " +
            $"{Num(row.Amount)} day(s) in the period. Review attendance records."),
        PayrollCheckCodes.UnitPriceOutOfRange => (
            $"{WhoAr(row)}: {row.Count} جلسة بسعر وحدة خارج النطاق المضبوط " +
            $"(الأسعار بين {Money(row.Amount)} و{Money(row.Amount2)})" +
            $"{SampleAr(row)}. راجع سعر الجلسة أو نطاق السعر المضبوط.",
            $"{WhoEn(row)}: {row.Count} session(s) with a unit price outside " +
            $"the set range (prices between {Money(row.Amount)} and " +
            $"{Money(row.Amount2)}){SampleEn(row)}. Review the session price " +
            "or the set price range."),
        PayrollCheckCodes.SuspectDeductions => (
            $"{WhoAr(row)}: خصوماته {Money(row.Amount)} من إجمالي " +
            $"{Money(row.Amount2)}، وهي نسبة كبيرة تستحق المراجعة" +
            $"{SampleAr(row)}. لم يُخصم شيء تلقائياً؛ هذا تنبيه للمراجعة فقط.",
            $"{WhoEn(row)}: deductions of {Money(row.Amount)} out of a gross of " +
            $"{Money(row.Amount2)} are a large share worth reviewing" +
            $"{SampleEn(row)}. Nothing was deducted automatically; " +
            "this is a review note only."),
        PayrollCheckCodes.ExecutedQuantityCategoryOverLimit =>
            ExecutedQuantityMessage(row),
        _ => GapCheckMessage(rule, row) ?? NewCheckMessage(rule, row)
    };

    /// <summary>
    /// رسالة تنفيذ واحد متجاوز (0308): التصنيف وكمية هذا التنفيذ
    /// وحده والرقم المحدد وتاريخه ومستنده وصنفه — لا مجموع الفترة.
    /// </summary>
    private static (string Ar, string En) ExecutedQuantityMessage(
        PayrollCheckEvidenceRow row)
    {
        if (row.Sample == "unconfigured")
            return ("تحقق كمية التنفيذ الواحد لتصنيفات الأصناف مفعّل " +
                    "بلا أي تصنيف مختار أو بلا رقم محدد، فلم يُفحص " +
                    "شيء. اختر تصنيفاً واحداً على الأقل والرقم " +
                    "المحدد لكمية التنفيذ الواحد من شاشة فحوصات " +
                    "ومخرجات المرتبات.",
                    "The single-execution quantity check for item " +
                    "categories is enabled with no category chosen or " +
                    "no set number, so nothing was checked. Choose at " +
                    "least one item category and the set number for a " +
                    "single execution in the payroll checks and " +
                    "outputs screen.");
        var date = row.ExecutionDate?.ToString("yyyy-MM-dd",
            CultureInfo.InvariantCulture);
        var docAr = string.IsNullOrWhiteSpace(row.DocumentNo) ? ""
            : $"، مستند {row.DocumentNo}";
        var docEn = string.IsNullOrWhiteSpace(row.DocumentNo) ? ""
            : $", document {row.DocumentNo}";
        var itemAr = string.IsNullOrWhiteSpace(row.ItemNameAr) ? ""
            : $"صنف «{row.ItemNameAr}»";
        var itemEn = string.IsNullOrWhiteSpace(row.ItemNameEn ?? row.ItemNameAr)
            ? "" : $"item '{row.ItemNameEn ?? row.ItemNameAr}'";
        var detailAr = string.Join("، ",
            new[] { itemAr, date is null ? "" : $"بتاريخ {date}" }
                .Where(x => x.Length > 0)) + docAr;
        var detailEn = string.Join(", ",
            new[] { itemEn, date is null ? "" : $"on {date}" }
                .Where(x => x.Length > 0)) + docEn;
        return ($"{WhoAr(row)}: تنفيذ واحد في تصنيف الأصناف " +
                $"«{row.Sample}» كميته {Num(row.Amount)}، وهي أكبر " +
                $"من الرقم المحدد {Num(row.Amount2)} للتنفيذ الواحد" +
                (detailAr.Length > 0 ? $" ({detailAr})" : "") +
                ". الفحص على التنفيذ الواحد لا مجموع تنفيذات " +
                "الفترة؛ راجع هذا التنفيذ أو الرقم المحدد قبل الاعتماد.",
                $"{WhoEn(row)}: a single execution in the item " +
                $"category '{row.SampleEn ?? row.Sample}' has " +
                $"quantity {Num(row.Amount)}, above the set number " +
                $"{Num(row.Amount2)} for a single execution" +
                (detailEn.Length > 0 ? $" ({detailEn})" : "") +
                ". The check is per single execution, not the " +
                "period total; review this execution or the set " +
                "number before approval.");
    }

    private static (string Ar, string En) GateMessage(
        string code, PayrollCheckEvidenceRow row) => code switch
    {
        PayrollCheckCodes.GateIncompletePunches => (
            $"{WhoAr(row)}: عنده {row.Count} يوم بصمة ناقصة (دخول بلا خروج، " +
            $"أو خروج بلا دخول، أو يوم بلا أي بصمة ولا ساعات مسجلة)" +
            $"{SampleAr(row)}. أكمل البصمات من شاشة الحضور قبل الحساب.",
            $"{WhoEn(row)}: has {row.Count} day(s) with an incomplete punch " +
            $"(in without out, out without in, or a day with no punch and " +
            $"no recorded hours at all){SampleEn(row)}. Complete the " +
            "punches in the attendance screen before calculation."),
        PayrollCheckCodes.GateHeldCommissions => (
            $"{WhoAr(row)}: عنده {row.Count} عمولة معلّقة بمبلغ " +
            $"{Money(row.Amount)}{SampleAr(row)}. راجعها في شاشة العمولات قبل الحساب.",
            $"{WhoEn(row)}: has {row.Count} held commission(s) worth " +
            $"{Money(row.Amount)}{SampleEn(row)}. Review them in the " +
            "commissions screen before calculation."),
        PayrollCheckCodes.GateMissingEmployeeData =>
            row.Sample == "no_profile"
                ? ($"{WhoAr(row)}: ليس له ملف مرتبات، فلن يُحسب في الدورة. " +
                   "أنشئ ملف مرتباته وفعّل بنوده أولاً.",
                   $"{WhoEn(row)}: has no payroll profile, so they will not be " +
                   "calculated in this run. Create the profile and activate " +
                   "its items first.")
                : ($"{WhoAr(row)}: ليس له أي بند مرتبات مفعّل، فلن يُحسب في " +
                   "الدورة. فعّل بنوده من ملف مرتباته أولاً.",
                   $"{WhoEn(row)}: has no active payroll item, so they will not " +
                   "be calculated in this run. Activate items in the payroll " +
                   "profile first."),
        _ => ($"{WhoAr(row)}: {row.Count}", $"{WhoEn(row)}: {row.Count}")
    };
}
