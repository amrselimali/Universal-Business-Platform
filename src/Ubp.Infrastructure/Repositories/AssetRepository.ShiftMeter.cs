using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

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
              AND (@canViewSenior OR NOT e.is_senior_management)
              AND ((e.branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id))
                   OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id AND eb.branch_id = @branchId))
              AND (EXISTS (SELECT 1 FROM attendance_daily a
                           WHERE a.employee_id = e.id AND a.work_date = @day)
                   OR EXISTS (SELECT 1 FROM attendance_shift_assignments sa
                              WHERE sa.employee_id = e.id
                                AND sa.effective_from <= @day
                                AND (sa.effective_to IS NULL OR sa.effective_to >= @day)))
            ORDER BY e.code
            """, new { branchId = shift.BranchId, day, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
        if (onDuty.Count > 0) return onDuty;

        // لا حضور/تكليفات مسجّلة لهذا اليوم ⇒ كل موظفي الفرع النشطين.
        return (await connection.QueryAsync<Employee>(new CommandDefinition($"""
            SELECT {columns}
            FROM employees e
            WHERE e.is_active AND (@canViewSenior OR NOT e.is_senior_management)
              AND ((e.branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id))
                   OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id AND eb.branch_id = @branchId))
            ORDER BY e.code
            """, new { branchId = shift.BranchId, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
    }

    /// <summary>تسوية فرق الشفت المسجَّلة لهذا الأصل (إن وُجدت) — 0231.</summary>
    public async Task<AssetMeterAdjustment?> GetShiftAdjustmentAsync(Guid shiftId, Guid assetId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<AssetMeterAdjustment>(new CommandDefinition("""
            SELECT a.id AS Id, a.asset_id AS AssetId, a.adjusted_at AS AdjustedAt,
                   a.units AS Units, a.note AS Note, a.charge_type AS ChargeType,
                   a.employee_id AS EmployeeId,
                   CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا' ELSE emp.name_ar END AS EmployeeName,
                   a.account_id AS AccountId,
                   a.unit_price AS UnitPrice, a.total_amount AS TotalAmount,
                   a.journal_entry_id AS JournalEntryId, a.shift_id AS ShiftId,
                   a.source AS Source, COALESCE(e.status, 'posted') AS EntryStatus,
                   a.created_at AS CreatedAt
            FROM asset_meter_adjustments a
            LEFT JOIN journal_entries e ON e.id = a.journal_entry_id
            LEFT JOIN employees emp ON emp.id = a.employee_id
            WHERE a.shift_id = @shiftId AND a.asset_id = @assetId
            """, new { shiftId, assetId, canViewSenior = CanViewSenior },
            cancellationToken: ct));
        return rows.FirstOrDefault();
    }

    /// <summary>تسويات فرق الشفت المسجَّلة لهذا الجهاز (للتعبئة/التعديل) — 0233.</summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> ListShiftAdjustmentsAsync(Guid shiftId,
        Guid assetId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<AssetMeterAdjustment>(new CommandDefinition("""
            SELECT a.id AS Id, a.asset_id AS AssetId, a.adjusted_at AS AdjustedAt,
                   a.units AS Units, a.note AS Note, a.charge_type AS ChargeType,
                   a.employee_id AS EmployeeId,
                   CASE WHEN emp.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا' ELSE emp.name_ar END AS EmployeeName,
                   a.account_id AS AccountId,
                   a.unit_price AS UnitPrice, a.total_amount AS TotalAmount,
                   a.journal_entry_id AS JournalEntryId, a.shift_id AS ShiftId,
                   a.source AS Source, COALESCE(e.status, 'posted') AS EntryStatus,
                   a.created_at AS CreatedAt
            FROM asset_meter_adjustments a
            LEFT JOIN journal_entries e ON e.id = a.journal_entry_id
            LEFT JOIN employees emp ON emp.id = a.employee_id
            WHERE a.shift_id = @shiftId AND a.asset_id = @assetId
            ORDER BY a.created_at
            """, new { shiftId, assetId, canViewSenior = CanViewSenior },
            cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// حفظ **توزيع فرق العدّاد على عدة موظفين**: كل موظف تسوية مستقلة (الكمية فقط، بسعر وحدة
    /// الأصل)، وقيدها مسودة/مرحّل بنفس قاعدة الشفت، وتُحذف التسويات المسودة التي أُزيلت — 0233.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> SaveShiftAllocationsAsync(
        ShiftMeterAllocationInput input, Guid userId, CancellationToken ct = default)
    {
        if (input.ShiftId == Guid.Empty || input.AssetId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.UnitPrice <= 0)
            throw new ValidationAppException("validation.meter_adjustment_price");
        if (input.Allocations.Count == 0)
            throw new ValidationAppException("validation.meter_allocation_required");
        // كل سطر: موظف محدد، أو صيانة الجهاز بلا موظف (0309) — وسطر صيانة واحد على الأكثر.
        if (input.Allocations.Any(a => a.Units == 0
                || (a.ChargeType == MeterAdjustmentChargeTypes.Maintenance
                    ? a.EmployeeId is not null
                    : a.ChargeType != MeterAdjustmentChargeTypes.Employee
                      || a.EmployeeId is null || a.EmployeeId == Guid.Empty)))
            throw new ValidationAppException("validation.required_fields");
        if (input.Allocations.Where(a => a.EmployeeId is not null)
                .Select(a => a.EmployeeId).Distinct().Count()
            != input.Allocations.Count(a => a.EmployeeId is not null)
            || input.Allocations.Count(a =>
                a.ChargeType == MeterAdjustmentChargeTypes.Maintenance) > 1)
            throw new ValidationAppException("validation.meter_allocation_duplicate");
        if (input.Allocations.Sum(a => Math.Abs(a.Units)) > Math.Abs(input.Difference) + 0.005m)
            throw new ValidationAppException("validation.meter_allocation_over_difference");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var asset = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Code)>(
            new CommandDefinition("SELECT id, code FROM fixed_assets WHERE id = @id",
                new { id = input.AssetId }, tx, cancellationToken: ct));
        if (asset.Id == Guid.Empty) throw new NotFoundAppException();

        var shiftBranch = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT branch_id FROM cashier_shifts WHERE id = @id",
            new { id = input.ShiftId }, tx, cancellationToken: ct));
        if (shiftBranch is null || shiftBranch == Guid.Empty)
            throw new ValidationAppException("validation.branch_required");

        var existing = (await connection.QueryAsync<(Guid Id, Guid? EmployeeId, Guid? EntryId,
            string? Status, string? ChargeType)>(new CommandDefinition("""
                SELECT a.id, a.employee_id, a.journal_entry_id, e.status, a.charge_type
                FROM asset_meter_adjustments a
                LEFT JOIN journal_entries e ON e.id = a.journal_entry_id
                WHERE a.shift_id = @shiftId AND a.asset_id = @assetId
                FOR UPDATE OF a
                """, new { shiftId = input.ShiftId, assetId = input.AssetId }, tx,
                cancellationToken: ct))).ToList();

        var note = string.IsNullOrWhiteSpace(input.Note)
            ? $"تسوية فرق عدّاد {asset.Code}"
            : input.Note.Trim();
        // 12.2: التحميل على موظف يرحَّل على الافتراضي employee_penalties لا على حساب علاجه،
        // وصيانة الجهاز (0309) افتراضيًا على حساب إيرادات تسويات عدادات الأجهزة.
        var penaltiesAccount = await DefaultPostingAccountAsync(connection, tx,
            PostingKeys.EmployeePenalties, ct);
        if (penaltiesAccount is null && input.Allocations.Any(a =>
                a.ChargeType == MeterAdjustmentChargeTypes.Employee))
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.EmployeePenalties, ["module"] = "assets" });
        var maintenanceAccount = await DefaultPostingAccountAsync(connection, tx,
                                     PostingKeys.MeterAdjustmentRevenue, ct)
                                 ?? await DefaultPostingAccountAsync(connection, tx,
                                     PostingKeys.SalesRevenue, ct);
        if (maintenanceAccount is null && input.Allocations.Any(a =>
                a.ChargeType == MeterAdjustmentChargeTypes.Maintenance))
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                { ["key"] = PostingKeys.MeterAdjustmentRevenue, ["module"] = "assets" });
        var results = new List<AssetMeterAdjustment>();
        foreach (var allocation in input.Allocations)
        {
            var isMaintenance =
                allocation.ChargeType == MeterAdjustmentChargeTypes.Maintenance;
            if (!isMaintenance)
            {
                var employeeActive = await connection.ExecuteScalarAsync<bool>(
                    new CommandDefinition(
                        "SELECT EXISTS (SELECT 1 FROM employees WHERE id = @id AND is_active)",
                        new { id = allocation.EmployeeId }, tx, cancellationToken: ct));
                if (!employeeActive)
                    throw new ValidationAppException("validation.required_fields");
            }
            var chargeAccount = isMaintenance ? maintenanceAccount!.Value
                : penaltiesAccount!.Value;

            var current = existing.FirstOrDefault(row => isMaintenance
                ? row.ChargeType == MeterAdjustmentChargeTypes.Maintenance
                : row.EmployeeId == allocation.EmployeeId);
            if (current.Status == "posted")
                throw new ValidationAppException("validation.shift_meter_adjustment_posted");
            if (current.EntryId is { } oldEntry)
                await DeleteDraftEntryAsync(connection, tx, oldEntry, ct);

            var adjustmentId = current.Id == Guid.Empty ? Guid.CreateVersion7() : current.Id;
            var entryInput = new AssetMeterAdjustmentInput
            {
                AssetId = input.AssetId, AdjustedAt = input.AdjustedAt, Units = allocation.Units,
                Note = note, ChargeType = allocation.ChargeType,
                EmployeeId = allocation.EmployeeId, AccountId = chargeAccount,
                UnitPrice = input.UnitPrice,
                ShiftId = input.ShiftId, Source = MeterAdjustmentSources.Shift
            };
            var total = entryInput.TotalAmount;
            var entryId = await PostMeterAdjustmentEntryAsync(connection, tx, shiftBranch.Value,
                asset.Code, entryInput, adjustmentId, chargeAccount, total, userId, ct);
            var deferred = await DeferOrPostAsync(connection, tx, shiftBranch.Value,
                input.ShiftId, entryId, userId, ct);
            var status = deferred ? "draft" : "posted";

            var adjustedAt = input.AdjustedAt.Date.AddHours(12);
            if (current.Id == Guid.Empty)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO asset_meter_adjustments
                        (id, asset_id, adjusted_at, units, note, created_by, charge_type,
                         employee_id, account_id, unit_price, total_amount, journal_entry_id,
                         shift_id, source)
                    VALUES (@id, @assetId, @adjustedAt, @units, @note, @userId, @chargeType,
                            @employeeId, @accountId, @unitPrice, @total, @entryId, @shiftId,
                            'SHIFT')
                    """, new
                {
                    id = adjustmentId, assetId = input.AssetId, adjustedAt,
                    units = allocation.Units, note, userId,
                    chargeType = allocation.ChargeType,
                    employeeId = allocation.EmployeeId, accountId = chargeAccount,
                    unitPrice = input.UnitPrice, total, entryId, shiftId = input.ShiftId
                }, tx, cancellationToken: ct));
            }
            else
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE asset_meter_adjustments
                    SET adjusted_at = @adjustedAt, units = @units, note = @note,
                        charge_type = @chargeType,
                        employee_id = @employeeId, account_id = @accountId,
                        unit_price = @unitPrice, total_amount = @total,
                        journal_entry_id = @entryId
                    WHERE id = @id
                    """, new
                {
                    id = adjustmentId, adjustedAt, units = allocation.Units, note,
                    chargeType = allocation.ChargeType,
                    employeeId = allocation.EmployeeId, accountId = chargeAccount,
                    unitPrice = input.UnitPrice, total, entryId
                }, tx, cancellationToken: ct));
            }

            results.Add(new AssetMeterAdjustment
            {
                Id = adjustmentId, AssetId = input.AssetId,
                AdjustedAt = new DateTimeOffset(adjustedAt), Units = allocation.Units,
                Note = note, ChargeType = allocation.ChargeType,
                EmployeeId = allocation.EmployeeId, AccountId = chargeAccount,
                UnitPrice = input.UnitPrice, TotalAmount = total, JournalEntryId = entryId,
                EntryStatus = status, ShiftId = input.ShiftId,
                Source = MeterAdjustmentSources.Shift, CreatedAt = DateTimeOffset.UtcNow
            });
        }

        // حذف التسويات المسودة التي أُزيلت من التوزيع (المرحّلة تُرفض لتجنّب فرق).
        foreach (var row in existing.Where(row => input.Allocations.All(a =>
                     row.ChargeType == MeterAdjustmentChargeTypes.Maintenance
                         ? a.ChargeType != MeterAdjustmentChargeTypes.Maintenance
                         : a.EmployeeId != row.EmployeeId)))
        {
            if (row.Status == "posted")
                throw new ValidationAppException("validation.shift_meter_adjustment_posted");
            if (row.EntryId is { } staleEntry)
                await DeleteDraftEntryAsync(connection, tx, staleEntry, ct);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM asset_meter_adjustments WHERE id = @id", new { id = row.Id }, tx,
                cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return results;

    }
}
