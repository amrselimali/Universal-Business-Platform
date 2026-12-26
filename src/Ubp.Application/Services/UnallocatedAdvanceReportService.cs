using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تقرير حصر «الدفعات المقدمة غير المخصصة» وكشف حركاتها — 0362:
/// بصلاحية مركز التقارير الحالية ونطاق فروع المستخدم وحده.
/// </summary>
public sealed class UnallocatedAdvanceReportService
{
    private readonly IUnallocatedAdvanceReportRepository _reports;
    private readonly PermissionService _permissions;

    public UnallocatedAdvanceReportService(
        IUnallocatedAdvanceReportRepository reports, PermissionService permissions)
    {
        _reports = reports; _permissions = permissions;
    }

    public async Task<IReadOnlyList<UnallocatedAdvanceReportRow>> ListAsync(
        ActorContext actor, UnallocatedAdvanceReportFilter filter,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.ReportsCenter,
            ActionCodes.View, ct: ct);
        if (filter.To < filter.From)
            throw new ValidationAppException("validation.date_range");
        var status = filter.Status is "draft" or "posted" or "reversed"
            ? filter.Status : null;
        return await _reports.ListAsync(filter.From, filter.To,
            BranchScope.Resolve(actor, filter.BranchIds).ToArray(), filter.CustomerSearch, status, ct);
    }

    public async Task<IReadOnlyList<UnallocatedAdvanceMovementRow>> MovementsAsync(
        ActorContext actor, Guid branchId, Guid customerId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.ReportsCenter,
            ActionCodes.View, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _reports.MovementsAsync(branchId, customerId, ct);
    }

}
