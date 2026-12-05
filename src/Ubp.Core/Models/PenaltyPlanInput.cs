namespace Ubp.Core.Models;

/// <summary>طلب إنشاء خطة تقسيط لجزاء — يطابق EmployeeAdvancePlanInput حرفياً + SourceLineId — 0240.</summary>
public sealed class PenaltyPlanInput
{
    public Guid PenaltyId { get; set; }
    /// <summary>سطر قيد الجزاء — يُحلّ منه PenaltyId إن كان فارغاً.</summary>
    public Guid? SourceLineId { get; set; }
    public int Count { get; set; } = 1;
    public DateTime FirstDueDate { get; set; } = DateTime.Today;
    /// <summary>كل كم شهر قسط (1 = شهري).</summary>
    public int EveryMonths { get; set; } = 1;
    /// <summary>إجمالي المقسَّم (افتراضياً المتبقي من الجزاء).</summary>
    public decimal? TotalAmount { get; set; }
}
