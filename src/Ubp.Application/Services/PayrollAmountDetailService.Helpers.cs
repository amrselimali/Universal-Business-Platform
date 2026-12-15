namespace Ubp.Application.Services;

/// <summary>مساعدات تفصيل الرقم: فرق صريح وتقريب صافي وسطور نظامية.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// ضمان عام لكل الأنواع: مجموع الأسطر غير المعلوماتية يطابق الرقم
    /// المضغوط؛ أي فرق (مصادر تغيّرت بعد الحساب/تقريب/سقف) سطر صريح
    /// باسمه لا يُحمَّل على مكوّن آخر.
    /// </summary>
    private static IReadOnlyList<PayrollAmountDetailLine> WithDifference(
        IReadOnlyList<PayrollAmountDetailLine> lines, Context context)
    {
        var diff = decimal.Round(context.Amount
            - lines.Where(l => !l.IsInfo).Sum(l => l.Amount), 2);
        if (diff == 0m) return lines;
        return lines.Concat(new[]
        {
            new PayrollAmountDetailLine
            {
                TitleAr = "فرق عن الرقم المضغوط", TitleEn = "Difference from clicked amount",
                InfoAr = "المصادر الحالية لا تطابق الرقم كما حُسب (تغيّرت بعد الحساب أو تقريب/سقف) — الفرق معروض صراحة لا محمّل على مكوّن",
                InfoEn = "Current sources do not match the amount as calculated (changed after calculation, or rounding/cap) — shown explicitly, not loaded onto a component",
                Amount = diff
            }
        }).ToList();
    }

    private static IReadOnlyList<PayrollAmountDetailLine> RoundingLines(Context context)
    {
        var step = ReferenceValue(context.FormulaReference, "net-rounding-step") ?? 0m;
        var before = context.NetAmount - context.Amount;
        return new[]
        {
            new PayrollAmountDetailLine
            {
                IsInfo = true, TitleAr = $"الصافي قبل التقريب {N(before)}",
                TitleEn = $"Net before rounding {N(before)}",
                InfoAr = $"إجمالي {N(context.GrossAmount - context.Amount)} − خصومات {N(context.DeductionsAmount)}",
                InfoEn = $"Gross {N(context.GrossAmount - context.Amount)} − deductions {N(context.DeductionsAmount)}",
                Amount = before
            },
            new PayrollAmountDetailLine
            {
                IsInfo = true, TitleAr = $"خطوة التقريب {N(step)} · الصافي بعد التقريب {N(context.NetAmount)}",
                TitleEn = $"Rounding step {N(step)} · Net after rounding {N(context.NetAmount)}",
                InfoAr = "تقريب صرف فعلي لأقرب مضاعف للخطوة المضبوطة من الشاشة",
                InfoEn = "Actual pay rounding to the nearest configured step",
                Amount = context.NetAmount
            },
            new PayrollAmountDetailLine
            {
                TitleAr = "فرق تقريب الصافي", TitleEn = "Net rounding difference",
                InfoAr = $"{N(context.NetAmount)} − {N(before)}",
                InfoEn = $"{N(context.NetAmount)} − {N(before)}",
                Amount = context.Amount
            }
        };
    }

    private static IReadOnlyList<PayrollAmountDetailLine> BasicLines(Context context) => new[]
    {
        Info("راتب العقد المنسَّب لفترة الراتب كما حُسب عند الحساب (مسار احتياطي بلا بنود ثابتة مفعّلة).",
            "Prorated contract salary for the salary period as calculated (fallback path with no activated fixed items)."),
        AmountLine(context)
    };

    private static IReadOnlyList<PayrollAmountDetailLine> EmployerShareLines(Context context) => new[]
    {
        Info("الجزء غير المتحمَّل من الشركة من بند متحمَّل جزئياً: قيمة البند ناقص حصة الشركة (نسبة/مبلغ/حد أقصى مضبوط في قاعدة التحمّل).",
            "Employee share of a partially employer-borne item: item amount minus employer share (percent/amount/cap in the shoulder rule)."),
        AmountLine(context)
    };

}
