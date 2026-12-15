using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// صياغة نتائج تحققات 0304 الأربعة عشر بلغتين واضحتين: الاسم والمبلغ
/// والتاريخ والسبب وما يُراجع، بلا أي كود تقني في النص المعروض.
/// </summary>
public sealed partial class PayrollValidationService
{
    private static (string Ar, string En) NewCheckMessage(
        PayrollCheckRule rule, PayrollCheckEvidenceRow row) => rule.CheckCode switch
    {
        PayrollCheckCodes.NetChangeVsPrevious => NetChangeMessage(row),
        PayrollCheckCodes.ZeroPayWithActivity => (
            $"{WhoAr(row)}: إجمالي مرتبه {Money(row.Amount)} وصافيه " +
            $"{Money(row.Amount2)} رغم حضوره {row.Count} يوم " +
            $"({Num(row.Amount3)} ساعة) وتنفيذه {Num(row.Amount4)} جلسة " +
            $"بإيراد {Money(ParseSample(row))} في الفترة. راجع بنوده المفعّلة " +
            "وخصوماته قبل الاعتماد.",
            $"{WhoEn(row)}: gross pay is {Money(row.Amount)} and net pay is " +
            $"{Money(row.Amount2)} despite attending {row.Count} day(s) " +
            $"({Num(row.Amount3)} hours) and performing {Num(row.Amount4)} " +
            $"session(s) with revenue {Money(ParseSample(row))} in the period. " +
            "Review the active items and deductions before approval."),
        PayrollCheckCodes.AbnormalDayHours => (
            $"{WhoAr(row)}: عنده {row.Count} يوم ساعات عمله فوق الحد المضبوط، " +
            $"وأعلى يوم {Num(row.Amount)} ساعة{SampleAr(row)}. " +
            "راجع بصمات هذه الأيام؛ غالباً خروج غير مسجل أو بصمة مكررة.",
            $"{WhoEn(row)}: has {row.Count} day(s) with working hours above " +
            $"the set limit; the highest day is {Num(row.Amount)} hours" +
            $"{SampleEn(row)}. Review the punches on those days; usually a " +
            "missing check-out or a duplicate punch."),
        PayrollCheckCodes.ExecutedSessionWithoutCommission =>
            ExecutedWithoutCommissionMessage(row),
        PayrollCheckCodes.TwoCommissionItemsSameCategory => (
            $"{WhoAr(row)}: مفعّل عنده {row.Count} بند عمولة يغطيان نفس " +
            $"التصنيف معاً{SampleAr(row)}. راجع قواعد العمولة وبنوده حتى لا " +
            "تتوزع عمولة التصنيف على بندين أو تُحسب مرتين.",
            $"{WhoEn(row)}: has {row.Count} active commission items covering " +
            $"the same category together{SampleEn(row)}. Review the commission " +
            "rules and the employee's items so the category commission is not " +
            "split across two items or counted twice."),
        PayrollCheckCodes.DuplicateEmployeeRecord => DuplicateMessage(row),
        PayrollCheckCodes.ApprovedAdjustmentWithoutItem => (
            $"{WhoAr(row)}: عنده {row.Count} تسوية مرتبات معتمدة بلا بند " +
            $"مرتبات، مجموعها {Money(row.Amount)}{SampleAr(row)}. " +
            "اربط كل تسوية ببندها حتى تدخل الحساب في مكانها الصحيح.",
            $"{WhoEn(row)}: has {row.Count} approved payroll adjustment(s) " +
            $"with no payroll item, totalling {Money(row.Amount)}" +
            $"{SampleEn(row)}. Link each adjustment to its item so it enters " +
            "the calculation in the right place."),
        PayrollCheckCodes.AdjustmentInMultipleRuns => (
            $"{WhoAr(row)}: تسوية بمبلغ {Money(row.Amount)} دخلت حساب " +
            $"{row.Count} دورات مرتبات{SampleAr(row)}. راجعها حتى لا تُصرف " +
            "أكثر من مرة.",
            $"{WhoEn(row)}: an adjustment of {Money(row.Amount)} entered the " +
            $"calculation of {row.Count} payroll runs{SampleEn(row)}. Review " +
            "it so it is not paid more than once."),
        PayrollCheckCodes.CommissionOnUncollectedRevenue => (
            $"{WhoAr(row)}: حُسبت له عمولة {Money(row.Amount)} في هذه الدورة " +
            $"على حجوزات لم تُحصَّل بالكامل، والمتبقي على العملاء " +
            $"{Money(row.Amount2)}{SampleAr(row)}. راجع التحصيل أو فعّل " +
            "إيقاف عمولة غير المحصّل من شاشة العمولات.",
            $"{WhoEn(row)}: was credited commission of {Money(row.Amount)} in " +
            "this run on bookings that are not fully collected; customers " +
            $"still owe {Money(row.Amount2)}{SampleEn(row)}. Review collection, " +
            "or enable holding uncollected commission in the commissions screen."),
        PayrollCheckCodes.CommissionOverCap => (
            $"{WhoAr(row)}: عمولته قبل الحد الأقصى {Money(row.Amount)} عدّت " +
            $"الحد المضبوط لقاعدتها {Money(row.Amount2)} بفرق " +
            $"{Money(row.Amount4)}، والمحسوب له فعلاً {Money(row.Amount3)} " +
            $"عن {row.Count} جلسة{SampleAr(row)}. راجع نسبة الحد الأقصى " +
            "أو إيراد هذه الجلسات.",
            $"{WhoEn(row)}: commission before the maximum cap is " +
            $"{Money(row.Amount)}, above the rule cap of {Money(row.Amount2)} " +
            $"by {Money(row.Amount4)}; the amount actually credited is " +
            $"{Money(row.Amount3)} for {row.Count} session(s){SampleEn(row)}. " +
            "Review the cap percentage or the revenue of these sessions."),
        PayrollCheckCodes.DueLoanInstallmentNotInRun => (
            $"{WhoAr(row)}: عنده {row.Count} قسط سلفة مستحق بمبلغ " +
            $"{Money(row.Amount)} لم يدخل خصم هذه الدورة{SampleAr(row)}. " +
            "راجع خطة أقساط السلفة وتاريخ الاستحقاق.",
            $"{WhoEn(row)}: has {row.Count} due loan installment(s) totalling " +
            $"{Money(row.Amount)} that did not enter this run's deduction" +
            $"{SampleEn(row)}. Review the loan installment plan and due dates."),
        PayrollCheckCodes.HourlyEmployeeMissingRateOrHours =>
            HourlyMessage(row),
        PayrollCheckCodes.ResultLinesTotalMismatch => (
            $"{WhoAr(row)}: مجموع بنود نتيجته لا يطابق إجماليها: بنود " +
            $"الاستحقاق {Money(row.Amount)} مقابل إجمالي {Money(row.Amount2)}، " +
            $"وبنود الخصم {Money(row.Amount3)} مقابل خصومات " +
            $"{Money(row.Amount4)}، والصافي المسجل {Money(ParseSample(row))}. " +
            "أعد حساب الدورة، وإن بقي الفرق راجع بنود الموظف.",
            $"{WhoEn(row)}: the result lines do not add up to its totals: " +
            $"earning lines {Money(row.Amount)} against a gross of " +
            $"{Money(row.Amount2)}, deduction lines {Money(row.Amount3)} " +
            $"against deductions of {Money(row.Amount4)}, and a recorded net " +
            $"of {Money(ParseSample(row))}. Recalculate the run; if the " +
            "difference remains, review the employee's items."),
        PayrollCheckCodes.UnapprovedDraftsAffectingPayroll => DraftMessage(row),
        _ => ($"{WhoAr(row)}: {row.Count}", $"{WhoEn(row)}: {row.Count}")
    };

    private static decimal ParseSample(PayrollCheckEvidenceRow row) =>
        decimal.TryParse(row.Sample, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : 0m;

    private static (string Ar, string En) NetChangeMessage(PayrollCheckEvidenceRow row)
    {
        var directionAr = row.Amount3 >= 0 ? "زاد" : "نقص";
        var directionEn = row.Amount3 >= 0 ? "increased" : "decreased";
        var percentAr = row.Amount == 0
            ? "وكان صافيه في الدورة السابقة صفراً"
            : $"بنسبة {Num(row.Amount4)}٪";
        var percentEn = row.Amount == 0
            ? "and the previous net was zero"
            : $"by {Num(row.Amount4)}%";
        return (
            $"{WhoAr(row)}: صافي مرتبه {directionAr} من {Money(row.Amount)} " +
            $"في الدورة السابقة ({row.Sample}) إلى {Money(row.Amount2)} في " +
            $"هذه الدورة، بفرق {Money(Math.Abs(row.Amount3))} {percentAr}. " +
            "راجع سبب التغيّر قبل الاعتماد.",
            $"{WhoEn(row)}: net pay {directionEn} from {Money(row.Amount)} in " +
            $"the previous run ({row.Sample}) to {Money(row.Amount2)} in this " +
            $"run, a difference of {Money(Math.Abs(row.Amount3))} {percentEn}. " +
            "Review the reason for the change before approval.");
    }

    private static (string Ar, string En) ExecutedWithoutCommissionMessage(
        PayrollCheckEvidenceRow row)
    {
        var (reasonAr, reasonEn, fixAr, fixEn) = row.Reason switch
        {
            "no_rule" => ("لا توجد قاعدة عمولة للصنف أو تصنيفه",
                "there is no commission rule for the item or its category",
                "أضف قاعدة من شاشة العمولات أو استبعد الصنف صراحة إن كان بلا عمولة",
                "add a rule in the commissions screen, or explicitly exclude " +
                "the item if it earns no commission"),
            "uncollected" => ("إيراد الحجز لم يُحصَّل بالكامل بعد",
                "the booking revenue is not fully collected yet",
                "ستدخل العمولة أول دورة بعد اكتمال التحصيل",
                "the commission will enter the first run after collection completes"),
            "excluded" => ("الصنف مستبعد صراحة من العمولة",
                "the item is explicitly excluded from commission",
                "راجع الاستبعاد في شاشة العمولات إن لم يكن مقصوداً",
                "review the exclusion in the commissions screen if it was not intended"),
            "zero_amount" => ("العمولة المحسوبة صفر",
                "the calculated commission is zero",
                "راجع نسبة العمولة وقيمة الوحدة في القاعدة",
                "review the commission percent and unit value in the rule"),
            "item_not_activated" => ("بند العمولة غير مفعّل في ملف الموظف",
                "the commission item is not active in the employee's file",
                "فعّل بند العمولة للموظف من ملف مرتباته",
                "activate the commission item for the employee in the payroll profile"),
            "engine_off" => ("محرك العمولات غير مفعّل أو لم يُختر بند العمولة",
                "the commission engine is off or no commission item is chosen",
                "فعّل المحرك واختر بند العمولة من شاشة العمولات",
                "enable the engine and choose the commission item in the " +
                "commissions screen"),
            _ => ("لم تُحسب العمولة بعد في هذه الدورة",
                "the commission has not been calculated in this run yet",
                "أعد حساب الدورة بعد التأكد من قواعد العمولة وبندها",
                "recalculate the run after checking the commission rules and item")
        };
        return (
            $"{WhoAr(row)}: نفّذ {row.Count} جلسة بإيراد {Money(row.Amount)} " +
            $"بلا عمولة محسوبة، والسبب: {reasonAr}{SampleAr(row)}. {fixAr}.",
            $"{WhoEn(row)}: performed {row.Count} session(s) with revenue " +
            $"{Money(row.Amount)} and no calculated commission; the reason: " +
            $"{reasonEn}{SampleEn(row)}. " +
            $"{char.ToUpperInvariant(fixEn[0])}{fixEn[1..]}.");
    }

    private static (string Ar, string En) DuplicateMessage(PayrollCheckEvidenceRow row)
    {
        var (kindAr, kindEn) = row.Reason switch
        {
            "code" => ("نفس كود الموظف في أكثر من فرع",
                "the same employee code in more than one branch"),
            "phone" => ("نفس رقم التليفون", "the same phone number"),
            "national" => ("نفس الرقم القومي", "the same national ID"),
            _ => ("نفس الاسم", "the same name")
        };
        return (
            $"يوجد {row.Count} سجل موظف بـ{kindAr}{SampleAr(row)}. " +
            "راجع السجلات حتى لا يُحسب نفس الشخص مرتين أو يختلط بغيره.",
            $"There are {row.Count} employee records with {kindEn}" +
            $"{SampleEn(row)}. Review the records so the same person is not " +
            "calculated twice or confused with someone else.");
    }

    private static (string Ar, string En) HourlyMessage(PayrollCheckEvidenceRow row)
    {
        var (whatAr, whatEn) = row.Reason switch
        {
            "no_rate" => ("ليس له سعر ساعة صريح في ملف مرتباته",
                "has no explicit hourly rate in the payroll profile"),
            "no_hours" => ("ليس له ساعات عمل مسجلة في الفترة",
                "has no recorded working hours in the period"),
            _ => ("ليس له سعر ساعة صريح ولا ساعات عمل مسجلة في الفترة",
                "has neither an explicit hourly rate nor recorded working " +
                "hours in the period")
        };
        return (
            $"{WhoAr(row)}: موظف يُحسب بالساعة{SampleAr(row)} لكنه {whatAr} " +
            $"(ساعات الفترة {Num(row.Amount)}، وسعر الساعة {Money(row.Amount2)}). " +
            "راجع ملف مرتباته وحضوره قبل الاعتماد.",
            $"{WhoEn(row)}: is paid by the hour{SampleEn(row)} but {whatEn} " +
            $"(period hours {Num(row.Amount)}, hourly rate {Money(row.Amount2)}). " +
            "Review the payroll profile and attendance before approval.");
    }

    private static (string Ar, string En) DraftMessage(PayrollCheckEvidenceRow row)
    {
        var (kindAr, kindEn, unitAr, unitEn) = row.Reason switch
        {
            "open_shifts" => ("شفتات مفتوحة لم تُقفل بعد",
                "open shifts that are not closed yet", "بمبلغ متوقع", "expected"),
            "unreviewed_shifts" => ("شفتات مقفلة لم تُعتمد مراجعتها بعد",
                "closed shifts whose review is not approved yet",
                "بمبلغ متوقع", "expected"),
            "draft_journals" => ("قيود يومية مسودة لم تُرحَّل",
                "draft journal entries that are not posted yet",
                "بإجمالي", "totalling"),
            "draft_advances" => ("سلف موظفين مسودة لم تُعتمد",
                "draft employee loans that are not approved yet",
                "بمبلغ", "totalling"),
            "draft_adjustments" => ("تسويات مرتبات مسودة لم تُعتمد",
                "draft payroll adjustments that are not approved yet",
                "بمبلغ", "totalling"),
            "draft_employee_sessions" => ("جلسات موظفين مسودة لم تُرحَّل",
                "draft employee sessions that are not posted yet",
                "بمبلغ", "totalling"),
            "draft_charges" => ("تحميلات على موظفين أو حسابات مسودة لم تُرحَّل",
                "draft charges to employees or accounts that are not posted yet",
                "بمبلغ", "totalling"),
            "draft_executions" => ("تنفيذات جلسات مسودة لم تُرحَّل",
                "draft session executions that are not posted yet",
                "بإيراد", "with revenue"),
            _ => ("إجازات معلقة لم تُعتمد بعد",
                "pending leave requests that are not approved yet",
                "بمجموع أيام", "totalling days")
        };
        return (
            $"يوجد {row.Count} من {kindAr} في فترة الدورة وفرعها، {unitAr} " +
            $"{Money(row.Amount)}، وقد تؤثر على حساب المرتبات. " +
            "اعتمدها أو رحّلها قبل اعتماد الدورة، أو تجاوز الملاحظة بسبب موثق.",
            $"There are {row.Count} {kindEn} in the run period and branch, " +
            $"{unitEn} {Money(row.Amount)}, and they may affect the payroll " +
            "calculation. Approve or post them before approving the run, or " +
            "override this note with a documented reason.");
    }
}
