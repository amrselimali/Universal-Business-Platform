namespace Ubp.Core.Models;

/// <summary>
/// ملاحظة دورة مرتبات واحدة بنصين واضحين (0304): عربي وإنجليزي،
/// بالاسم والمبلغ والتاريخ والسبب — بلا أكواد أو صيغ تقنية في النص
/// المعروض. الكود يبقى داخلياً للتمييز والتجاوز فقط ولا يُعرض.
/// </summary>
public sealed record PayrollIssueText(string Code, string MessageAr, string MessageEn)
{
    public PayrollRunIssue ToIssue(Guid runId, string severity) => new()
    {
        Id = Guid.NewGuid(), PayrollRunId = runId, Severity = severity,
        Code = Code, Message = MessageAr, MessageEn = MessageEn
    };
}
