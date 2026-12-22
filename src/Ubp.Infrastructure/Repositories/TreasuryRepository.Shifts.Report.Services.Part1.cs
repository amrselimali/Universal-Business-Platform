using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>لقطة/ملاحظات الخدمات المحجوزة في تقرير الشفت — 0281.</summary>
public sealed partial class TreasuryRepository
{
    /// <summary>قراءة اللقطة المجمَّدة للشفت المغلق (بدل الحساب الحي).</summary>
    private static async Task<List<ShiftServiceLineRow>> LoadFrozenServiceLinesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid shiftId, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<ShiftServiceLineRow>(new CommandDefinition("""
            SELECT s.booking_line_id AS BookingLineId, s.booking_id AS BookingId,
                   s.customer_name AS CustomerName, s.item_name AS ItemName,
                   s.employee_name AS EmployeeName,
                   COALESCE(emp.is_senior_management, false) AS EmployeeIsSenior,
                   s.purchase_date AS PurchaseDate,
                   s.remaining_qty AS Quantity, 0::numeric AS DeliveredQty,
                   1::numeric AS ConsumedQty, -- لقطة مجمدة: تُعرض كما حُفظت
                   s.remaining_qty AS RemainingQty, s.unit_price AS UnitPrice,
                   s.remaining_value AS RemainingValue, s.due_amount AS DueAmount,
                   s.is_paid AS IsPaid
            FROM shift_service_status s
            -- ربط اللقطة بالموظف الحالي للتقنيع عند القراءة فقط (0326).
            LEFT JOIN booking_lines bl ON bl.id = s.booking_line_id
            LEFT JOIN bookings bk ON bk.id = s.booking_id
            LEFT JOIN employees emp
                   ON emp.id = COALESCE(bl.employee_id, bk.assigned_employee_id)
            WHERE s.shift_id = @shiftId
            ORDER BY s.customer_name, s.purchase_date, s.item_name
            """, new { shiftId }, tx, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// لقطة حالة سداد الخدمات عند **الإغلاق المبدئي** للشفت (تُستدعى داخل معاملة الإغلاق
    /// بعد تعيين closed_at): تُحسب بالمعيار المعتمد وتُحفظ مرة واحدة لكل سطر
    /// (ON CONFLICT DO NOTHING) فلا تتغير بعد ذلك.
    /// </summary>
    internal static async Task SnapshotServiceStatusAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct)
    {
        var window = await connection.QuerySingleOrDefaultAsync<(Guid BranchId,
            DateTimeOffset OpenedAt, DateTimeOffset? ClosedAt)>(new CommandDefinition("""
            SELECT branch_id AS BranchId, opened_at AS OpenedAt, closed_at AS ClosedAt
            FROM cashier_shifts WHERE id = @shiftId
            """, new { shiftId }, tx, cancellationToken: ct));
        if (window.BranchId == Guid.Empty) return;

        var rows = await LoadShiftServiceLinesAsync(connection, tx, shiftId, window.BranchId,
            window.OpenedAt, window.ClosedAt, ct);
        foreach (var row in rows)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO shift_service_status
                    (shift_id, booking_line_id, booking_id, customer_name, item_name,
                     employee_name, purchase_date, remaining_qty, unit_price, remaining_value,
                     due_amount, is_paid, frozen_by)
                VALUES (@shiftId, @bookingLineId, @bookingId, @customerName, @itemName,
                        @employeeName, @purchaseDate, @remainingQty, @unitPrice, @remainingValue,
                        @dueAmount, @isPaid, @userId)
                ON CONFLICT (shift_id, booking_line_id) DO NOTHING
                """, new
            {
                shiftId, bookingLineId = row.BookingLineId, bookingId = row.BookingId,
                customerName = row.CustomerName, itemName = row.ItemName,
                employeeName = row.EmployeeName, purchaseDate = row.PurchaseDate,
                remainingQty = row.RemainingQty, unitPrice = row.UnitPrice,
                remainingValue = row.RemainingValue, dueAmount = row.DueAmount,
                isPaid = row.IsPaid, userId
            }, tx, cancellationToken: ct));
    }
}
