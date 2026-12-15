using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// صياغة نتائج فحوصات سد الثقوب (0305) بلغتين واضحتين: الاسم والمبلغ
/// والتاريخ والسبب وما يُراجع، بلا أي كود تقني في النص المعروض.
/// </summary>
public sealed partial class PayrollValidationService
{
    private static (string Ar, string En)? GapCheckMessage(
        PayrollCheckRule rule, PayrollCheckEvidenceRow row) => rule.CheckCode switch
    {
        PayrollCheckCodes.UnapprovedAttendanceDays => (
            $"{WhoAr(row)}: عنده {row.Count} يوم حضور غير معتمد في فترة " +
            $"الدورة (خام {Num(row.Amount2)} يوم، ومعالج {Num(row.Amount3)} " +
            $"يوم، بساعات عمل {Num(row.Amount)}){SampleAr(row)}، ودخلت هذه " +
            "الأيام حساب الغياب والتأخير والإضافي كالأيام المعتمدة. اعتمد " +
            "الحضور من شاشة الحضور والانصراف أو صحّحه قبل اعتماد الدورة.",
            $"{WhoEn(row)}: has {row.Count} unapproved attendance day(s) in " +
            $"the run period (raw {Num(row.Amount2)} day(s), processed " +
            $"{Num(row.Amount3)} day(s), {Num(row.Amount)} worked hours)" +
            $"{SampleEn(row)}, and these days entered the absence, lateness " +
            "and overtime calculation like approved days. Approve the " +
            "attendance in the attendance screen, or fix it, before " +
            "approving the run."),
        PayrollCheckCodes.ApprovedAdjustmentNotApplied =>
            AdjustmentNotAppliedMessage(row),
        PayrollCheckCodes.UnpostedMeterUnits => (
            $"{WhoAr(row)}: عنده {row.Count} جلسة غير مرحّلة بوحدات عدّاد " +
            $"{Num(row.Amount)} في فترة الدورة{SampleAr(row)}، فلم تدخل هذه " +
            "الوحدات عمولة البلصات. رحّل الجلسات قبل اعتماد الدورة أو " +
            "ستنزل العمولة ناقصة.",
            $"{WhoEn(row)}: has {row.Count} unposted session(s) with " +
            $"{Num(row.Amount)} meter units in the run period" +
            $"{SampleEn(row)}, so these units did not enter the meter-unit " +
            "commission. Post the sessions before approving the run, or " +
            "the commission will come out short."),
        PayrollCheckCodes.ExecutionRuleWithoutCommissionEntry => (
            $"{WhoAr(row)}: نفّذ {row.Count} جلسة بإيراد {Money(row.Amount)} " +
            $"على أصناف لها قاعدة عمولة سارية، ومع ذلك لا سطر لها في دفتر " +
            $"العمولات{SampleAr(row)}. أعد حساب الدورة بعد التأكد من تفعيل " +
            "محرك العمولات، وراجع قواعد هذه الأصناف في شاشة العمولات.",
            $"{WhoEn(row)}: performed {row.Count} session(s) with revenue " +
            $"{Money(row.Amount)} on items that have an active commission " +
            $"rule, yet there is no commission entry for them{SampleEn(row)}. " +
            "Recalculate the run after making sure the commission engine is " +
            "enabled, and review these items' rules in the commissions screen."),
        PayrollCheckCodes.RecordsWithoutCoveringRun =>
            UncoveredRecordMessage(row),
        _ => null
    };

    private static (string Ar, string En) AdjustmentNotAppliedMessage(
        PayrollCheckEvidenceRow row) => row.Reason == "after_cutoff"
        ? ($"{WhoAr(row)}: عنده {row.Count} تسوية مرتبات معتمدة بمبلغ " +
           $"{Money(row.Amount)} تاريخها داخل فترة المتغيرات لكن بعد لحظة " +
           $"قطع الدورة، فلم تدخل حسابها{SampleAr(row)}. ستدخل أول دورة " +
           "تغطي تاريخها، أو عدّل لحظة القطع وأعد الحساب إن كانت مقصودة " +
           "في هذه الدورة.",
           $"{WhoEn(row)}: has {row.Count} approved payroll adjustment(s) " +
           $"totalling {Money(row.Amount)} dated inside the variables " +
           $"period but after the run cutoff, so they did not enter its " +
           $"calculation{SampleEn(row)}. They will enter the first run " +
           "covering their date, or adjust the cutoff and recalculate if " +
           "they belong in this run.")
        : ($"{WhoAr(row)}: عنده {row.Count} تسوية مرتبات معتمدة بمبلغ " +
           $"{Money(row.Amount)} لم تدخل حساب الدورة لأن بندها غير مفعّل " +
           $"في ملف مرتباته{SampleAr(row)}. فعّل البند للموظف ثم أعد حساب " +
           "الدورة، أو غيّر بند التسوية.",
           $"{WhoEn(row)}: has {row.Count} approved payroll adjustment(s) " +
           $"totalling {Money(row.Amount)} that did not enter the run " +
           $"calculation because their item is not active in the payroll " +
           $"profile{SampleEn(row)}. Activate the item for the employee " +
           "and recalculate the run, or change the adjustment's item.");

    private static (string Ar, string En) UncoveredRecordMessage(
        PayrollCheckEvidenceRow row) => row.Reason switch
    {
        "attendance_day" => (
            $"{WhoAr(row)}: عنده {row.Count} يوم حضور بساعات عمل " +
            $"{Num(row.Amount)} من قبل فترة هذه الدورة، وتاريخها لا تغطيه " +
            $"أي دورة مرتبات{SampleAr(row)}، فلم تدخل حساب غياب أو تأخير " +
            "أو إضافي قط. احسب دورة تغطي تاريخها إن كانت مقصودة، أو " +
            "تجاوز الملاحظة بسبب موثق إن كانت قديمة لا تخص المرتبات.",
            $"{WhoEn(row)}: has {row.Count} attendance day(s) with " +
            $"{Num(row.Amount)} worked hours from before this run's " +
            $"period, and no payroll run covers their date{SampleEn(row)}, " +
            "so they never entered an absence, lateness or overtime " +
            "calculation. Calculate a run covering their date if they " +
            "belong in payroll, or override this note with a documented " +
            "reason if they are old records that do not."),
        "execution_line" => (
            $"{WhoAr(row)}: نفّذ {row.Count} جلسة بإيراد {Money(row.Amount)} " +
            "من قبل فترة هذه الدورة، وتاريخها لا تغطيه أي دورة مرتبات" +
            $"{SampleAr(row)}، فلم تدخل حساب عمولة قط. احسب دورة تغطي " +
            "تاريخها إن كانت لها عمولة، أو تجاوز الملاحظة بسبب موثق.",
            $"{WhoEn(row)}: performed {row.Count} session(s) with revenue " +
            $"{Money(row.Amount)} from before this run's period, and no " +
            $"payroll run covers their date{SampleEn(row)}, so they never " +
            "entered a commission calculation. Calculate a run covering " +
            "their date if they earn commission, or override this note " +
            "with a documented reason."),
        _ => UncoveredAdjustmentOrCommissionMessage(row)
    };

    private static (string Ar, string En) UncoveredAdjustmentOrCommissionMessage(
        PayrollCheckEvidenceRow row) => row.Reason == "held_commission"
        ? ($"{WhoAr(row)}: عنده {row.Count} عمولة معلّقة بمبلغ " +
           $"{Money(row.Amount)} من قبل فترة هذه الدورة، وتاريخها لا تغطيه " +
           $"أي دورة مرتبات{SampleAr(row)}. راجعها في شاشة العمولات: " +
           "احسم سبب تعليقها أو احسب دورة تغطي تاريخها حتى لا تضيع.",
           $"{WhoEn(row)}: has {row.Count} held commission(s) totalling " +
           $"{Money(row.Amount)} from before this run's period, and no " +
           $"payroll run covers their date{SampleEn(row)}. Review them in " +
           "the commissions screen: resolve the hold reason, or calculate " +
           "a run covering their date so they are not lost.")
        : ($"{WhoAr(row)}: عنده {row.Count} تسوية مرتبات معتمدة بمبلغ " +
           $"{Money(row.Amount)} من قبل فترة هذه الدورة، وتاريخها لا تغطيه " +
           $"أي دورة مرتبات فلم تُحسب قط{SampleAr(row)}. عدّل تاريخها إلى " +
           "فترة دورة قادمة أو احسب دورة تغطي تاريخها حتى لا تضيع.",
           $"{WhoEn(row)}: has {row.Count} approved payroll adjustment(s) " +
           $"totalling {Money(row.Amount)} from before this run's period, " +
           $"and no payroll run covers their date, so they were never " +
           $"calculated{SampleEn(row)}. Move their date into an upcoming " +
           "run period, or calculate a run covering their date so they " +
           "are not lost.");
}
