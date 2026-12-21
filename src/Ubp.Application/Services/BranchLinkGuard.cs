using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// حارس ربط الفروع المتعددة — 0327. تنفيذ/موعد/جلسة موظف/تحميل في
/// فرع غير مرتبط بالموظف يُرفض من السيرفر، لا من القائمة فقط.
/// موظف الشركة بلا فرع أساسي وبلا روابط مرتبط بكل الفروع كما كان.
/// </summary>
public sealed class BranchLinkGuard
{
    private readonly IEmployeeRepository _employees;

    public BranchLinkGuard(IEmployeeRepository employees) => _employees = employees;

    public async Task EnsureEmployeeLinkedAsync(Guid? employeeId, Guid branchId,
        CancellationToken ct = default)
    {
        if (employeeId is not { } id || id == Guid.Empty || branchId == Guid.Empty)
            return;
        if (!await _employees.IsLinkedToBranchAsync(id, branchId, ct))
            throw new ValidationAppException("validation.employee_branch_not_linked");
    }

    /// <summary>إلغاء ربط فرع له مواعيد مستقبلية/دوام قادم يُمنع — 0327.</summary>
    public async Task EnsureUnlinkAllowedAsync(Guid employeeId,
        IEnumerable<Guid> removedBranchIds, CancellationToken ct = default)
    {
        foreach (var branchId in removedBranchIds)
            if (await _employees.HasFutureBranchCommitmentsAsync(
                    employeeId, branchId, ct))
                throw new ValidationAppException("validation.branch_unlink_blocked");
    }
}
