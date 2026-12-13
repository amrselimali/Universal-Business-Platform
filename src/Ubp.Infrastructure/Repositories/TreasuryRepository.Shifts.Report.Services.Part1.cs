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
        NpgsqlConnection connection, Guid shiftId, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<ShiftServiceLineRow>(new CommandDefinition("""
            SELECT booking_line_id AS BookingLineId, booking_id AS BookingId,
                   customer_name AS CustomerName, item_name AS ItemName,
                   employee_name AS EmployeeName, purchase_date AS PurchaseDate,
                   remaining_qty AS Quantity, 0::numeric AS DeliveredQty,
                   1::numeric AS ConsumedQty, -- لقطة مجمدة: تُعرض كما حُفظت
                   remaining_qty AS RemainingQty, unit_price AS UnitPrice,
                   remaining_value AS RemainingValue, due_amount AS DueAmount,
                   is_paid AS IsPaid
            FROM shift_service_status
            WHERE shift_id = @shiftId
            ORDER BY customer_name, purchase_date, item_name
            """, new { shiftId }, cancellationToken: ct));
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
