namespace Ubp.Core.Models;

/// <summary>
/// سطر مصدر فعلي لتفصيل رقم في نتائج دورة المرتبات: يوم حضور، عملية
/// عمولة، قسط سلفة/جزاء، مكوّن تحصيل، شريحة ضريبة/تأمين… يُقرأ من مصدره
/// لفترة متغيرات الدورة وفرعها عند الضغط على الرقم — عرض فقط بلا أي حساب
/// جديد للمرتب. السطر المعلوماتي (IsInfo) يظهر ولا يدخل مجموع التفصيل
/// (وعاء، نسبة، عملية معلّقة لم تدخل الرقم…). النصان عربي/إنجليزي معاً
/// حتى لا يظهر فراغ في أي لغة.
/// </summary>
public sealed class PayrollAmountDetailLine
{
    public DateOnly? Date { get; init; }
    public string TitleAr { get; init; } = "";
    public string TitleEn { get; init; } = "";
    public string InfoAr { get; init; } = "";
    public string InfoEn { get; init; } = "";
    public decimal Amount { get; init; }
    public bool IsInfo { get; init; }
}

/// <summary>
/// توزيع مبلغ بند يومي (إضافي/غياب) على أيامه بساعات كل يوم الموزونة:
/// سعر الساعة الفعلي = المبلغ ÷ مجموع الساعات الموزونة، وقيمة اليوم =
/// ساعات اليوم الموزونة × السعر مقرّبة لقرشين، وفرق تقريب التوزيع
/// (بضعة قروش على الأكثر) يُضاف لآخر يوم حتى يطابق المجموع الرقم
/// المضغوط تماماً. بلا ساعات موزونة لا توزيع (قائمة فارغة) فيُعرض سبب
/// تعذّر التفصيل بدل أرقام مخترعة.
/// </summary>
public static class PayrollAmountDetailAllocation
{
    public sealed record DayShare(decimal WeightedHours, decimal Amount, decimal HourlyRate);

    public static IReadOnlyList<DayShare> Allocate(
        decimal totalAmount, IReadOnlyList<decimal> weightedHoursPerDay)
    {
        var totalHours = weightedHoursPerDay.Sum();
        if (totalHours <= 0 || weightedHoursPerDay.Count == 0)
            return Array.Empty<DayShare>();
        var hourlyRate = totalAmount / totalHours;
        var shares = weightedHoursPerDay
            .Select(hours => new DayShare(hours,
                decimal.Round(hours * hourlyRate, 2, MidpointRounding.AwayFromZero),
                hourlyRate))
            .ToList();
        var roundingDiff = totalAmount - shares.Sum(s => s.Amount);
        if (roundingDiff != 0m)
        {
            var last = shares[^1];
            shares[^1] = last with { Amount = last.Amount + roundingDiff };
        }
        return shares;
    }
}
