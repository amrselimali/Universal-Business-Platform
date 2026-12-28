using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// حجب موظفي الإدارة العليا في قراءات عرض الدورة (0326): الصفوف
/// المعروضة (نتائج/دفعات/حالة موظفين) تُستبعد منها صفوف المحجوبين
/// لمن بلا صلاحية، وأسماؤهم تُقنَّع في ملاحظات الدورة، بينما
/// إجماليات السجل تشمل مبالغهم مطابقة للصرف الفعلي مع علم تنبيه.
/// مسارات الحساب والترحيل والصرف تقرأ المستودع مباشرة فلا تُفلتر.
/// </summary>
public sealed partial class PayrollRunService
{
    /// <summary>معرّفات المحجوبين عن العارض الحالي — فارغة لمن يراهم.</summary>
    private async Task<IReadOnlySet<Guid>> HiddenEmployeeIdsAsync(CancellationToken ct)
    {
        if (_seniorContext.CanViewSeniorManagement) return new HashSet<Guid>();
        return (await _employees.ListSeniorManagementAsync(ct))
            .Select(e => e.Id).ToHashSet();
    }

    /// <summary>
    /// تقنيع أسماء/أكواد المحجوبين في نص ملاحظة محفوظة عند العرض فقط.
    /// الاسم المشترك مع موظف غير محجوب لا يُستبدل لاستحالة تمييز
    /// صاحبه في النص الحر؛ الكود الفريد يُقنَّع كما هو.
    /// </summary>
    internal static string MaskSeniorText(string? text, IReadOnlyList<Employee> senior,
        IReadOnlyCollection<string>? sharedNames = null)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        foreach (var employee in senior)
        {
            if (!string.IsNullOrWhiteSpace(employee.NameAr)
                && sharedNames?.Contains(employee.NameAr) != true)
                text = text.Replace(employee.NameAr, SeniorVisibilityGuard.MaskedNameAr,
                    StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(employee.NameEn)
                && sharedNames?.Contains(employee.NameEn) != true)
                text = text.Replace(employee.NameEn, SeniorVisibilityGuard.MaskedNameEn,
                    StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(employee.Code))
                text = text.Replace(employee.Code, SeniorVisibilityGuard.MaskedNameAr,
                    StringComparison.Ordinal);
        }
        return text;
    }

    private async Task<IReadOnlyList<PayrollRunIssue>> MaskIssuesAsync(
        IReadOnlyList<PayrollRunIssue> issues, CancellationToken ct)
    {
        if (_seniorContext.CanViewSeniorManagement || issues.Count == 0) return issues;
        var senior = await _employees.ListSeniorManagementAsync(ct);
        if (senior.Count == 0) return issues;
        var shared = await PayrollSeniorVisibility.SharedNamesAsync(_employees, ct);
        foreach (var issue in issues)
        {
            issue.Message = MaskSeniorText(issue.Message, senior, shared);
            issue.MessageEn = issue.MessageEn is null
                ? null : MaskSeniorText(issue.MessageEn, senior, shared);
            issue.Comment = issue.Comment is null
                ? null : MaskSeniorText(issue.Comment, senior, shared);
            issue.OverrideReason = issue.OverrideReason is null
                ? null : MaskSeniorText(issue.OverrideReason, senior, shared);
        }
        return issues;
    }

    /// <summary>
    /// مجاميع المحجوبين في سجل الدورة (بلا أسماء) لتُضاف لإجماليات
    /// السجل المعروضة مع تنبيه «الإجمالي يشمل موظفين محجوبين».
    /// </summary>
    public async Task<PayrollRegisterHiddenTotals> GetRegisterHiddenTotalsAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        var hidden = await HiddenEmployeeIdsAsync(ct);
        if (hidden.Count == 0) return new PayrollRegisterHiddenTotals();
        var results = (await _repository.ListResultsAsync(payrollRunId, ct))
            .Where(r => hidden.Contains(r.EmployeeId)).ToList();
        if (results.Count == 0) return new PayrollRegisterHiddenTotals();
        var hiddenResultIds = results.Select(r => r.Id).ToHashSet();
        var itemAmounts = (await _repository.ListRunResultDetailsAsync(payrollRunId, ct))
            .Where(d => hiddenResultIds.Contains(d.PayrollResultId))
            .GroupBy(d => d.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(d => d.Amount),
                StringComparer.OrdinalIgnoreCase);
        return new PayrollRegisterHiddenTotals
        {
            IncludesHiddenEmployees = true,
            NetAmount = results.Sum(r => r.NetAmount),
            ItemAmounts = itemAmounts
        };
    }
}
