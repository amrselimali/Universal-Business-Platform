using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// (0295) مفتاح بند خصم التأخير: سياسة بند LATE_DEDUCTION بطريقة «absence» تحمل
/// مفتاح تفعيل التأخير (absence_enabled) وتغلب مفتاح الوردية «خصم التأخيرات» —
/// بنفس نمط تغليب سياسة بند خصم الغياب على قاعدة الوردية. بلا سياسة يبقى مفتاح
/// الوردية كما هو، فلا يتغير أي سلوك قائم.
/// </summary>
public static partial class PayrollManualItems
{
    /// <summary>
    /// مفتاح خصم التأخير الفعال: مفتاح الوردية «خصم التأخيرات»، وتغليه سياسة بند
    /// خصم التأخير (طريقة absence، ومفتاح absence_enabled فيها يعني التأخير).
    /// بلا سياسة يبقى مفتاح الوردية — فلا يتغير سلوك أي وردية قائمة.
    /// </summary>
    public static bool ResolveLatenessEnabled(bool shiftEnabled,
        IReadOnlyList<PayrollItem> items, IReadOnlyList<PayrollItemPolicy> policies, DateOnly asOf)
    {
        var late = items.FirstOrDefault(x => string.Equals(x.Code,
            PayrollSystemItemCodes.LateDeduction, StringComparison.OrdinalIgnoreCase));
        if (late is null) return shiftEnabled;
        if (EffectivePolicy(policies, late.Id, asOf) is not { } policy ||
            !string.Equals(policy.Method, PayrollItemPolicyMethods.Absence,
                StringComparison.OrdinalIgnoreCase))
            return shiftEnabled;
        return PayrollItemPolicyParams.Parse(policy.Parameters).AbsenceEnabled ?? shiftEnabled;
    }
}
