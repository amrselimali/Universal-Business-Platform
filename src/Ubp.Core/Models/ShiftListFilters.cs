namespace Ubp.Core.Models;

/// <summary>
/// فلاتر شاشة الشفتات: التاريخ الافتراضي وإجمالي المعروض (0309).
/// </summary>
public static class ShiftListFilters
{
    /// <summary>
    /// الفلتر الافتراضي للتاريخ: من يوم 24 في الشهر السابق لتاريخ اليوم.
    /// مثال: 16/12/2026 ⇒ 24/11/2026. المستخدم يقدر يغيّره من الشاشة.
    /// </summary>
    public static DateTime DefaultFrom(DateTime today) =>
        new DateTime(today.Year, today.Month, 1).AddMonths(-1).AddDays(23);

    /// <summary>
    /// إجمالي تحصيلات الشفتات المعروضة بالفلاتر الحالية — مجموع الصفوف الظاهرة نفسها،
    /// فيتغيّر مع أي فلتر (الفرع/التواريخ/غيرهما).
    /// </summary>
    public static decimal ReceiptsTotal(IEnumerable<Shift> shifts) =>
        shifts.Sum(shift => shift.ReceiptsTotal);
}
