namespace Ubp.Core.Models;

/// <summary>
/// تجميع عمولات الدورة على بنود المرتبات المستهدفة (0299): القاعدة الموجَّهة
/// لبندها تصبّ في بندها، والقاعدة بلا بند تصبّ في البند العام من إعدادات
/// المحرك — فالإجمالي لا يتغير، وإنما تتوزع مبالغه على أعمدة مستقلة.
/// </summary>
public static class PayrollCommissionTargets
{
    /// <summary>
    /// مبالغ السطور المحتسبة لكل بند: مفتاحها بند السطر أو البند العام عند
    /// غيابه، وقيمتها مجموع مبالغها مقرّباً لقرشين.
    /// </summary>
    public static IReadOnlyDictionary<Guid, decimal> Group(
        IEnumerable<PayrollCommissionEntry> includedEntries, Guid? generalItemId)
    {
        var totals = new Dictionary<Guid, decimal>();
        foreach (var entry in includedEntries)
        {
            var target = entry.PayrollItemId ?? generalItemId;
            if (target is not { } itemId) continue;
            totals[itemId] = totals.GetValueOrDefault(itemId) + entry.Amount;
        }
        return totals.ToDictionary(pair => pair.Key,
            pair => decimal.Round(pair.Value, 2));
    }
}
