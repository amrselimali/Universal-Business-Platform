namespace Ubp.Core.Security;

/// <summary>
/// سياق رؤية موظفي الإدارة العليا لنطاق الطلب/الدائرة الحالي — 0326.
/// يُحسم مرة واحدة عند بناء سياق المستخدم (أو عند أول استدعاء للحارس)
/// وتقرأه المستودعات مباشرة، فلا تحتاج كل استعلامات العرض تمرير علم.
/// الافتراضي قبل الحسم هو الإخفاء (fail-closed).
/// </summary>
public sealed class SeniorVisibilityContext
{
    public bool CanViewSeniorManagement { get; set; }
    public bool Resolved { get; set; }

    public void Resolve(bool canView)
    {
        CanViewSeniorManagement = canView;
        Resolved = true;
    }
}
