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
        var branches = (await connection.QueryAsync<(Guid Id, string NameAr)>(
            new CommandDefinition("""
                SELECT id AS Id, name_ar AS NameAr FROM branches
                WHERE is_active
                  AND (cardinality(@branchIds) = 0 OR id = ANY(@branchIds))
                ORDER BY name_ar
                """, new { branchIds }, cancellationToken: ct))).ToList();

        var result = new List<BranchCashAvailability>();
        foreach (var branch in branches)
        {
            var treasuries = (await connection.QueryAsync<(Guid Id, string Code,
                string NameAr, bool IsCompanyWide)>(new CommandDefinition("""
                SELECT t.id AS Id, t.code AS Code, t.name_ar AS NameAr,
                       t.is_company_wide AS IsCompanyWide
                FROM treasuries t
                WHERE t.is_active
                  AND (t.is_company_wide OR t.branch_id = @branchId
                       OR EXISTS (SELECT 1 FROM treasury_branches tb
                                  WHERE tb.treasury_id = t.id
                                    AND tb.branch_id = @branchId))
                ORDER BY t.is_company_wide DESC, t.code
                """, new { branchId = branch.Id }, cancellationToken: ct))).ToList();

            var checks = new List<TreasuryCashAvailability>();
            foreach (var treasury in treasuries)
            {
                var check = await OperatingExpenseRepository.CashAvailableBreakdownAsync(
                    connection, null, treasury.Id, branch.Id, null, ct);
                check.TreasuryCode = treasury.Code;
                check.TreasuryName = treasury.NameAr;
                check.IsCompanyWide = treasury.IsCompanyWide;
                // آخر عد نقدي في شفت مقفول لنفس الخزينة والفرع، وفرقه
                // عن آخر المدة يشتق منه في النموذج؛ بلا عدّ يبقى null.
                var lastCount = await OperatingExpenseRepository
                    .LastCountedCashAsync(connection, treasury.Id, branch.Id, ct);
                check.LastCountedCash = lastCount?.CountedCash;
                check.LastCountedAt = lastCount?.ClosedAt;
                check.LastCountedShiftCode = lastCount?.ShiftCode ?? "";
                checks.Add(check);
            }

            result.Add(new BranchCashAvailability
            {
                BranchId = branch.Id, BranchName = branch.NameAr, Treasuries = checks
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
