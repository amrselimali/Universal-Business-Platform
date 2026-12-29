using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// حذف ملحق جلسة وحده من «تعديل بيانات الشفت» بزر حذف سطر التنفيذ — 0374:
/// يُعكس تنفيذ الملحق (إيراده وبلصاته) ويُعكس/يُحذف إيصال سداده وحده،
/// ويُلغى سجل الملحق فيختفي استحقاقه، دون مساس الجلسة الأصلية أو كمية
/// الحجز أو قيمته. المسودة تختفي، والمرحّل عكسه مسودة على الشفت الحالي
/// يُرحَّل مع اعتماده، والمجمد لا يُمسّ.
/// </summary>
public sealed partial class ShiftEditRepository
{
    private static async Task<ShiftLineDeleteResult?> TryDeleteSupplementAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, EditExecutionRow e,
        Guid userId, CancellationToken ct)
    {
        var supplement = await connection.QuerySingleOrDefaultAsync<(
            Guid Id, Guid? VoucherId)>(new CommandDefinition("""
            SELECT id AS Id, voucher_id AS VoucherId
            FROM booking_session_supplements
            WHERE execution_id = @id AND status = 'active'
            FOR UPDATE
            """, new { id = e.Id }, tx, cancellationToken: ct));
        if (supplement.Id == Guid.Empty) return null;
        if (e.IsReversed || e.Status is not (ExecutionStatuses.Draft or ExecutionStatuses.Posted))
            throw new ValidationAppException("validation.shift_delete_execution_line");

        // دورة مرتبات مرحّلة تغطي تاريخ الجلسة تمنع الحذف كحذف سطر التنفيذ.
        var payrollLocked = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM payroll_runs r
                JOIN payroll_results res ON res.payroll_run_id = r.id
                WHERE res.employee_id = @employeeId
                  AND r.status IN ('posted', 'partially_paid', 'paid', 'closed')
                  AND @date BETWEEN r.variables_from AND r.variables_to)
            """, new { employeeId = e.EmployeeId, date = e.ExecutionDate }, tx,
            cancellationToken: ct));
        if (payrollLocked)
            throw new ValidationAppException("validation.shift_delete_line_in_use");

        var targetShiftId = await ResolveExecutionShiftAsync(connection, tx, e, ct);
        var reversalStatus = e.Status == ExecutionStatuses.Posted
            ? ExecutionStatuses.Draft : ExecutionStatuses.Cancelled;
        var reversalId = await InsertExecutionAsync(connection, tx, e,
            ExecutionTypes.Reversal, e.Id, targetShiftId, reversalStatus, null, userId, ct);
        await InsertExecutionLineAsync(connection, tx, reversalId, e, 0,
            -e.NetAmount, -e.TaxAmount, -e.TotalAmount, 0, -e.MeterUnits,
            e.UnitPrice, e.EmployeeId, e.MeteredAssetId, ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_executions
            SET is_reversed = true, reversed_at = now(),
                status = CASE WHEN status = 'draft' THEN 'cancelled' ELSE status END
            WHERE id = @id
            """, new { id = e.Id }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_session_supplements
            SET status = 'cancelled', cancelled_by = @userId, cancelled_at = now()
            WHERE id = @id
            """, new { id = supplement.Id, userId }, tx, cancellationToken: ct));

        var immediatePost = new List<Guid>();
        if (supplement.VoucherId is { } voucherId)
        {
            var voucher = await connection.QuerySingleOrDefaultAsync<(
                string Status, Guid TreasuryId, decimal Total, decimal ProviderFee)>(
                new CommandDefinition("""
                SELECT status AS Status, treasury_id AS TreasuryId,
                       total_amount AS Total, provider_fee_total AS ProviderFee
                FROM vouchers WHERE id = @id AND status IN ('draft', 'posted')
                  AND NOT is_reversed AND receipt_type <> 'REVERSAL'
                FOR UPDATE
                """, new { id = voucherId }, tx, cancellationToken: ct));
            if (voucher.TreasuryId != Guid.Empty)
            {
                await VoucherAllocationCap.DeleteAllAllocationsAsync(connection, tx,
                    voucherId, ct);
                if (voucher.Status == VoucherStatuses.Draft)
                {
                    await connection.ExecuteAsync(new CommandDefinition("""
                        DELETE FROM journal_entry_lines WHERE entry_id IN
                            (SELECT id FROM journal_entries
                             WHERE source_type = 'voucher' AND source_id = @id
                               AND status = 'draft');
                        DELETE FROM journal_entries
                        WHERE source_type = 'voucher' AND source_id = @id
                          AND status = 'draft';
                        DELETE FROM vouchers WHERE id = @id AND status = 'draft'
                        """, new { id = voucherId }, tx, cancellationToken: ct));
                }
                else
                {
                    var reversalVoucherId = Guid.CreateVersion7();
                    var docNo = await connection.ExecuteScalarAsync<string>(
                        new CommandDefinition("""
                        SELECT next_document_number('RCV'::varchar, @branchId::uuid,
                                                    current_date, 'RCV'::varchar, 6::smallint)
                        """, new { branchId = e.BranchId }, tx, cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO vouchers
                            (id, branch_id, doc_date, doc_no, status, voucher_type, party_type,
                             party_id, party_name, treasury_id, total_amount, fee_total,
                             provider_fee_total, receipt_type, parent_receipt_id, shift_id,
                             notes, created_by)
                        SELECT @reversalId, branch_id, current_date, @docNo, 'draft',
                               voucher_type, party_type, party_id, party_name, treasury_id,
                               -total_amount, -fee_total, -provider_fee_total, 'REVERSAL',
                               id, @shiftId, 'عكس إيصال — حذف ملحق جلسة', @userId
                        FROM vouchers WHERE id = @id
                        """, new { reversalId = reversalVoucherId, docNo,
                            shiftId = targetShiftId, userId, id = voucherId }, tx,
                        cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO voucher_lines
                            (voucher_id, line_no, treasury_method_id, amount, fee_amount,
                             reference)
                        SELECT @reversalId, line_no, treasury_method_id, -amount,
                               -fee_amount, reference
                        FROM voucher_lines WHERE voucher_id = @id
                        """, new { reversalId = reversalVoucherId, id = voucherId }, tx,
                        cancellationToken: ct));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        UPDATE vouchers SET is_reversed = true, reversed_at = now(),
                            updated_at = now(), updated_by = @userId
                        WHERE id = @id
                        """, new { id = voucherId, userId }, tx, cancellationToken: ct));
                    if (targetShiftId is null) immediatePost.Add(reversalVoucherId);
                }
                if (targetShiftId is { } openShiftId && await connection
                        .ExecuteScalarAsync<bool>(new CommandDefinition("""
                            SELECT EXISTS (SELECT 1 FROM cashier_shifts
                                           WHERE id = @id AND status = 'open')
                            """, new { id = openShiftId }, tx, cancellationToken: ct)))
                    await OperatingExpenseRepository.EnsureAvailableAfterEditAsync(
                        connection, tx, voucher.TreasuryId, e.BranchId,
                        voucher.Total - voucher.ProviderFee, ct);
            }
        }

        if (targetShiftId is null && reversalStatus == ExecutionStatuses.Draft)
        {
            var allowNegative = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "SELECT allow_negative_stock FROM app_settings LIMIT 1",
                    transaction: tx, cancellationToken: ct));
            await BookingExecutionRepository.PostExecutionCoreAsync(connection, tx,
                reversalId, userId, allowNegative, ct);
        }
        return new ShiftLineDeleteResult { Deleted = true, ImmediatePostVoucherIds = immediatePost };
    }
}
