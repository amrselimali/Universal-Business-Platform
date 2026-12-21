using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// جزء نسب الإدارة على تحصيل الفرع (0291): سطر لكل (موظف، فرع) بنسبة مستقلة،
/// بلا حد لعدد المديرين على الفرع، والقراءة والكتابة بصلاحية شاشة العمولات
/// مع تدقيق. مجموع نسب الفرع قد يتجاوز 100 وهو تحذير فقط لا منع.
/// </summary>
public sealed partial class PayrollCommissionService
{
    public async Task<IReadOnlyList<PayrollBranchAdminRate>> ListBranchAdminRatesAsync(
        CancellationToken ct = default)
    {
        var rows = await _repo.ListBranchAdminRatesAsync(ct);
        var hidden = await HiddenIdsAsync(ct);
        return hidden.Count == 0 ? rows
            : rows.Where(r => !hidden.Contains(r.EmployeeId)).ToList();
    }

    public async Task<Guid> SaveBranchAdminRateAsync(PayrollBranchAdminRate rate,
        ActorContext actor, CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        await EnsureNotHiddenAsync(actor, rate.EmployeeId, ct);
        // لا سقف على نسبة المدير الواحد ولا على عدد المديرين: كل سطر مستقل،
        // وتجاوز مجموع نسب الفرع 100 تحذير في الشاشة لا منع هنا (0291).
        if (rate.EmployeeId == Guid.Empty || rate.BranchId == Guid.Empty
            || rate.Percent < 0)
            throw new ValidationAppException("validation.payroll_branch_admin_rate");
        var id = await _repo.SaveBranchAdminRateAsync(rate, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_branch_admin_rates", id.ToString(),
            "SAVE", null, new
            {
                employee_id = rate.EmployeeId, branch_id = rate.BranchId,
                percent = rate.Percent, active = rate.IsActive,
                effective_from = rate.EffectiveFrom
            }, ct);
        return id;
    }

    public async Task DeleteBranchAdminRateAsync(Guid id, ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireEditAsync(actor, ct);
        var existing = (await _repo.ListBranchAdminRatesAsync(ct))
            .FirstOrDefault(r => r.Id == id);
        if (existing is not null)
            await EnsureNotHiddenAsync(actor, existing.EmployeeId, ct);
        if (!await _repo.DeleteBranchAdminRateAsync(id, ct))
            throw new ValidationAppException("validation.not_found");
        await _audit.WriteAsync(actor, "payroll_branch_admin_rates", id.ToString(),
            "DELETE", null, new { id }, ct);
    }

    /// <summary>ملخص لكل فرع: عدد النسب ومجموعها — للتحذير عند تجاوز 100 (0291).</summary>
    public async Task<IReadOnlyList<PayrollBranchAdminRateSummary>> BranchAdminRateSummariesAsync(
        CancellationToken ct = default)
    {
        var rates = await ListBranchAdminRatesAsync(ct);
        return rates.Where(x => x.IsActive)
            .GroupBy(x => x.BranchId)
            .Select(g => new PayrollBranchAdminRateSummary(g.Key, g.Count(),
                g.Sum(x => x.Percent)))
            .OrderByDescending(x => x.TotalPercent)
            .ToList();
    }
}
