using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تسويات فروق عدادات الأجهزة من **تقرير الشفت** (0231): موظفو دوام يوم الشفت، والتسوية القائمة
/// لكل (شفت، أصل). الإنشاء/التعديل يتم عبر <see cref="AddAdjustmentAsync"/> مع ShiftId.
/// </summary>
public sealed partial class AssetRepository
{
    /// <summary>
    /// موظفو **دوام يوم الشفت**: من لهم حضور في `attendance_daily` أو تكليف شفت يغطي اليوم
    /// (في فرع الشفت، والموظفون على مستوى الشركة). إن لم تكن هناك بيانات حضور إطلاقًا لهذا
    /// اليوم يُعاد كل الموظفين النشطين في الفرع حتى تبقى التسوية ممكنة.
    /// </summary>
    public async Task<IReadOnlyList<Employee>> ListShiftDayEmployeesAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var shift = await connection.QuerySingleOrDefaultAsync<(Guid BranchId, DateTimeOffset OpenedAt)>(
            new CommandDefinition("SELECT branch_id, opened_at FROM cashier_shifts WHERE id = @id",
                new { id = shiftId }, cancellationToken: ct));
        if (shift.BranchId == Guid.Empty) return Array.Empty<Employee>();

        var day = shift.OpenedAt.ToLocalTime().Date;
        const string columns = """
            e.id AS Id, e.code AS Code, e.name_ar AS NameAr, e.name_en AS NameEn,
            e.treatment_account_id AS TreatmentAccountId, e.branch_id AS BranchId
            """;
        var onDuty = (await connection.QueryAsync<Employee>(new CommandDefinition($"""
            SELECT DISTINCT {columns}
            FROM employees e
            WHERE e.is_active
              AND (e.branch_id = @branchId OR e.branch_id IS NULL)
              AND (EXISTS (SELECT 1 FROM attendance_daily a
                           WHERE a.employee_id = e.id AND a.work_date = @day)
                   OR EXISTS (SELECT 1 FROM attendance_shift_assignments sa
                              WHERE sa.employee_id = e.id
                                AND sa.effective_from <= @day
                                AND (sa.effective_to IS NULL OR sa.effective_to >= @day)))
            ORDER BY e.code
            """, new { branchId = shift.BranchId, day }, cancellationToken: ct))).ToList();
        if (onDuty.Count > 0) return onDuty;

        // لا حضور/تكليفات مسجّلة لهذا اليوم ⇒ كل موظفي الفرع النشطين.
        return (await connection.QueryAsync<Employee>(new CommandDefinition($"""
            SELECT {columns}
            FROM employees e
            WHERE e.is_active AND (e.branch_id = @branchId OR e.branch_id IS NULL)
            ORDER BY e.code
            """, new { branchId = shift.BranchId }, cancellationToken: ct))).ToList();
    }

    /// <summary>تسوية فرق الشفت المسجَّلة لهذا الأصل (إن وُجدت) — 0231.</summary>
    public async Task<AssetMeterAdjustment?> GetShiftAdjustmentAsync(Guid shiftId, Guid assetId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterAdjustment>(new CommandDefinition("""
            SELECT a.id AS Id, a.asset_id AS AssetId, a.adjusted_at AS AdjustedAt,
                   a.units AS Units, a.note AS Note, a.charge_type AS ChargeType,
                   a.employee_id AS EmployeeId, a.account_id AS AccountId,
                   a.unit_price AS UnitPrice, a.total_amount AS TotalAmount,
                   a.journal_entry_id AS JournalEntryId, a.shift_id AS ShiftId,
                   a.source AS Source, COALESCE(e.status, 'posted') AS EntryStatus,
                   a.created_at AS CreatedAt
            FROM asset_meter_adjustments a
            LEFT JOIN journal_entries e ON e.id = a.journal_entry_id
            WHERE a.shift_id = @shiftId AND a.asset_id = @assetId
            """, new { shiftId, assetId }, cancellationToken: ct));
        return rows.FirstOrDefault();
    }
}
