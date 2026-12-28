using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// توزيع على الفروع — 0371: صلاحية مستقلة على شاشة مصدر المستند
/// (السلف للسلفة/الجزاء، مصروفات التشغيل للمصروف)، ونطاق فروع الأصل
/// والهدف معاً، وحارس إدارة عليا على موظفي التحميل على المرتب.
/// </summary>
public sealed class BranchDistributionService
{
    private readonly IBranchDistributionRepository _repo;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;

    public BranchDistributionService(IBranchDistributionRepository repo,
        PermissionService permissions, AuditService audit,
        SeniorVisibilityGuard? seniorGuard = null)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
        _seniorGuard = seniorGuard;
    }

    private static string ScreenFor(string sourceType) =>
        sourceType == BranchDistributionSources.Expense
            ? ScreenCodes.OperatingExpenses
            : ScreenCodes.PayrollLoans;

    public async Task<BranchDistributionPreview> PreviewAsync(ActorContext actor,
        string sourceType, Guid sourceId, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenFor(sourceType),
                ActionCodes.BranchDistribution, ct))
            throw new ForbiddenException();
        var preview = await _repo.PreviewAsync(sourceType, sourceId, ct);
        BranchScope.Ensure(actor, preview.SourceBranchId);
        return preview;
    }

    public async Task<BranchDistributionResult> ExecuteAsync(ActorContext actor,
        BranchDistributionInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenFor(input.SourceType),
            ActionCodes.BranchDistribution, ct: ct);
        foreach (var branchId in input.Lines.Select(l => l.BranchId).Distinct())
            BranchScope.Ensure(actor, branchId);
        if (_seniorGuard is not null)
            foreach (var line in input.Lines.Where(l =>
                         l.ChargeType == BranchDistributionChargeTypes.Payroll
                         && l.EmployeeId is not null))
                await _seniorGuard.EnsureVisibleAsync(actor, line.EmployeeId!.Value, ct: ct);

        // نطاق فرع الأصل يُفحص من المعاينة قبل أي كتابة.
        var preview = await _repo.PreviewAsync(input.SourceType, input.SourceId, ct);
        BranchScope.Ensure(actor, preview.SourceBranchId);

        var result = await _repo.ExecuteAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "branch_distributions", result.Id.ToString(),
            "INSERT", null, new
            {
                result.DocNo, result.SourceType, result.SourceId, result.SourceBranchId,
                result.TotalAmount, result.RemainingAmount,
                Lines = input.Lines.Select(l => new
                    { l.BranchId, l.Amount, l.ChargeType, l.AccountId, l.EmployeeId })
            }, ct);
        return result;
    }
}
