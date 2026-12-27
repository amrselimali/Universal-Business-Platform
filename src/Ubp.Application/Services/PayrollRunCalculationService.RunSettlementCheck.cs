using System.Globalization;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// فحص تسويات «ضمن المرتب» المرتبطة بالدورة: أي تسوية يدوية مرتبطة
/// بهذه الدورة لم تدخل احتسابها تُسمّى في ملاحظات الدورة بالاسم
/// والمبلغ والبند وتاريخ التسوية وسبب عدم الدخول — بلا بند مرتبات،
/// أو موظفها غير محسوب في الدورة، أو بندها غير مفعّل في ملف مرتباته،
/// أو الدورة دورة تسوية لا تقرأ هذا النوع — تنبيهاً لا يمنع الاعتماد،
/// حتى لا تمر تسوية مرتبطة بالدورة بصمت خارج صافي صاحبها. ما دخل
/// الاحتساب (موظف محسوب وبند مفعّل أو بند نظام) لا ملاحظة عليه.
/// الزيادة التالية المصممة: زر حذف العملية بتحصيلها من تعديل بيانات
/// الشفت — لا علاقة لهذا الفحص بها ولا يغيّر شيئاً في مسارها.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task RecordRunSettlementsNotEnteredAsync(PayrollRun run,
        CancellationToken ct)
    {
        var settlements = await _operations
            .ListRunPayrollSettlementChecksAsync(run.Id, ct);
        foreach (var settlement in settlements)
        {
            var reason = RunSettlementNotEnteredReason(run, settlement);
            if (reason is null) continue;
            var nameAr = string.IsNullOrWhiteSpace(settlement.EmployeeNameAr)
                ? "موظف" : settlement.EmployeeNameAr;
            var nameEn = string.IsNullOrWhiteSpace(settlement.EmployeeNameEn)
                ? nameAr : settlement.EmployeeNameEn!;
            var itemAr = settlement.ItemNameAr ?? "بلا بند";
            var itemEn = settlement.ItemNameEn ?? settlement.ItemNameAr
                ?? "no item";
            var amount = settlement.Amount.ToString("N2",
                CultureInfo.InvariantCulture);
            var date = settlement.SettleDate.ToString("dd/MM/yyyy",
                CultureInfo.InvariantCulture);
            var (reasonAr, reasonEn) = reason.Value;
            await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                "PAYROLL_RUN_SETTLEMENT_NOT_ENTERED",
                $"تسوية ضمن المرتب لم تدخل حساب الدورة: {nameAr} — " +
                $"المبلغ {amount} — البند {itemAr} — تاريخ التسوية {date}. " +
                $"السبب: {reasonAr}",
                $"Payroll settlement that did not enter the run " +
                $"calculation: {nameEn} — amount {amount} — item {itemEn} " +
                $"— settlement date {date}. Reason: {reasonEn}", ct);
        }
    }

    /// <summary>سبب عدم دخول التسوية احتساب دورتها بلغتين، أو null إن
    /// دخلت: موظف محسوب وبند مفعّل له أو بند نظام مفعّل دائماً.</summary>
    private static (string Ar, string En)? RunSettlementNotEnteredReason(
        PayrollRun run,
        Ubp.Infrastructure.Repositories.RunPayrollSettlementCheckRow s)
    {
        if (s.PayrollItemId is null)
            return ("التسوية غير مربوطة ببند مرتبات، فلا سطر بند تجمع " +
                    "فوقه. اربطها ببند من شاشة السلف والقروض ثم أعد " +
                    "حساب الدورة.",
                "the settlement is not linked to a payroll item, so " +
                "there is no item line to add it to. Link it to an item " +
                "in the advances screen, then recalculate the run.");
        if (PayrollRunTypes.IsAdjustment(run.RunType))
            return ("الدورة دورة تسوية، واحتسابها يقرأ تسويات المرتبات " +
                    "اليدوية فقط لا تسويات ضمن المرتب. اربط التسوية " +
                    "بدورة مرتبات عادية حتى تدخل صافي صاحبها.",
                "this is an adjustment run, whose calculation reads " +
                "manual payroll adjustments only, not payroll " +
                "settlements. Link the settlement to a regular payroll " +
                "run so it enters the employee's net.");
        if (!s.EmployeeCalculated)
            return ("الموظف غير محسوب في هذه الدورة، فلم تدخل التسوية " +
                    "صافيه. راجع سبب تخطيه في ملاحظات الدورة، أو اربط " +
                    "التسوية بدورة يُحسب فيها.",
                "the employee is not calculated in this run, so the " +
                "settlement did not enter their net. Review the skip " +
                "reason in the run notes, or link the settlement to a " +
                "run where they are calculated.");
        if (!s.ItemActivated
            && !PayrollSystemItemCodes.IsSystemItem(s.ItemCode))
            return ("بند التسوية غير مفعّل في ملف مرتبات الموظف، فلا " +
                    "سطر له في حسابه تجمع التسوية فوقه. فعّل البند " +
                    "للموظف ثم أعد حساب الدورة، أو غيّر بند التسوية.",
                "the settlement's item is not active in the employee's " +
                "payroll profile, so their calculation has no line for " +
                "it. Activate the item for the employee and " +
                "recalculate the run, or change the settlement's item.");
        return null;
    }
}
