using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// التحميلات غير النقدية في تقرير الشفت (0283): قسم مفصول بانتماء
/// <c>booking_charges.shift_id</c> حصرًا — لا يدخل إجمالي التحصيلات ولا عدّ النقدية
/// ولا المتوقع، فلا أثر له على عهدة الكاشير.
/// </summary>
public sealed partial class TreasuryRepository
{
    private static async Task<List<ShiftNonCashChargeRow>> LoadNonCashChargesAsync(
        NpgsqlConnection connection, Guid shiftId, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<ShiftNonCashChargeRow>(new CommandDefinition("""
            SELECT bc.id AS Id, bc.doc_no AS DocNo, c.name_ar AS CustomerName,
                   b.doc_no AS BookingNo,
                   COALESCE(
                       (SELECT i.name_ar FROM booking_lines bl
                        JOIN items i ON i.id = bl.item_id
                        WHERE bl.id = bc.booking_line_id),
                       (SELECT string_agg(i.name_ar || ' × ' ||
                                   trim(to_char(bl.quantity, 'FM999999990.##')), ' • ')
                        FROM booking_lines bl
                        JOIN items i ON i.id = bl.item_id
                        WHERE bl.booking_id = bc.booking_id)) AS ServiceName,
                   bc.charge_kind AS ChargeKind, bc.employee_name AS EmployeeName,
                   bc.employee_charge_type AS EmployeeChargeType,
                   da.name_ar AS DebitAccountName, bc.amount AS Amount,
                   CASE WHEN je.status = 'posted' THEN 'posted' ELSE bc.status END AS Status
            FROM booking_charges bc
            JOIN customers c ON c.id = bc.customer_id
            JOIN bookings b ON b.id = bc.booking_id
            LEFT JOIN accounts da ON da.id = bc.debit_account_id
            LEFT JOIN journal_entries je ON je.id = bc.journal_entry_id
            WHERE bc.shift_id = @shiftId AND bc.status <> 'cancelled'
            ORDER BY bc.created_at, bc.id
            """, new { shiftId }, cancellationToken: ct));
        return rows.ToList();
    }
}
