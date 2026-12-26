namespace Ubp.Core.Models;

/// <summary>
/// مطابقة «الإيراد النقدي × تحصيلات الشفتات» في مركز الترحيل والمطابقات:
/// الرقمان بمعادلتيهما الأصليتين (BranchCollectionProvider وقائمة الشفتات)
/// والفرق مفككًا لمكوناته الحقيقية، كل مكوّن بسطوره إيصالًا إيصالًا،
/// ومجموع المكونات يساوي الفرق تمامًا.
/// </summary>
public sealed record CollectionReconciliation(
    decimal CashRevenue, decimal ShiftCollections,
    IReadOnlyList<CollectionReconciliationComponent> Components)
{
    public decimal Difference => ShiftCollections - CashRevenue;
    public decimal ComponentsTotal => Components.Sum(c => c.Amount);
}

/// <summary>مكوّن واحد من مكونات الفرق بسطوره المسبِّبة.</summary>
public sealed record CollectionReconciliationComponent(
    string Key, IReadOnlyList<CollectionReconciliationLine> Lines)
{
    public decimal Amount => Lines.Sum(l => l.Amount);
}

/// <summary>
/// سطر مسبِّب واحد: مستند واحد بمبلغه في الفرق (بإشارته) وسبب دخوله/خروجه.
/// ReasonKey مفتاح ترجمة posting.collection_reason_*.
/// </summary>
public sealed record CollectionReconciliationLine(
    string? DocNo, DateTime Date, string? PartyName, decimal Amount,
    string? LinkedShiftCode, string? CountedShiftCodes, string ReasonKey);

/// <summary>مفاتيح مكونات الفرق السبعة بترتيب العرض.</summary>
public static class CollectionReconciliationKeys
{
    /// <summary>إيصالات محسوبة في الشفتات المعروضة وغير مرتبطة بشفت مقفول داخل الفترة.</summary>
    public const string InDisplayedNotClosed = "in_displayed_not_closed";
    /// <summary>إيصالات مرتبطة بشفت مقفول داخل الفترة وخارج نوافذ الشفتات المعروضة.</summary>
    public const string InClosedNotDisplayed = "in_closed_not_displayed";
    /// <summary>تكرار الإيصال بين شفتات معروضة متداخلة.</summary>
    public const string Duplicate = "duplicate";
    /// <summary>تسويات العملاء.</summary>
    public const string CustomerSettlements = "customer_settlements";
    /// <summary>تسويات الدكتور الخارجي.</summary>
    public const string DoctorSettlements = "doctor_settlements";
    /// <summary>جلسات الموظفين.</summary>
    public const string EmployeeSessions = "employee_sessions";
    /// <summary>التحميلات على موظف/حساب.</summary>
    public const string Charges = "charges";

    public static readonly string[] All =
    [
        InDisplayedNotClosed, InClosedNotDisplayed, Duplicate,
        CustomerSettlements, DoctorSettlements, EmployeeSessions, Charges
    ];
}
