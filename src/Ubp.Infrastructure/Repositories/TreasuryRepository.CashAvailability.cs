using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

public partial interface ITreasuryRepository
{
    /// <summary>
    /// فحص النقدية المتاحة لكل فرع على حدة (مصفوفة فارغة = كل الفروع):
    /// كل خزينة نشطة ظاهرة للفرع برقم حارس الخزينة نفسه مفصّلاً داخل
    /// هذا الفرع وحده، فالخزينة المشتركة لا تجمع فروعها في رقم واحد.
    /// </summary>
    Task<IReadOnlyList<BranchCashAvailability>> CashAvailabilityAsync(Guid[] branchIds,
        CancellationToken ct = default);

    /// <summary>
    /// تفصيل رقم مضغوط من فحص النقدية المتاحة لخزينة داخل فرع:
    /// مستنداته سطراً سطراً بنفس حساب حارس الخزينة، ومجموعها يقفل
    /// على الرقم المضغوط. null إن لم تكن الخزينة ظاهرة للفرع أو
    /// تغيّرت حالة الشفت فلم يعد المكوّن موجوداً.
    /// </summary>
    Task<CashAvailabilityDetail?> CashAvailabilityDetailAsync(Guid branchId,
        Guid treasuryId, string componentKey, CancellationToken ct = default);
}

public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<BranchCashAvailability>> CashAvailabilityAsync(
        Guid[] branchIds, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // الفروع وخزائنها وآخر عد لكل زوج (فرع، خزينة) باستعلامين
        // للقائمة كلها (0347) بدل استعلامين لكل فرع وخزينة؛ الترتيب
        // والقيم كما كانت تماماً، وحساب المتاح نفسه لكل خزينة وفرع.
        var pairs = (await connection.QueryAsync<(Guid BranchId, string BranchName,
            Guid? TreasuryId, string? Code, string? NameAr,
            bool IsCompanyWide)>(new CommandDefinition("""
                SELECT b.id AS BranchId, b.name_ar AS BranchName,
                       t.id AS TreasuryId, t.code AS Code, t.name_ar AS NameAr,
                       COALESCE(t.is_company_wide, false) AS IsCompanyWide
                FROM branches b
                LEFT JOIN treasuries t ON t.is_active AND NOT t.payroll_only
                  AND (t.is_company_wide OR t.branch_id = b.id
                       OR EXISTS (SELECT 1 FROM treasury_branches tb
                                  WHERE tb.treasury_id = t.id
                                    AND tb.branch_id = b.id))
                WHERE b.is_active
                  AND (cardinality(@branchIds) = 0 OR b.id = ANY(@branchIds))
                ORDER BY b.name_ar, t.is_company_wide DESC, t.code
                """, new { branchIds }, cancellationToken: ct))).ToList();

        var lastCounts = (await connection.QueryAsync<(Guid BranchId,
            Guid TreasuryId, decimal CountedCash, DateTimeOffset? ClosedAt,
            string ShiftCode)>(new CommandDefinition("""
                SELECT DISTINCT ON (p.branch_id, c.treasury_id)
                       p.branch_id AS BranchId, c.treasury_id AS TreasuryId,
                       c.counted_cash AS CountedCash, p.closed_at AS ClosedAt,
                       p.code AS ShiftCode
                FROM shift_cash_counts c
                JOIN cashier_shifts p ON p.id = c.shift_id
                WHERE p.status = 'closed' AND c.counted_cash IS NOT NULL
                  AND (cardinality(@branchIds) = 0
                       OR p.branch_id = ANY(@branchIds))
                ORDER BY p.branch_id, c.treasury_id,
                         p.closed_at DESC NULLS LAST
                """, new { branchIds }, cancellationToken: ct)))
            .ToDictionary(r => (r.BranchId, r.TreasuryId));

        var result = new List<BranchCashAvailability>();
        foreach (var branchGroup in pairs.GroupBy(p => (p.BranchId, p.BranchName)))
        {
            var checks = new List<TreasuryCashAvailability>();
            foreach (var treasury in branchGroup.Where(p => p.TreasuryId is not null))
            {
                var treasuryId = treasury.TreasuryId!.Value;
                var check = await OperatingExpenseRepository.CashAvailableBreakdownAsync(
                    connection, null, treasuryId, branchGroup.Key.BranchId, null, ct);
                check.TreasuryCode = treasury.Code ?? "";
                check.TreasuryName = treasury.NameAr ?? "";
                check.IsCompanyWide = treasury.IsCompanyWide;
                // آخر عد نقدي في شفت مقفول لنفس الخزينة والفرع، وفرقه
                // عن آخر المدة يشتق منه في النموذج؛ بلا عدّ يبقى null.
                var lastCount = lastCounts.GetValueOrDefault(
                    (branchGroup.Key.BranchId, treasuryId));
                check.LastCountedCash = lastCount.TreasuryId == Guid.Empty
                    ? null : lastCount.CountedCash;
                check.LastCountedAt = lastCount.ClosedAt;
                check.LastCountedShiftCode = lastCount.ShiftCode ?? "";
                checks.Add(check);
            }

            result.Add(new BranchCashAvailability
            {
                BranchId = branchGroup.Key.BranchId,
                BranchName = branchGroup.Key.BranchName, Treasuries = checks
            });
        }
        return result;
    }

    public async Task<CashAvailabilityDetail?> CashAvailabilityDetailAsync(
        Guid branchId, Guid treasuryId, string componentKey,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await OperatingExpenseRepository.CashAvailabilityDetailAsync(
            connection, branchId, treasuryId, componentKey, ct, CanViewSenior);
    }
}
