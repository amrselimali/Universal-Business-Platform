using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>إنشاء تحميل مسودة وقيدها المربوط بالشفت المفتوح — 0283.</summary>
public sealed partial class BookingChargeRepository
{
    public async Task<BookingCharge> CreateAsync(BookingChargeInput input, Guid userId,
        CancellationToken ct = default) =>
        (await CreateBatchAsync(new[] { input }, userId, ct))[0];

    /// <summary>
    /// إنشاء تحميل أو عدة تحميلات بمعاملة واحدة: أي تجاوز لسقف حجز يلغي الكل،
    /// والرسالة تسمي الحجز المخالف. ترتيب الحجوزات ثابت لقفلها بلا تعارض.
    /// </summary>
    public async Task<IReadOnlyList<BookingCharge>> CreateBatchAsync(
        IReadOnlyList<BookingChargeInput> inputs, Guid userId,
        CancellationToken ct = default)
    {
        if (inputs.Count == 0)
            throw new ValidationAppException("validation.required_fields");
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var ids = new List<Guid>();
        foreach (var input in inputs.OrderBy(i => i.BookingId))
            ids.Add(await CreateInTxAsync(connection, tx, input, userId, ct));
        await tx.CommitAsync(ct);
        var charges = new List<BookingCharge>();
        foreach (var id in ids) charges.Add((await GetAsync(id, ct))!);
        return charges;
    }

    private async Task<Guid> CreateInTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, BookingChargeInput input, Guid userId, CancellationToken ct)
    {
        if (input.BranchId == Guid.Empty || input.BookingId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var (kind, type, amount) = Normalize(input);

        // التحميل داخل الشفت المفتوح للفرع حصرًا (قفل الشفت ثم الحجز — ضد التزامن مع
        // الإغلاق/الاعتماد والتحميلات المتزامنة على نفس الحجز).
        var shiftId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'open'
            ORDER BY opened_at DESC LIMIT 1
            FOR UPDATE
            """, new { branchId = input.BranchId }, tx, cancellationToken: ct));
        if (shiftId is null) throw new ValidationAppException("pos.open_shift_first");

        var booking = await LoadBookingAsync(connection, tx, input.BranchId, input.BookingId,
                          null, true, ct)
                      ?? throw new ValidationAppException("validation.booking_not_found");
        EnsureWithinCap(amount, Chargeable(booking), booking.DocNo);

        if (input.BookingLineId is { } lineId && lineId != Guid.Empty)
        {
            var lineOk = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT 1 FROM booking_lines
                               WHERE id = @lineId AND booking_id = @bookingId)
                """, new { lineId, bookingId = input.BookingId }, tx, cancellationToken: ct));
            if (!lineOk)
                throw new ValidationAppException("validation.booking_not_found");
        }

        var debit = await ResolveDebitAsync(connection, tx, input, kind, type, ct);
        var creditAccountId = await NeedAccountAsync(connection, tx,
            PostingKeys.CustomerReceivable, ct);

        var id = Guid.CreateVersion7();
        var docDate = input.DocDate.Date;
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BOOKING_CHARGE'::varchar, @branchId::uuid,
                                        @date::date, 'BCH'::varchar, 6::smallint)
            """, new { branchId = input.BranchId, date = docDate }, tx, cancellationToken: ct));
        var description = Description(docNo, kind, debit, booking);
        var notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();

        var entryId = await WriteEntryAsync(connection, tx, input.BranchId, shiftId.Value,
            docDate, docNo, id, description, debit, creditAccountId, booking.CustomerId,
            amount, userId, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_charges
                (id, branch_id, shift_id, booking_id, booking_line_id, customer_id, doc_no,
                 doc_date, charge_kind, employee_id, employee_name, employee_charge_type,
                 debit_account_id, credit_account_id, amount, journal_entry_id, status,
                 notes, created_by)
            VALUES (@id, @branchId, @shiftId, @bookingId, @bookingLineId, @customerId, @docNo,
                    @docDate, @kind, @employeeId, @employeeName, @type,
                    @debitAccountId, @creditAccountId, @amount, @entryId, 'draft',
                    @notes, @userId)
            """, new
        {
            id, branchId = input.BranchId, shiftId = shiftId.Value, bookingId = input.BookingId,
            bookingLineId = input.BookingLineId == Guid.Empty ? null : input.BookingLineId,
            customerId = booking.CustomerId, docNo, docDate, kind,
            employeeId = debit.EmployeeId, employeeName = debit.EmployeeName, type,
            debitAccountId = debit.AccountId, creditAccountId, amount, entryId, notes, userId
        }, tx, cancellationToken: ct));

        // سطر السداد فورًا: ينقص مستحق العميل قبل الترحيل (كل قراءات المستحق تجمعه).
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO booking_payments (booking_id, voucher_id, booking_charge_id, amount,
                                          created_by, notes)
            VALUES (@bookingId, NULL, @chargeId, @amount, @userId, @notes)
            """, new { bookingId = input.BookingId, chargeId = id, amount, userId, notes }, tx,
            cancellationToken: ct));

        return id;
    }

    /// <summary>
    /// قيد التحميل المسودة: سطر مدين واحد (بـemployee_id عند الموظف) وسطر دائن ذمم
    /// العميل بـcustomer_id — مربوط بالشفت، ولا ترحيل فوري أبدًا.
    /// </summary>
    private static async Task<Guid> WriteEntryAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, Guid shiftId, DateTime date, string docNo,
        Guid chargeId, string description, ResolvedDebit debit, Guid creditAccountId,
        Guid customerId, decimal amount, Guid userId, CancellationToken ct)
    {
        var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM journals WHERE journal_type = 'sales' AND is_active " +
            "ORDER BY sort_order LIMIT 1", transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");

        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, source_id, total_debit, total_credit, created_by, shift_id)
            VALUES (@entryId, @journalId, @branchId, @date, @docNo, @description, 'draft',
                    'booking_charge', @chargeId, @amount, @amount, @userId, @shiftId)
            """, new
        {
            entryId, journalId, branchId, date, docNo, description, chargeId, amount, userId,
            shiftId
        }, tx, cancellationToken: ct));

        var lineDescription = description.Length <= 300 ? description : description[..300];
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit,
                 customer_id, employee_id, branch_id, entry_date)
            VALUES (@id1, @entryId, 1, @debitAccountId, @description, @amount, 0,
                    NULL, @employeeId, @branchId, @date),
                   (@id2, @entryId, 2, @creditAccountId, @description, 0, @amount,
                    @customerId, NULL, @branchId, @date)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), entryId,
            debitAccountId = debit.AccountId, creditAccountId, description = lineDescription,
            amount, employeeId = debit.EmployeeId, customerId, branchId, date
        }, tx, cancellationToken: ct));
        return entryId;
    }
}
