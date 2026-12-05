using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Application.Services;

/// <summary>
/// حراس ترحيل المرتبات القابلة للاختبار بلا قاعدة بيانات: تُستدعى من مسار الترحيل
/// قبل أي كتابة، وترفض الحالات التي تنتج قيداً بلا معنى محاسبي.
/// </summary>
public static class PayrollPostingGuards
{
    /// <summary>
    /// عملة واحدة لكل دورة (المواصفة بند 2: عملة واحدة لكل علاقة عمل، ولا تحويل
    /// عملات داخل المحرك). دورة مختلطة العملات تُرحَّل على نفس الحسابات فتخلط
    /// مبالغ بعملات مختلفة في قيد واحد — تُرفض برسالة تسمّي العملات قبل أي كتابة.
    /// العملة الفارغة تُتجاهل (نتائج قديمة بلا عملة مخزّنة).
    /// </summary>
    public static void EnsureSingleCurrency(IReadOnlyCollection<PayrollResult> results)
    {
        var currencies = results
            .Select(result => result.CurrencyCode?.Trim() ?? "")
            .Where(code => code.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (currencies.Count <= 1) return;
        throw new ValidationAppException("validation.payroll_run_multi_currency",
            new Dictionary<string, string> { ["currencies"] = string.Join(" / ", currencies) });
    }
}
