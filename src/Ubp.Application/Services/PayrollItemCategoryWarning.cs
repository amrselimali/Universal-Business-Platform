using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// تحذير تصنيف بند المرتبات غير المعروف: بند بتصنيف غير «استحقاق/خصم»
/// (مثل قيمة من استيراد أو بيانات قديمة) يعامله الحساب القائم خصماً،
/// فقد يقلب صافي الموظف سالباً دون أن يعرف المستخدم أن التصنيف نفسه
/// هو المشكلة. التحذير يُسجَّل مرة واحدة لكل بند في الدورة (لا لكل
/// موظف)، بشدّة تنبيه لا تمنع الاعتماد، وبلا أي تغيير في الحساب:
/// البند يبقى محسوباً كما هو اليوم حتى يصحّح المستخدم تصنيفه من
/// شاشة بنود المرتبات ويعيد حساب الدورة.
/// </summary>
public static class PayrollItemCategoryWarning
{
    public const string Code = "PAYROLL_ITEM_CATEGORY_UNKNOWN";

    /// <summary>
    /// هل يستحق البند التحذير؟ تصنيف غير معروف، ومؤثر في الصافي،
    /// وغير متحمَّل من الشركة — أي أنه حُسب خصماً فعلاً في هذه الدورة.
    /// البند غير المؤثر في الصافي أو المتحمَّل لا ينقص صافي أحد،
    /// فلا ضجيج بتحذير عنه.
    /// </summary>
    public static bool NeedsWarning(PayrollItem item) =>
        !PayrollItemCategories.IsKnown(item.CategoryCode)
        && item.AffectsNetSalary && !item.EmployerBorne;

    /// <summary>
    /// البنود المستحقة للتحذير من بنود موظف دخلت الحساب، مع استبعاد
    /// ما حُذِّر عنه من قبل في هذه الدورة وإضافته لمجموعة المحذَّر عنها —
    /// فيظهر التحذير مرة واحدة لكل بند مهما تعدد الموظفون.
    /// </summary>
    public static IReadOnlyList<PayrollItem> SelectNew(
        IEnumerable<PayrollItem> calculatedItems, ISet<Guid> alreadyWarnedItemIds)
    {
        var selected = new List<PayrollItem>();
        foreach (var item in calculatedItems)
        {
            if (NeedsWarning(item) && alreadyWarnedItemIds.Add(item.Id))
                selected.Add(item);
        }
        return selected;
    }

    /// <summary>نص التحذير بلغتي العرض، بلا أكواد تقنية إلا التصنيف كما هو مدخل.</summary>
    public static (string Ar, string En) Message(PayrollItem item)
    {
        var nameAr = string.IsNullOrWhiteSpace(item.NameAr) ? "بند مرتبات" : item.NameAr;
        var nameEn = string.IsNullOrWhiteSpace(item.NameEn) ? nameAr : item.NameEn!;
        var category = string.IsNullOrWhiteSpace(item.CategoryCode)
            ? "—" : item.CategoryCode;
        return (
            $"بند المرتبات «{nameAr}» تصنيفه «{category}» غير معروف " +
            "(المعروف: استحقاق أو خصم)، فحُسب في هذه الدورة خصماً ينقص " +
            "الصافي. إن كان البند استحقاقاً فصحّح تصنيفه من شاشة بنود " +
            "المرتبات ثم أعد حساب الدورة؛ وإن كان خصماً فعلاً فاجعل " +
            "تصنيفه «خصم» من الشاشة نفسها حتى يختفي هذا التنبيه.",
            $"Payroll item \"{nameEn}\" has the unknown category " +
            $"\"{category}\" (known categories: earning or deduction), " +
            "so it was calculated in this run as a deduction reducing " +
            "net pay. If the item is an earning, fix its category in " +
            "the Payroll Items screen and recalculate the run; if it " +
            "really is a deduction, set its category to \"deduction\" " +
            "in the same screen so this warning goes away.");
    }
}
