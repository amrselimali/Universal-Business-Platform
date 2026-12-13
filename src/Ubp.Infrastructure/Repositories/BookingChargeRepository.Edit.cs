using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>تعديل/إلغاء تحميل مسودة قبل اعتماد الشفت — 0283.</summary>
public sealed partial class BookingChargeRepository
{
    private sealed class LockedCharge
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public Guid BookingId { get; set; }
        public string? DocNo { get; set; }
        public string Status { get; set; } = "";
        public Guid? JournalEntryId { get; set; }
    }

    /// <summary>أقفال التعديل/الإلغاء بالترتيب: تحميل ← حجز ← قيد (مسودة فقط).</summary>
    private static async Task<(LockedCharge Charge, LockedBooking Booking)> LockDraftAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        var charge = await connection.QuerySingleOrDefaultAsync<LockedCharge>(
            new CommandDefinition("""
            SELECT id AS Id, branch_id AS BranchId, booking_id AS BookingId, doc_no AS DocNo,
                   status AS Status, journal_entry_id AS JournalEntryId
            FROM booking_charges WHERE id = @id FOR UPDATE
            """, new { id }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (charge.Status != BookingChargeStatuses.Draft)
            throw new ValidationAppException("validation.booking_charge_not_draft");

        var booking = await LoadBookingAsync(connection, tx, charge.BranchId, charge.BookingId,
                          charge.Id, true, ct)
                      ?? throw new ValidationAppException("validation.booking_not_found");

        if (charge.JournalEntryId is { } entryId)
        {
            var entryStatus = await connection.ExecuteScalarAsync<string?>(
                new CommandDefinition(
                    "SELECT status FROM journal_entries WHERE id = @id FOR UPDATE",
                    new { id = entryId }, tx, cancellationToken: ct));
            if (entryStatus is null or not EntryStatuses.Draft)
                throw new ValidationAppException("validation.booking_charge_not_draft");
        }
        return (charge, booking);
    }

    public async Task<BookingCharge> UpdateAsync(Guid id, BookingChargeInput input, Guid userId,
        CancellationToken ct = default)
    {
        var (kind, type, amount) = Normalize(input);
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var (charge, booking) = await LockDraftAsync(connection, tx, id, ct);
        if (input.BookingId != Guid.Empty && input.BookingId != charge.BookingId)
            throw new ValidationAppException("validation.booking_not_found");
        // السقف مستبعدًا مبلغ هذا التحميل نفسه من المسدد.
        EnsureWithinCap(amount, Chargeable(booking), booking.DocNo);

        var effective = new BookingChargeInput
        {
            BranchId = charge.BranchId, BookingId = charge.BookingId,
            BookingLineId = input.BookingLineId, ChargeKind = kind,
            EmployeeId = input.EmployeeId, EmployeeChargeType = type,
            DebitAccountId = input.DebitAccountId, Amount = amount,
            DocDate = input.DocDate, Notes = input.Notes
        };
        var debit = await ResolveDebitAsync(connection, tx, effective, kind, type, ct);
        var creditAccountId = await NeedAccountAsync(connection, tx,
            PostingKeys.CustomerReceivable, ct);
        var description = Description(charge.DocNo ?? "", kind, debit, booking);
        var notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_charges
            SET booking_line_id = @bookingLineId, charge_kind = @kind,
                employee_id = @employeeId, employee_name = @employeeName,
                employee_charge_type = @type, debit_account_id = @debitAccountId,
                credit_account_id = @creditAccountId, amount = @amount, notes = @notes,
                updated_by = @userId, updated_at = now()
            WHERE id = @id
            """, new
        {
            id, bookingLineId = input.BookingLineId == Guid.Empty ? null : input.BookingLineId,
            kind, employeeId = debit.EmployeeId, employeeName = debit.EmployeeName, type,
            debitAccountId = debit.AccountId, creditAccountId, amount, notes, userId
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_payments SET amount = @amount, notes = @notes
            WHERE booking_charge_id = @id
            """, new { id, amount, notes }, tx, cancellationToken: ct));

        if (charge.JournalEntryId is { } entryId)
        {
            var lineDescription = description.Length <= 300 ? description : description[..300];
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE journal_entries
                SET description = @description, total_debit = @amount, total_credit = @amount,
                    updated_by = @userId, updated_at = now()
                WHERE id = @entryId
                """, new { entryId, description, amount, userId }, tx, cancellationToken: ct));
            // سطرا القيد في مكانهما (تُحفظ معرّفات السطور): مدين ثم دائن ذمم العميل.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE journal_entry_lines
                SET account_id = @debitAccountId, description = @description,
                    debit = @amount, credit = 0, customer_id = NULL,
                    employee_id = @employeeId
                WHERE entry_id = @entryId AND line_no = 1
                """, new
            {
                entryId, debitAccountId = debit.AccountId, description = lineDescription,
                amount, employeeId = debit.EmployeeId
            }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE journal_entry_lines
                SET account_id = @creditAccountId, description = @description,
                    debit = 0, credit = @amount, customer_id = @customerId,
                    employee_id = NULL
                WHERE entry_id = @entryId AND line_no = 2
                """, new
            {
                entryId, creditAccountId, description = lineDescription, amount,
                customerId = booking.CustomerId
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task<BookingCharge> CancelAsync(Guid id, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var (charge, _) = await LockDraftAsync(connection, tx, id, ct);

        // حذف سطر السداد والقيد وسطرَيه؛ المستند يبقى ملغيًا برقمه للتدقيق.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM booking_payments WHERE booking_charge_id = @id", new { id }, tx,
            cancellationToken: ct));
        if (charge.JournalEntryId is { } entryId)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM journal_entry_lines WHERE entry_id = @entryId", new { entryId }, tx,
                cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM journal_entries WHERE id = @entryId", new { entryId }, tx,
                cancellationToken: ct));
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE booking_charges
            SET status = 'cancelled', journal_entry_id = NULL,
                updated_by = @userId, updated_at = now()
            WHERE id = @id
            """, new { id, userId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }
}
