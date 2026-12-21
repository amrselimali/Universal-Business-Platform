using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قراءة/حذف/ربط جلسات الموظفين + كتابة قيدها المسودة — 0280.</summary>
public sealed partial class EmployeeSessionRepository
{
    private const string SelectColumns = """
        es.id AS Id, es.branch_id AS BranchId, es.shift_id AS ShiftId,
        es.booking_id AS BookingId, es.customer_id AS CustomerId,
        c.name_ar AS CustomerName, es.cart_token AS CartToken, es.doc_no AS DocNo,
        es.session_date AS SessionDate, es.employee_id AS EmployeeId,
        CASE WHEN emp.is_senior_management AND NOT @canViewSenior
             THEN 'موظف إدارة عليا' ELSE es.employee_name END AS EmployeeName,
        es.item_id AS ItemId, es.item_name AS ItemName,
        es.unit_id AS UnitId, es.quantity AS Quantity, es.unit_price AS UnitPrice,
        es.tax_rate AS TaxRate, es.price_includes_tax AS PriceIncludesTax,
        es.net_amount AS NetAmount, es.tax_amount AS TaxAmount,
        es.total_amount AS TotalAmount, es.account_id AS AccountId,
        a.name_ar AS AccountName, es.journal_entry_id AS JournalEntryId,
        es.warehouse_id AS WarehouseId, es.stock_document_id AS StockDocumentId,
        es.metered_asset_id AS MeteredAssetId, fa.name_ar AS MeteredAssetName,
        es.meter_units AS MeterUnits,
        es.stock_cost AS StockCost,
        CASE WHEN je.status = 'posted' THEN 'posted' ELSE es.status END AS Status,
        es.notes AS Notes, es.created_at AS CreatedAt
        """;

    private const string SelectFrom = """
        FROM employee_sessions es
        LEFT JOIN customers c ON c.id = es.customer_id
        LEFT JOIN accounts a ON a.id = es.account_id
        LEFT JOIN journal_entries je ON je.id = es.journal_entry_id
        LEFT JOIN employees emp ON emp.id = es.employee_id
        LEFT JOIN fixed_assets fa ON fa.id = es.metered_asset_id
        """;

    public async Task<EmployeeSession?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<EmployeeSession>(
            new CommandDefinition($"SELECT {SelectColumns} {SelectFrom} WHERE es.id = @id",
                new { id, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<EmployeeSession>> ListForShiftAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<EmployeeSession>(new CommandDefinition(
            $"""
            SELECT {SelectColumns} {SelectFrom}
            WHERE es.shift_id = @shiftId AND es.status <> 'cancelled'
            ORDER BY es.created_at, es.id
            """, new { shiftId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<EmployeeSession>> ListForCartAsync(Guid branchId,
        Guid cartToken, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<EmployeeSession>(new CommandDefinition(
            $"""
            SELECT {SelectColumns} {SelectFrom}
            WHERE es.branch_id = @branchId AND es.cart_token = @cartToken
              AND es.status <> 'cancelled'
            ORDER BY es.created_at, es.id
            """, new { branchId, cartToken, canViewSenior = CanViewSenior },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<bool> DeleteAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Status,
            Guid? EntryId)>(new CommandDefinition("""
            SELECT id AS Id, status AS Status, journal_entry_id AS EntryId
            FROM employee_sessions WHERE id = @id FOR UPDATE
            """, new { id }, tx, cancellationToken: ct));
        if (row.Id == Guid.Empty) throw new NotFoundAppException();
        if (row.Status != EmployeeSessionStatuses.Draft)
            throw new ValidationAppException("validation.shift_delete_not_draft");

        if (row.EntryId is { } entryId)
        {
            var status = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM journal_entries WHERE id = @id FOR UPDATE",
                new { id = entryId }, tx, cancellationToken: ct));
            if (status is null or not EntryStatuses.Draft)
                throw new ValidationAppException("validation.shift_delete_not_draft");
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM journal_entry_lines WHERE entry_id = @id", new { id = entryId }, tx,
                cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM journal_entries WHERE id = @id", new { id = entryId }, tx,
                cancellationToken: ct));
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_sessions WHERE id = @id", new { id }, tx,
            cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<int> AttachToBookingAsync(Guid cartToken, Guid bookingId,
        Guid customerId, CancellationToken ct = default)
    {
        if (cartToken == Guid.Empty || bookingId == Guid.Empty) return 0;
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE employee_sessions
            SET booking_id = @bookingId,
                customer_id = COALESCE(customer_id, @customerId),
                updated_at = now()
            WHERE cart_token = @cartToken AND booking_id IS NULL
            """, new { cartToken, bookingId,
                customerId = customerId == Guid.Empty ? (Guid?)null : customerId },
            cancellationToken: ct));
    }
}
