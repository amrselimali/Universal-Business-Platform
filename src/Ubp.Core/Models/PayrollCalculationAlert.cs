namespace Ubp.Core.Models;

/// <summary>
/// تنبيه نصي يضيفه صاحب المشروع بنفسه ويفعّله/يعطّله من إعداد المرتبات
/// (0364). فرع فارغ يعني الشركة كلها فيظهر في أي دورة؛ وفرع معين يعني
/// يظهر فقط لو الفرع ضمن فروع دورة الاحتساب، في تاب «تنبيهاتي» بملاحظات
/// الدورة عند كل احتساب وإعادة احتساب ما دام مفعّلاً.
/// </summary>
public sealed class PayrollCalculationAlert
{
    public Guid Id { get; set; }
    public string Message { get; set; } = "";
    /// <summary>فارغ = الشركة كلها؛ معين = فرع واحد فقط.</summary>
    public Guid? BranchId { get; set; }
    public string? BranchNameAr { get; set; }
    public string? BranchNameEn { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
}
