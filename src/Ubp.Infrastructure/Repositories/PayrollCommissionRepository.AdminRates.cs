using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// جزء نسب الإدارة على تحصيل الفرع (0291): سطر لكل (موظف، فرع)، بلا حد لعدد
/// المديرين على الفرع، وكل سطر مستقل بنسبته.
/// </summary>
public sealed partial class PayrollCommissionRepository
{
    public async Task<IReadOnlyList<PayrollBranchAdminRate>> ListBranchAdminRatesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollBranchAdminRate>(
            new CommandDefinition("""
                SELECT r.id AS Id, r.employee_id AS EmployeeId, e.code AS EmployeeCode,
                       e.name_ar AS EmployeeNameAr, r.branch_id AS BranchId,
                       b.code AS BranchCode, b.name_ar AS BranchNameAr,
                       r.percent AS Percent, r.is_active AS IsActive,
                       r.effective_from AS EffectiveFrom
                FROM payroll_branch_admin_rates r
                JOIN employees e ON e.id = r.employee_id
                JOIN branches b ON b.id = r.branch_id
                ORDER BY b.code, ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
                """, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SaveBranchAdminRateAsync(PayrollBranchAdminRate rate,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // سطر واحد لكل (موظف، فرع): الحفظ على نفس المفتاح تحديث موضعي.
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_branch_admin_rates
                (id, employee_id, branch_id, percent, is_active, effective_from,
                 created_by, updated_by, updated_at)
            VALUES (@id, @EmployeeId, @BranchId, @Percent, @IsActive, @EffectiveFrom,
                    @userId, @userId, now())
            ON CONFLICT (employee_id, branch_id) DO UPDATE SET
                percent = EXCLUDED.percent, is_active = EXCLUDED.is_active,
                effective_from = EXCLUDED.effective_from,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            RETURNING id
            """, new
        {
            id = rate.Id == Guid.Empty ? Guid.CreateVersion7() : rate.Id,
            rate.EmployeeId, rate.BranchId, rate.Percent, rate.IsActive,
            rate.EffectiveFrom, userId
        }, cancellationToken: ct));
    }

    public async Task<bool> DeleteBranchAdminRateAsync(Guid id,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_branch_admin_rates WHERE id = @id",
            new { id }, cancellationToken: ct));
        return rows > 0;
    }

    /// <summary>
    /// نسبة الإدارة الفعالة: صفر لمن لا سجل له أو سجله معطّل أو لم يسر بعد،
    /// وإلا نسبة سطره على فرعه — إعداد يُحقن في المدخلات لا مصدر بيانات (0291).
    /// </summary>
    public async Task<decimal> BranchAdminPercentAsync(Guid employeeId, Guid branchId,
        DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE((
                SELECT r.percent FROM payroll_branch_admin_rates r
                WHERE r.employee_id = @employeeId
                  AND r.branch_id = @branchId
                  AND r.is_active
                  AND (r.effective_from IS NULL OR r.effective_from <= @asOf)
                ORDER BY r.effective_from DESC NULLS LAST
                LIMIT 1), 0)
            """, new { employeeId, branchId, asOf }, cancellationToken: ct));
    }
}
