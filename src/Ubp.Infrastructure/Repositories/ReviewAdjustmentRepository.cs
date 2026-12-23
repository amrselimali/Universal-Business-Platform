using System.Globalization;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IReviewAdjustmentRepository
{
    Task<ReviewAdjustment> RecordAsync(ReviewAdjustmentInput input, Guid userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<ReviewAdjustment>> ListAsync(Guid shiftId, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewNote>> ListNotesAsync(string entityType, Guid entityId,
        CancellationToken ct = default);
}

/// <summary>
/// تعديلات المراجعة: تُسجَّل أولًا (مع الملاحظة في سطر مستقل)، ويُطبّقها اعتماد المراجعة على
/// المستند الأصلي مع قيد بالفرق (موجب/سالب) — 0084.
/// </summary>
public sealed partial class ReviewAdjustmentRepository : IReviewAdjustmentRepository
{
    private readonly IDbConnectionFactory _factory;
    public ReviewAdjustmentRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<ReviewAdjustment> RecordAsync(ReviewAdjustmentInput input, Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.EntityType) ||
            !ReviewAdjustmentRules.IsEditable(input.EntityType, input.Field))
            throw new ValidationAppException("validation.review_field_not_editable");
        if (input.ShiftId == Guid.Empty || input.EntityId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // تعديل المراجعة لشفت مغلق مراجعته معلقة فقط؛ المعتمد نهائياً
        // لا يُسجَّل عليه تعديل ولا تُمسّ لقطته.
        var shiftState = await connection.QuerySingleOrDefaultAsync<(
            string Status, string ReviewStatus)>(new CommandDefinition("""
            SELECT status AS Status, review_status AS ReviewStatus
            FROM cashier_shifts WHERE id = @shiftId FOR UPDATE
            """, new { shiftId = input.ShiftId }, tx, cancellationToken: ct));
        if (shiftState.Status != ShiftStatuses.Closed ||
            shiftState.ReviewStatus != ShiftReviewStatuses.Pending)
            throw new ValidationAppException("validation.shift_edit_locked");

        input.LineId ??= await ResolveLineAsync(connection, tx, input.EntityType, input.EntityId, ct);
        var oldText = await ReadOldTextAsync(connection, tx, input, ct);
        decimal diffAmount = 0, diffQuantity = 0;
        if (decimal.TryParse(input.NewValue, NumberStyles.Any, CultureInfo.InvariantCulture,
                out var newNum) &&
            decimal.TryParse(oldText, NumberStyles.Any, CultureInfo.InvariantCulture, out var oldNum))
        {
            var delta = newNum - oldNum;
            if (input.Field == ReviewAdjustmentRules.Quantity) diffQuantity = delta;
            else if (input.Field is ReviewAdjustmentRules.Amount or ReviewAdjustmentRules.UnitPrice)
                diffAmount = delta;
        }

        var id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO review_adjustments
                (id, shift_id, entity_type, entity_id, line_id, field, old_value, new_value,
                 diff_amount, diff_quantity, note, status, created_by)
            VALUES (@id, @shiftId, @entityType, @entityId, @lineId, @field, @oldValue, @newValue,
                    @diffAmount, @diffQuantity, @note, 'pending', @userId)
            """, new { id, shiftId = input.ShiftId, entityType = input.EntityType,
                entityId = input.EntityId, lineId = input.LineId, field = input.Field,
                oldValue = oldText, newValue = input.NewValue, diffAmount, diffQuantity,
                note = input.Note, userId }, tx, cancellationToken: ct));

        if (!string.IsNullOrWhiteSpace(input.Note))
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO review_notes (id, shift_id, entity_type, entity_id, note, created_by)
                VALUES (@nid, @shiftId, @entityType, @entityId, @note, @userId)
                """, new { nid = Guid.CreateVersion7(), shiftId = input.ShiftId,
                    entityType = input.EntityType, entityId = input.EntityId, note = input.Note,
                    userId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return new ReviewAdjustment
        {
            Id = id, ShiftId = input.ShiftId, EntityType = input.EntityType,
            EntityId = input.EntityId, LineId = input.LineId, Field = input.Field,
            OldValue = oldText, NewValue = input.NewValue, DiffAmount = diffAmount,
            DiffQuantity = diffQuantity, Note = input.Note, Status = "pending"
        };
    }

    public async Task<IReadOnlyList<ReviewAdjustment>> ListAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<ReviewAdjustment>(new CommandDefinition("""
            SELECT id AS Id, shift_id AS ShiftId, entity_type AS EntityType, entity_id AS EntityId,
                   line_id AS LineId, field AS Field, old_value AS OldValue, new_value AS NewValue,
                   diff_amount AS DiffAmount, diff_quantity AS DiffQuantity, note AS Note,
                   status AS Status, journal_entry_id AS JournalEntryId, created_at AS CreatedAt
            FROM review_adjustments WHERE shift_id = @shiftId ORDER BY created_at
            """, new { shiftId }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<ReviewNote>> ListNotesAsync(string entityType, Guid entityId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<ReviewNote>(new CommandDefinition("""
            SELECT id AS Id, shift_id AS ShiftId, entity_type AS EntityType, entity_id AS EntityId,
                   note AS Note, created_at AS CreatedAt
            FROM review_notes WHERE entity_type = @entityType AND entity_id = @entityId
            ORDER BY created_at
            """, new { entityType, entityId }, cancellationToken: ct))).ToList();
    }

    private static async Task<Guid?> ResolveLineAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string entityType, Guid entityId, CancellationToken ct)
    {
        var sql = entityType switch
        {
            "voucher" => "SELECT id FROM voucher_lines WHERE voucher_id = @id ORDER BY line_no LIMIT 1",
            "operating_expense" =>
                "SELECT id FROM operating_expense_lines WHERE expense_id = @id ORDER BY line_no LIMIT 1",
            "booking" => "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
            "service_transfer" =>
                "SELECT id FROM service_transfer_lines WHERE transfer_id = @id ORDER BY line_no LIMIT 1",
            _ => null
        };
        if (sql is null) return null;
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(sql, new { id = entityId },
            tx, cancellationToken: ct));
    }

    private static async Task<string?> ReadOldTextAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ReviewAdjustmentInput input, CancellationToken ct)
    {
        var sql = (input.EntityType, input.Field) switch
        {
            ("booking", ReviewAdjustmentRules.Quantity) =>
                "SELECT quantity::text FROM booking_lines WHERE id = @lineId",
            ("booking", ReviewAdjustmentRules.UnitPrice) =>
                "SELECT unit_price::text FROM booking_lines WHERE id = @lineId",
            ("operating_expense", ReviewAdjustmentRules.Quantity) =>
                "SELECT quantity::text FROM operating_expense_lines WHERE id = @lineId",
            ("operating_expense", ReviewAdjustmentRules.UnitPrice) =>
                "SELECT unit_price::text FROM operating_expense_lines WHERE id = @lineId",
            ("operating_expense", ReviewAdjustmentRules.Amount) =>
                "SELECT amount::text FROM operating_expense_lines WHERE id = @lineId",
            ("operating_expense", ReviewAdjustmentRules.Description) =>
                "SELECT description FROM operating_expense_lines WHERE id = @lineId",
            ("voucher", ReviewAdjustmentRules.Amount) =>
                "SELECT amount::text FROM voucher_lines WHERE id = @lineId",
            ("service_transfer", ReviewAdjustmentRules.Quantity) =>
                "SELECT quantity::text FROM service_transfer_lines WHERE id = @lineId",
            _ => null
        };
        if (sql is null) return null;
        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(sql,
            new { lineId = input.LineId }, tx, cancellationToken: ct));
    }

    /// <summary>تطبيق كل تعديلات المراجعة المعلّقة على المستندات الأصلية وإنشاء قيود الفرق — 0084.</summary>
    public static async Task ApplyPendingCoreAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid shiftId, Guid userId, CancellationToken ct = default)
    {
        // تعديل سند مرحّل أثناء اعتماد المراجعة داخل معاملتها فقط —
        // نفس استثناء حارس السند المرحّل في تعديل بيانات الشفت (0349).
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('app.shift_edit', 'on', true)", transaction: tx,
            cancellationToken: ct));
        var pending = (await connection.QueryAsync<(Guid Id, string EntityType, Guid EntityId,
            Guid? LineId, string Field, string? NewValue)>(new CommandDefinition("""
            SELECT id AS Id, entity_type AS EntityType, entity_id AS EntityId, line_id AS LineId,
                   field AS Field, new_value AS NewValue
            FROM review_adjustments WHERE shift_id = @shiftId AND status = 'pending'
            ORDER BY created_at
            """, new { shiftId }, tx, cancellationToken: ct))).ToList();

        foreach (var adj in pending)
        {
            var lineId = adj.LineId ?? await ResolveLineAsync(connection, tx, adj.EntityType,
                adj.EntityId, ct);
            Guid? entryId = adj.EntityType switch
            {
                "booking" => await ApplyBookingAsync(connection, tx, adj.Id, lineId,
                    adj.Field, adj.NewValue, userId, ct),
                "operating_expense" => await ApplyExpenseAsync(connection, tx, adj.Id, lineId,
                    adj.Field, adj.NewValue, userId, ct),
                "voucher" => await ApplyVoucherAsync(connection, tx, lineId, adj.Field,
                    adj.NewValue, userId, ct),
                "service_transfer" => await ApplyServiceTransferAsync(connection, tx, lineId,
                    adj.Field, adj.NewValue, userId, ct),
                _ => null
            };
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE review_adjustments
                SET status = 'applied', applied_at = now(), journal_entry_id = @entryId
                WHERE id = @id
                """, new { entryId, id = adj.Id }, tx, cancellationToken: ct));
        }
    }

    /// <summary>قيد بالفرق (موجب أو سالب): مدين طرف ودائن آخر، مع ربط العميل/المورد عند الحاجة.</summary>
    private static async Task<Guid?> PostDiffAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime date, string docNo, string description,
        Guid debitAccount, Guid creditAccount, decimal amount, Guid? customerId,
        Guid? supplierId, Guid sourceId, Guid userId, CancellationToken ct)
    {
        if (amount == 0 || debitAccount == creditAccount) return null;
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'review_adjustment', @sourceId, @amount, @amount, @userId)
            """, new { entryId, journalId, branchId, date = date.Date, docNo, description,
                sourceId, amount, userId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, customer_id,
                 supplier_id, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debit, @description, @amount, 0, @customerId,
                    @supplierId, @branchId, @date),
                   (@id2, @entryId, 2, @credit, @description, 0, @amount, @customerId,
                    @supplierId, @branchId, @date)
            """, new { id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
                debit = debitAccount, credit = creditAccount, description, amount, customerId,
                supplierId, branchId, date = date.Date }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
        return entryId;
    }

    private static async Task<Guid> NeedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        string key, CancellationToken ct)
    {
        var account = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key", new { key }, tx,
            cancellationToken: ct));
        return account ?? throw new ValidationAppException("validation.posting_account_missing",
            new Dictionary<string, string> { ["key"] = key, ["module"] = "review" });
    }

    private static decimal ParseDec(string? text) =>
        decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m;

}
