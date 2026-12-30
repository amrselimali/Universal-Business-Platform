using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Core.Contracts;

/// <summary>واجهة الفروع — عقد في Core.</summary>
public interface IBranchRepository
{
    Task<PagedResult<Branch>> ListAsync(PageRequest request, short scope, Guid actorId,
        IReadOnlyCollection<Guid> branchIds, bool isAdmin, CancellationToken ct = default);
    Task<IReadOnlyList<Branch>> ListOptionsAsync(IReadOnlyCollection<Guid> branchIds, bool isAdmin,
        CancellationToken ct = default);
    /// <summary>كل الفروع النشطة في الشركة (بدون قصر نطاق المستخدم) — لاختيار فرع التحويل.</summary>
    Task<IReadOnlyList<Branch>> ListAllActiveAsync(CancellationToken ct = default);
    Task<Branch?> GetAsync(Guid id, CancellationToken ct = default);
    Task<Branch> CreateAsync(BranchInput input, CancellationToken ct = default);
    Task<Branch?> UpdateAsync(Guid id, int version, BranchInput input, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<Branch?> SetActiveAsync(Guid id, bool isActive, CancellationToken ct = default);
    Task<(int Users, int Warehouses)> CountLinksAsync(Guid id, CancellationToken ct = default);
    /// <summary>الفرع المربوط بهذا الحساب الجاري إن وُجد، عدا فرع مستثنى — 0378.</summary>
    Task<Branch?> FindByCurrentAccountAsync(Guid accountId, Guid? excludeBranchId = null,
        CancellationToken ct = default);
}
