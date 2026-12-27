using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    /// <summary>
    /// تغيير عميلة عملية التنفيذ المباشر من «تعديل بيانات الشفت» فقط،
    /// بصلاحية «تعديل خدمة منفذة» الحالية (تُفرض في الخدمة).
    /// النقل الكامل في معاملة واحدة بلا حركة خزينة ولا ازدواج مخزون أو
    /// بلصات أو تحصيل أو عمولة: الحجز إلى الصحيحة فيظهر في الخدمات
    /// المحجوزة باسمها وينتقل المستحق والمدفوع في رصيد العميل من تقرير
    /// الشفت ومن الخدمات المحجوزة وتحصيلات مستحقة؛ التنفيذ يتبع الحجز
    /// فتظهر سطور تقرير الشفت باسمها ولقطة الشفت المعتمد المجمدة لا
    /// تُمس ولقطة المراجعة تتجدد؛ إيصال التحصيل المخصص party_id و
    /// party_name إلى الصحيحة بلا مبلغ ولا خزينة ولا عمولتين وسندات
    /// القبض باسمها؛ سطور قيود المسودة تنتقل مباشرة والمرحّلة يقابلها
    /// قيد نقل بين العميلتين على الحساب نفسه في الشفت المفتوح الحالي
    /// بلا إيراد جديد فيسمع كشف الحساب صافيًا، وقيود التكلفة بلا عميلة
    /// تبقى؛ متابعات الحجز وحركات الدفعة غير المخصصة المرتبطة تنتقل؛
    /// الموظف والكمية والبلصات والإيراد كما هي فلا تتغير عمولة ولا
    /// تُعاد كتابة دورة محسوبة أو مصروفة. سجل الأنشطة يوثق من الأولى
    /// إلى الصحيحة في الخدمة.
    /// </summary>
    private static async Task<bool> ChangeExecutionCustomerAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineEditInput input,
        EditExecutionRow e, Guid userId, CancellationToken ct)
    {
        if (!ItemExecutionModes.IsDirect(e.ExecutionMode))
            throw new ValidationAppException("validation.review_field_not_editable");
        if (e.Status is not (ExecutionStatuses.Draft or ExecutionStatuses.Posted))
            throw new ValidationAppException("validation.shift_edit_locked");
        var newCustomerId = GuidOrNull(input.NewValue)
            ?? throw new ValidationAppException("validation.required_fields");
        if (newCustomerId == e.CustomerId) return true;

        var names = await connection.QuerySingleOrDefaultAsync<(string? OldName, string? NewName)>(
            new CommandDefinition("""
            SELECT (SELECT name_ar FROM customers WHERE id = @oldId) AS OldName,
                   (SELECT name_ar FROM customers c WHERE c.id = @newId AND c.is_active
                      AND (c.scope_type = 'COMPANY' OR c.branch_id = @branchId
                           OR EXISTS (SELECT 1 FROM customer_branches cb
                                      WHERE cb.customer_id = c.id
                                        AND cb.branch_id = @branchId))) AS NewName
            """, new { oldId = e.CustomerId, newId = newCustomerId, branchId = e.BranchId }, tx,
            cancellationToken: ct));
        if (names.NewName is null)
            throw new ValidationAppException("validation.customer_not_in_branch");

        var bookingStatus = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT status FROM bookings WHERE id = @id FOR UPDATE",
            new { id = e.BookingId }, tx, cancellationToken: ct));
        if (bookingStatus is "cancelled" or "reversed")
            throw new ValidationAppException("validation.shift_edit_locked");

        var p = new
        {
            bookingId = e.BookingId, oldId = e.CustomerId, newId = newCustomerId,
            newName = names.NewName, userId
        };

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE bookings SET customer_id = @newId, updated_by = @userId
            WHERE id = @bookingId AND customer_id = @oldId
            """, p, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE vouchers SET party_id = @newId, party_name = @newName
            WHERE party_type = 'C' AND party_id = @oldId
              AND id IN (SELECT voucher_id FROM booking_payments
                         WHERE booking_id = @bookingId)
            """, p, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_unallocated_advance_movements SET customer_id = @newId
            WHERE customer_id = @oldId
              AND (booking_id = @bookingId
                   OR voucher_id IN (SELECT voucher_id FROM booking_payments
                                     WHERE booking_id = @bookingId))
            """, p, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE follow_ups SET customer_id = @newId
            WHERE booking_id = @bookingId AND customer_id = @oldId
            """, p, tx, cancellationToken: ct));

        const string entrySources = """
            SELECT je.id FROM journal_entries je
            WHERE je.source_type IN ('execution', 'voucher', 'review_adjustment')
              AND je.source_id IN (
                  SELECT id FROM booking_executions WHERE booking_id = @bookingId
                  UNION SELECT el.id FROM booking_execution_lines el
                        JOIN booking_executions be ON be.id = el.execution_id
                        WHERE be.booking_id = @bookingId
                  UNION SELECT voucher_id FROM booking_payments
                        WHERE booking_id = @bookingId)
            """;

        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE journal_entry_lines SET customer_id = @newId
            WHERE customer_id = @oldId
              AND entry_id IN (SELECT id FROM journal_entries
                               WHERE status = 'draft' AND id IN ({entrySources}))
            """, p, tx, cancellationToken: ct));

        var posted = (await connection.QueryAsync<(Guid AccountId, decimal Net)>(
            new CommandDefinition($"""
            SELECT l.account_id AS AccountId, SUM(l.debit - l.credit) AS Net
            FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id AND je.status = 'posted'
            WHERE l.customer_id = @oldId AND je.id IN ({entrySources})
            GROUP BY l.account_id HAVING SUM(l.debit - l.credit) <> 0
            """, p, tx, cancellationToken: ct))).ToList();
        if (posted.Count > 0)
            await PostCustomerTransferAsync(connection, tx, e, names.OldName ?? "",
                names.NewName, newCustomerId, posted, userId, ct);

        return true;
    }

    private static async Task PostCustomerTransferAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, EditExecutionRow e, string oldName, string newName,
        Guid newCustomerId, List<(Guid AccountId, decimal Net)> posted, Guid userId,
        CancellationToken ct)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT doc_no FROM bookings WHERE id = @id", new { id = e.BookingId }, tx,
            cancellationToken: ct));
        var total = posted.Sum(x => Math.Abs(x.Net));
        var description = $"نقل عملية {docNo} من العميلة {oldName} إلى العميلة {newName}";
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, current_date, @docNo, @description,
                    'draft', 'review_adjustment', @bookingId, @total, @total, @userId)
            """, new
        {
            entryId, journalId, branchId = e.BranchId, docNo, description,
            bookingId = e.BookingId, total, userId
        }, tx, cancellationToken: ct));

        var lineNo = 0;
        foreach (var (accountId, net) in posted)
        {
            var debitCustomer = net > 0 ? newCustomerId : e.CustomerId;
            var creditCustomer = net > 0 ? e.CustomerId : newCustomerId;
            foreach (var (customerId, debit, credit) in new[]
                     {
                         (debitCustomer, Math.Abs(net), 0m),
                         (creditCustomer, 0m, Math.Abs(net))
                     })
            {
                lineNo++;
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entry_lines
                        (id, entry_id, line_no, account_id, description, debit, credit,
                         customer_id, branch_id, entry_date)
                    VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit,
                            @credit, @customerId, @branchId, current_date)
                    """, new
                {
                    id = Guid.CreateVersion7(), entryId, lineNo, accountId, description,
                    debit, credit, customerId, branchId = e.BranchId
                }, tx, cancellationToken: ct));
            }
        }

        if (await ShiftPostingGate.TryDeferAsync(connection, tx, e.BranchId, entryId, ct))
            return;
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)", new { entryId, userId }, tx,
            cancellationToken: ct));
    }
}
