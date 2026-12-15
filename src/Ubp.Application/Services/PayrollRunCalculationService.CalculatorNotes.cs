using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// ملاحظات الحاسبة تصل الدورة (0305): كانت أكواداً داخلية لا تظهر إلا
/// في شاشة حساب الصافي، فيُحسب موظف بلا سياسة تأمينات أو تأمين صحي
/// بخصم صفر، ومرتب موقوف بصفر، بلا أي تنبيه في الدورة. الآن كل
/// ملاحظة مؤثرة تُسجَّل على الدورة بصياغة واضحة وبلغة العرض.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task RecordCalculatorNotesAsync(PayrollRun run,
        Employee employee, PayrollCalculationBreakdown breakdown,
        CancellationToken ct)
    {
        foreach (var note in breakdown.Notes.Distinct())
        {
            var message = CalculatorNoteMessage(employee, breakdown, note);
            if (message is null) continue;
            await AddIssueAsync(run.Id, PayrollIssueSeverities.Warning,
                note, message.Value.Ar, message.Value.En, ct);
        }
    }

    private static (string Ar, string En)? CalculatorNoteMessage(
        Employee employee, PayrollCalculationBreakdown breakdown, string note) =>
        note switch
        {
            "PAYROLL_SALARY_SUSPENDED" => (
                $"{NameAr(employee)}: مرتبه موقوف، فحُسب في الدورة بصفر " +
                "بلا أي بنود. إن لم يكن الوقف مقصوداً ألغِ وقف المرتب من " +
                "ملف مرتباته ثم أعد حساب الدورة.",
                $"{NameEn(employee)}: salary is suspended, so they were " +
                "calculated in this run at zero with no items. If the " +
                "suspension is not intended, lift it in the payroll " +
                "profile and recalculate the run."),
            "PAYROLL_INSURANCE_POLICY_MISSING" => (
                $"{NameAr(employee)}: لا توجد سياسة تأمينات اجتماعية سارية " +
                "لفرعه في فترة الدورة، فحُسب خصم التأمينات صفراً. عرّف " +
                "السياسة أو فعّلها من إعدادات التأمينات ثم أعد الحساب.",
                $"{NameEn(employee)}: there is no active social insurance " +
                "policy for their branch in the run period, so the " +
                "insurance deduction was calculated as zero. Define or " +
                "activate the policy in the insurance settings, then " +
                "recalculate."),
            "PAYROLL_HEALTH_RULE_MISSING" => (
                $"{NameAr(employee)}: خاضع للتأمين الصحي الشامل ولا توجد " +
                "قاعدة تأمين صحي سارية له، فحُسب خصم التأمين الصحي صفراً. " +
                "عرّف القاعدة أو راجع حالة التأمين الصحي في ملفه ثم أعد الحساب.",
                $"{NameEn(employee)}: is subject to comprehensive health " +
                "insurance but has no active health insurance rule, so " +
                "the health deduction was calculated as zero. Define the " +
                "rule or review the health status in their profile, then " +
                "recalculate."),
            "PAYROLL_TAX_POLICY_MISSING" => (
                $"{NameAr(employee)}: لا توجد سياسة ضريبة مرتبات سارية، " +
                "فحُسبت ضريبته صفراً رغم وجود دخل خاضع. عرّف السياسة من " +
                "إعدادات الضريبة ثم أعد الحساب إن كانت الضريبة مطلوبة.",
                $"{NameEn(employee)}: there is no active payroll tax " +
                "policy, so their tax was calculated as zero despite " +
                "taxable income. Define the policy in the tax settings " +
                "and recalculate if tax is required."),
            "PAYROLL_NET_NEGATIVE" => (
                $"{NameAr(employee)}: صافي مرتبه سالب " +
                $"({breakdown.NetAmount:N2}) لأن خصوماته " +
                $"({breakdown.DeductionsAmount:N2}) أكبر من إجماليه " +
                $"({breakdown.GrossAmount:N2}). راجع بنوده وخصوماته قبل الاعتماد.",
                $"{NameEn(employee)}: net pay is negative " +
                $"({breakdown.NetAmount:N2}) because deductions " +
                $"({breakdown.DeductionsAmount:N2}) exceed the gross " +
                $"({breakdown.GrossAmount:N2}). Review the items and " +
                "deductions before approval."),
            // ملاحظات وصفية لطريقة المعاملة الضريبية لا تنبيه فيها.
            _ => null
        };
}
