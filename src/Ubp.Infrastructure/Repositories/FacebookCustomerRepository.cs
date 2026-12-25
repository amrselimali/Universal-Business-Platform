using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IFacebookCustomerRepository
{
    Task<PagedResult<FacebookCustomer>> ListAsync(FacebookCustomerFilter filter,
        IReadOnlyCollection<Guid>? allowedBranchIds, PageRequest page,
        CancellationToken ct = default);
    Task<FacebookCustomer?> GetAsync(Guid id, CancellationToken ct = default);
    Task<FacebookCustomer?> GetByPhoneAsync(string phone, CancellationToken ct = default);
    /// <summary>تسجيل رقم: جديد يُنشأ، وموجود يُحدَّث في نفس السطر مع سجل تاريخي.</summary>
    Task<(FacebookCustomer Row, bool Created)> RegisterAsync(
        FacebookCustomerInput input, Guid userId, CancellationToken ct = default);
    Task<FacebookCustomer> UpdateAsync(Guid id, int version, FacebookCustomerInput input,
        Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<FacebookCustomerHistoryEntry>> HistoryAsync(Guid id, string fieldName,
        CancellationToken ct = default);
    Task<FacebookCustomer> LinkCustomerAsync(Guid id, Guid customerId, Guid userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<FacebookCustomerBookingRow>> BookingsAsync(Guid customerId,
        CancellationToken ct = default);
    Task<IReadOnlyList<FacebookCustomerPaymentRow>> PaymentsAsync(Guid customerId,
        CancellationToken ct = default);
}

/// <summary>عملاء فيس بوك (0354): سطر واحد لكل رقم، وسجل تحديثات لكل حقل.</summary>
public sealed class FacebookCustomerRepository : IFacebookCustomerRepository
{
    private readonly IDbConnectionFactory _factory;
    public FacebookCustomerRepository(IDbConnectionFactory factory) => _factory = factory;

    private const string Select = """
        SELECT f.id AS Id, f.name AS Name, f.phone AS Phone, f.branch_id AS BranchId,
               b.name_ar AS BranchName, f.interested_service AS InterestedService,
               f.status AS Status, f.notes AS Notes, f.registered_at AS RegisteredAt,
               f.customer_id AS CustomerId, c.code AS CustomerCode,
               f.created_at AS CreatedAt, f.updated_at AS UpdatedAt, f.version AS Version
        FROM facebook_customers f
        JOIN branches b ON b.id = f.branch_id
        LEFT JOIN customers c ON c.id = f.customer_id
        """;

    public async Task<PagedResult<FacebookCustomer>> ListAsync(FacebookCustomerFilter filter,
        IReadOnlyCollection<Guid>? allowedBranchIds, PageRequest page,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var parameters = new
        {
            phone = string.IsNullOrWhiteSpace(filter.Phone) ? null : filter.Phone.Trim(),
            name = string.IsNullOrWhiteSpace(filter.Name) ? null : filter.Name.Trim(),
            branchIds = filter.BranchIds.Distinct().ToArray(),
            statuses = filter.Statuses.Distinct().ToArray(),
            from = filter.From?.Date, to = filter.To?.Date,
            allBranches = allowedBranchIds is null,
            allowed = (allowedBranchIds ?? Array.Empty<Guid>()).ToArray(),
            limit = page.SafePageSize, offset = page.Offset
        };
        const string where = """
             WHERE (@allBranches OR f.branch_id = ANY(@allowed))
               AND (cardinality(@branchIds) = 0 OR f.branch_id = ANY(@branchIds))
               AND (cardinality(@statuses) = 0 OR f.status = ANY(@statuses))
               AND (@phone::text IS NULL OR btrim(f.phone) LIKE '%' || @phone || '%')
               AND (@name::text IS NULL OR f.name LIKE '%' || @name || '%')
               AND (@from::date IS NULL OR f.registered_at >= @from::date)
               AND (@to::date IS NULL OR f.registered_at <= @to::date)
            """;
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM facebook_customers f" + where, parameters,
            cancellationToken: ct));
        var items = (await connection.QueryAsync<FacebookCustomer>(new CommandDefinition(
            Select + where + " ORDER BY f.registered_at DESC, f.created_at DESC" +
            " LIMIT @limit OFFSET @offset", parameters, cancellationToken: ct))).ToList();
        return new PagedResult<FacebookCustomer>
        {
            Items = items, Total = total, Page = page.SafePage, PageSize = page.SafePageSize
        };
    }

    public async Task<FacebookCustomer?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<FacebookCustomer>(
            new CommandDefinition(Select + " WHERE f.id = @id", new { id },
                cancellationToken: ct));
    }

    public async Task<FacebookCustomer?> GetByPhoneAsync(string phone,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<FacebookCustomer>(
            new CommandDefinition(Select + " WHERE btrim(f.phone) = btrim(@phone)",
                new { phone }, cancellationToken: ct));
    }

    public async Task<(FacebookCustomer Row, bool Created)> RegisterAsync(
        FacebookCustomerInput input, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var existing = await connection.QuerySingleOrDefaultAsync<FacebookCustomer>(
            new CommandDefinition(Select + " WHERE btrim(f.phone) = btrim(@phone) FOR UPDATE OF f",
                new { phone = input.Phone }, transaction: tx, cancellationToken: ct));
        FacebookCustomer row;
        var created = existing is null;
        if (created)
        {
            var id = Guid.CreateVersion7();
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO facebook_customers
                    (id, name, phone, branch_id, interested_service, status, notes,
                     created_by, updated_by)
                VALUES (@id, @Name, @Phone, @BranchId, @InterestedService, @Status, @Notes,
                        @userId, @userId)
                """, new
            {
                id, input.Name, input.Phone, input.BranchId, input.InterestedService,
                input.Status, input.Notes, userId
            }, transaction: tx, cancellationToken: ct));
            await WriteHistoryAsync(connection, tx, id, userId, ct,
                ("status", null, input.Status),
                ("service", null, input.InterestedService),
                ("notes", null, input.Notes));
            row = (await GetInTxAsync(connection, tx, id, ct))!;
        }
        else
        {
            row = await ApplyUpdateAsync(connection, tx, existing!, input, userId, ct);
        }
        await tx.CommitAsync(ct);
        return (row, created);
    }

    public async Task<FacebookCustomer> UpdateAsync(Guid id, int version,
        FacebookCustomerInput input, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var existing = await connection.QuerySingleOrDefaultAsync<FacebookCustomer>(
            new CommandDefinition(Select + " WHERE f.id = @id FOR UPDATE OF f",
                new { id }, transaction: tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (existing.Version != version)
            throw new ValidationAppException("validation.version_conflict");
        var row = await ApplyUpdateAsync(connection, tx, existing, input, userId, ct);
        await tx.CommitAsync(ct);
        return row;
    }

    private async Task<FacebookCustomer> ApplyUpdateAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, FacebookCustomer existing, FacebookCustomerInput input,
        Guid userId, CancellationToken ct)
    {
        // المكود يبقى «تم التكويد» مهما أُعيد تسجيل رقمه.
        var status = existing.IsConverted
            ? FacebookCustomerStatuses.Converted : input.Status;
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE facebook_customers SET name = @Name, phone = @Phone,
                    branch_id = @BranchId, interested_service = @InterestedService,
                    status = @Status, notes = @Notes, updated_at = now(),
                    updated_by = @userId, version = version + 1
                WHERE id = @id
                """, new
            {
                id = existing.Id, input.Name, input.Phone, input.BranchId,
                input.InterestedService, Status = status, input.Notes, userId
            }, transaction: tx, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.ConstraintName == "ux_facebook_customers_phone")
        {
            throw new ValidationAppException("validation.facebook_customer_phone_duplicate");
        }
        await WriteHistoryAsync(connection, tx, existing.Id, userId, ct,
            ("status", existing.Status, status),
            ("service", existing.InterestedService, input.InterestedService),
            ("notes", existing.Notes, input.Notes),
            ("name", existing.Name, input.Name));
        return (await GetInTxAsync(connection, tx, existing.Id, ct))!;
    }

    private static async Task WriteHistoryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid id, Guid userId, CancellationToken ct,
        params (string Field, string? Old, string? New)[] changes)
    {
        foreach (var (field, oldValue, newValue) in changes)
        {
            var oldText = string.IsNullOrWhiteSpace(oldValue) ? null : oldValue.Trim();
            var newText = string.IsNullOrWhiteSpace(newValue) ? null : newValue.Trim();
            if (oldText == newText) continue;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO facebook_customer_history
                    (id, facebook_customer_id, field_name, old_value, new_value, created_by)
                VALUES (@hid, @id, @field, @oldText, @newText, @userId)
                """, new
            {
                hid = Guid.CreateVersion7(), id, field, oldText, newText, userId
            }, transaction: tx, cancellationToken: ct));
        }
    }

    private static Task<FacebookCustomer?> GetInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<FacebookCustomer>(new CommandDefinition(
            Select + " WHERE f.id = @id", new { id }, transaction: tx,
            cancellationToken: ct));

    public async Task<IReadOnlyList<FacebookCustomerHistoryEntry>> HistoryAsync(Guid id,
        string fieldName, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<FacebookCustomerHistoryEntry>(
            new CommandDefinition("""
                SELECT h.id AS Id, h.facebook_customer_id AS FacebookCustomerId,
                       h.field_name AS FieldName, h.old_value AS OldValue,
                       h.new_value AS NewValue, h.created_at AS CreatedAt,
                       u.name AS CreatedByName
                FROM facebook_customer_history h
                LEFT JOIN users u ON u.id = h.created_by
                WHERE h.facebook_customer_id = @id AND h.field_name = @fieldName
                ORDER BY h.created_at DESC
                """, new { id, fieldName }, cancellationToken: ct))).ToList();
    }

    public async Task<FacebookCustomer> LinkCustomerAsync(Guid id, Guid customerId,
        Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var existing = await connection.QuerySingleOrDefaultAsync<FacebookCustomer>(
            new CommandDefinition(Select + " WHERE f.id = @id FOR UPDATE OF f",
                new { id }, transaction: tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (existing.IsConverted)
            throw new ValidationAppException("validation.facebook_customer_already_converted");
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE facebook_customers SET customer_id = @customerId, status = 'converted',
                updated_at = now(), updated_by = @userId, version = version + 1
            WHERE id = @id AND customer_id IS NULL
            """, new { id, customerId, userId }, transaction: tx, cancellationToken: ct));
        await WriteHistoryAsync(connection, tx, id, userId, ct,
            ("status", existing.Status, FacebookCustomerStatuses.Converted));
        var row = (await GetInTxAsync(connection, tx, id, ct))!;
        await tx.CommitAsync(ct);
        return row;
    }

    public async Task<IReadOnlyList<FacebookCustomerBookingRow>> BookingsAsync(
        Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<FacebookCustomerBookingRow>(
            new CommandDefinition("""
                SELECT b.booking_date AS BookingDate, b.doc_no AS BookingNo,
                       i.name_ar AS ServiceName, u.name AS CreatedByName,
                       l.quantity AS Quantity, l.reserved_qty AS RemainingQty
                FROM bookings b
                JOIN booking_lines l ON l.booking_id = b.id
                JOIN items i ON i.id = l.item_id
                LEFT JOIN users u ON u.id = b.created_by
                WHERE b.customer_id = @customerId
                  AND b.status NOT IN ('draft', 'cancelled', 'reversed')
                  AND b.source <> 'appointment'
                ORDER BY b.booking_date DESC, b.created_at DESC, l.line_no
                """, new { customerId }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<FacebookCustomerPaymentRow>> PaymentsAsync(
        Guid customerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<FacebookCustomerPaymentRow>(
            new CommandDefinition("""
                SELECT paid_date AS PaidDate, doc_no AS DocNo, kind AS Kind,
                       amount AS Amount FROM (
                    SELECT COALESCE(v.doc_date, p.paid_at::date) AS paid_date,
                           v.doc_no AS doc_no, 'receipt' AS kind, p.amount AS amount
                    FROM booking_payments p
                    JOIN bookings b ON b.id = p.booking_id
                    LEFT JOIN vouchers v ON v.id = p.voucher_id
                    WHERE b.customer_id = @customerId
                      AND (v.id IS NULL OR v.status = 'posted')
                    UNION ALL
                    SELECT b.booking_date, b.doc_no, 'deposit', b.deposit_amount
                    FROM bookings b
                    WHERE b.customer_id = @customerId AND b.deposit_amount > 0
                      AND b.status NOT IN ('draft', 'cancelled', 'reversed')
                      AND b.source <> 'appointment'
                ) payments
                ORDER BY paid_date DESC
                """, new { customerId }, cancellationToken: ct))).ToList();
    }
}
