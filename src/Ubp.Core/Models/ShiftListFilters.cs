namespace Ubp.Core.Models;

/// <summary>
/// فلاتر شاشة الشفتات: التاريخ الافتراضي وإجمالي المعروض (0309).
/// </summary>
public static class ShiftListFilters
{
    /// <summary>
    /// الفلتر الافتراضي للتاريخ: «آخر 24 عدّت» — من يوم 24 الأخير حتى اليوم.
    /// لو النهاردة 24 أو بعده فالبداية 24 من نفس الشهر، وقبله 24 من الشهر السابق.
    /// أمثلة: 16/12 ⇒ 24/11، 24/12 ⇒ 24/12، 31/12 ⇒ 24/12، 5/1 ⇒ 24/12.
    /// المستخدم يقدر يغيّر التاريخ من الشاشة.
    /// </summary>
    public static DateTime DefaultFrom(DateTime today)
    {
        var day24 = new DateTime(today.Year, today.Month, 24);
        return today.Day >= 24 ? day24 : day24.AddMonths(-1);
    }

    /// <summary>
    /// إجمالي تحصيلات الشفتات المعروضة بالفلاتر الحالية — مجموع الصفوف الظاهرة نفسها،
    /// فيتغيّر مع أي فلتر (الفرع/التواريخ/غيرهما).
    /// </summary>
    public static decimal ReceiptsTotal(IEnumerable<Shift> shifts) =>
        shifts.Sum(shift => shift.ReceiptsTotal);
}
