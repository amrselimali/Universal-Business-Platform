using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>
    /// إيصالات القبض المسودة التي تُرحَّل عند «اعتماد المراجعة»، مع اعتماد السندات المسودة
    /// التي أُنشئت خلال الشفت بدون ربط (`shift_id = NULL`).
    /// </summary>
    Task<IReadOnlyList<Guid>> AdoptAndListDraftReceiptIdsForShiftAsync(Guid shiftId,
        CancellationToken ct = default);

    /// <summary>
    /// إصلاح/شبكة أمان: ترحيل المسودات المتبقية على كل شفتات الفرع التي تم اعتماد مراجعتها (0221).
    /// </summary>
    Task<int> PostLeftoverDraftsAsync(Guid branchId, Guid userId,
        CancellationToken ct = default);

    /// <summary>جيل لقطة مراجعة جديد بعد إضافة عملية فائتة (0380).</summary>
    Task RefreshReviewEditSnapshotAsync(Guid shiftId, string reason,
        Guid userId, CancellationToken ct = default);
}
