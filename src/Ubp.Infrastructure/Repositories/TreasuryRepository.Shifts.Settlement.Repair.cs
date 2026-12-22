using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إصلاح شفتات الدكتور الخارجي القديمة — 0321: معاينة أولاً، ثم تخصيص
/// الدفعات/سندات التسوية القائمة على الحجوزات المستحقة وتحديث لقطتي حالة
/// السداد ورصيد العميل. لا حذف لأي مستند ولا قيد جديد.
/// </summary>
public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<ExternalDoctorSettlementRepairRow>>
        PreviewExternalDoctorSettlementRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var shifts = await LoadDoctorRepairShiftsAsync(connection, null, branchIds,
            allBranches, branchId, null, ct);
        var rows = new List<ExternalDoctorSettlementRepairRow>();
        foreach (var shift in shifts)
        {
            var row = await DoctorRepairRowAsync(connection, null, shift, ct);
            if (row.AllocatableAmount > 0 || row.ClosureAmount > 0 ||
                row.ExecutedDue > 0 ||
                row.AdvanceUnallocated > 0 || row.SettlementUnallocated > 0)
                rows.Add(row);
        }
        return rows;
    }

    public async Task<ExternalDoctorSettlementRepairResult>
        ApplyExternalDoctorSettlementRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            IReadOnlyCollection<Guid> shiftIds, Guid userId,
            CancellationToken ct = default)
    {
        var result = new ExternalDoctorSettlementRepairResult();
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var shifts = await LoadDoctorRepairShiftsAsync(connection, tx, branchIds,
            allBranches, branchId, shiftIds, ct, forUpdate: true);
        foreach (var shift in shifts)
        {
            if (shift.ExternalDoctorCustomerId is not { } customerId)
            {
                result.Exceptions++;
                continue;
            }
            var plan = await BuildDoctorAllocationPlanAsync(connection, tx, shift,
                customerId, ct);
            if (plan.SettlementVoucherInvalid ||
                (plan.Allocatable <= 0 && plan.ClosureAdjustment == 0))
            {
                result.Exceptions++;
                continue;
            }
            var applied = await ApplyDoctorAllocationPlanAsync(connection, tx, shift,
                plan, userId, ct);
            await RefreshDoctorRepairSnapshotsAsync(connection, tx, shift, userId, ct);
            await CaptureRepairReportSnapshotAsync(connection, tx, shift,
                "external_doctor_settlement_repair", userId, ct);
            result.ShiftsApplied++;
            result.AllocationsCreated += applied.Count;
            result.AllocatedAmount += applied.Amount;
            result.ClosedAmount += plan.ClosureAmount;
        }
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task<List<ShiftRow>> LoadDoctorRepairShiftsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx,
        IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
        IReadOnlyCollection<Guid>? shiftIds, CancellationToken ct,
        bool forUpdate = false)
    {
        var sql = ShiftSelect + """
             WHERE s.status = 'closed' AND s.shift_type = 'external_doctor'
               AND s.external_doctor_customer_id IS NOT NULL
               AND (@allBranches OR s.branch_id = ANY(@branchIds))
               AND (@branchId::uuid IS NULL OR s.branch_id = @branchId::uuid)
               AND (@shiftIds::uuid[] IS NULL OR s.id = ANY(@shiftIds::uuid[]))
             ORDER BY s.closed_at DESC NULLS LAST, s.code DESC
             LIMIT 500
            """ + (forUpdate ? " FOR UPDATE OF s" : "");
        return (await connection.QueryAsync<ShiftRow>(new CommandDefinition(sql, new
        {
            branchIds = branchIds.ToArray(), allBranches, branchId,
            shiftIds = shiftIds?.ToArray()
        }, tx, cancellationToken: ct))).ToList();
    }

    private static async Task<ExternalDoctorSettlementRepairRow> DoctorRepairRowAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, ShiftRow shift,
        CancellationToken ct)
    {
        var customerId = shift.ExternalDoctorCustomerId ?? Guid.Empty;
        var plan = await BuildDoctorAllocationPlanAsync(connection, tx, shift,
            customerId, ct);
        var dueAfter = plan.Targets.Sum(t => t.DueAfter);
        var reason = plan.SettlementVoucherInvalid ? "settlement_voucher_invalid"
            : plan.Allocatable > 0 && plan.InvoiceRevenues > 0 ? "invoice_revenue_partial"
            : plan.Allocatable > 0 && plan.ClosureAmount > 0 ? "eligible_with_share_closure"
            : plan.Allocatable > 0 ? "eligible"
            : plan.ClosureAmount > 0 && dueAfter > 0 ? "share_closure_remaining_due"
            : plan.ClosureAmount > 0 ? "doctor_share_closure"
            : plan.ExecutedDue > 0 ? "no_unallocated_source"
            : "no_executed_due";
        return new ExternalDoctorSettlementRepairRow
        {
            ShiftId = shift.Id, ShiftCode = shift.Code, BranchId = shift.BranchId,
            BranchName = shift.BranchName ?? "", CustomerId = customerId,
            CustomerName = shift.ExternalDoctorCustomerName ?? "",
            OpenedAt = shift.OpenedAt, ClosedAt = shift.ClosedAt,
            Revenues = plan.Revenues,
            AdvanceUnallocated = plan.AdvanceUnallocated,
            SettlementAmount = shift.SettlementAmount,
            SettlementUnallocated = plan.SettlementUnallocated,
            ExecutedDue = plan.ExecutedDue,
            AllocatableAmount = plan.Allocatable,
            ClosureAmount = plan.ClosureAmount,
            IsEligible = !plan.SettlementVoucherInvalid &&
                (plan.Allocatable > 0 || plan.ClosureAdjustment != 0),
            ReasonCode = reason,
            Details = plan.Targets.Select(t =>
                new ExternalDoctorSettlementRepairDetail
                {
                    BookingId = t.BookingId, BookingNo = t.BookingNo,
                    GrossExecutedValue = t.GrossExecutedValue,
                    EffectiveNetAmount = t.EffectiveNetAmount,
                    PaidBefore = t.PaidAmount,
                    DoctorAllocatedBefore = t.DoctorAllocatedBefore,
                    SettledAmount = t.SettledAmount,
                    ExistingClosureAmount = t.ExistingClosureAmount,
                    DueBefore = t.ExecutedDue,
                    AllocatableAmount = t.AllocatedAmount,
                    ClosureAmount = Math.Max(t.ClosureToAdd, 0),
                    DueAfter = t.DueAfter,
                    ReasonCode = t.DueAfter > 0 ? "remaining_due_no_source"
                        : t.ClosureToAdd > 0 ? "doctor_share_closure"
                        : t.AllocatedAmount > 0 ? "eligible"
                        : "no_executed_due"
                }).ToList()
        };
    }

    private static async Task RefreshDoctorRepairSnapshotsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftRow shift,
        Guid userId, CancellationToken ct)
    {
        var rows = await LoadShiftServiceLinesAsync(connection, tx, shift.Id,
            shift.BranchId, shift.OpenedAt, shift.ClosedAt, ct);
        foreach (var row in rows)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO shift_service_status
                    (shift_id, booking_line_id, booking_id, customer_name, item_name,
                     employee_name, purchase_date, remaining_qty, unit_price,
                     remaining_value, due_amount, is_paid, frozen_by)
                VALUES (@shiftId, @bookingLineId, @bookingId, @customerName, @itemName,
                        @employeeName, @purchaseDate, @remainingQty, @unitPrice,
                        @remainingValue, @dueAmount, @isPaid, @userId)
                ON CONFLICT (shift_id, booking_line_id) DO UPDATE
                SET due_amount = EXCLUDED.due_amount, is_paid = EXCLUDED.is_paid,
                    remaining_qty = EXCLUDED.remaining_qty,
                    remaining_value = EXCLUDED.remaining_value,
                    frozen_by = EXCLUDED.frozen_by
                """, new
            {
                shiftId = shift.Id, bookingLineId = row.BookingLineId,
                bookingId = row.BookingId, customerName = row.CustomerName,
                itemName = row.ItemName, employeeName = row.EmployeeName,
                purchaseDate = row.PurchaseDate, remainingQty = row.RemainingQty,
                unitPrice = row.UnitPrice, remainingValue = row.RemainingValue,
                dueAmount = row.DueAmount, isPaid = row.IsPaid, userId
            }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_customer_balance_snapshots SET is_current = false
            WHERE shift_id = @shiftId AND is_current
            """, new { shiftId = shift.Id }, tx, cancellationToken: ct));
        await CaptureShiftBalanceSnapshotAsync(connection, tx, shift.Id,
            shift.BranchId, shift.OpenedAt,
            shift.ClosedAt ?? DateTimeOffset.UtcNow, shift.ClosedAt, userId,
            "repair", ct);
    }
}
