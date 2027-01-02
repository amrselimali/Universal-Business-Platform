using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    /// <summary>
    /// إعادة فتح شفت مغلقة (قرار مدير + سبب): عكس قيد الفرق إن وُجد، وإلغاء بنود
    /// المراجعة المعلّقة، ثم إرجاعها إلى الحالة 'open' مع أثر تدقيقي، فيبقى قيد
    /// «شفت واحدة مفتوحة لكل فرع» سارياً (0074).
    /// </summary>
    public async Task<Shift> ReopenShiftAsync(Guid shiftId, string reason, Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.shift_reason_required");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(new CommandDefinition(
            ShiftSelect + " WHERE s.id = @shiftId FOR UPDATE OF s", new { shiftId }, tx,
            cancellationToken: ct)) ?? throw new NotFoundAppException();

        if (shift.Status == ShiftStatuses.Open)
            throw new ValidationAppException("validation.shift_already_open");
        if (shift.Status != ShiftStatuses.Closed)
            throw new ValidationAppException("validation.shift_not_closed");

        var entryIds = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT id FROM journal_entries
            WHERE source_type = 'cash_shift' AND reference = @code
              AND reversal_of_id IS NULL AND NOT is_reversed
            """, new { code = shift.Code }, tx, cancellationToken: ct))).ToList();
        foreach (var entryId in entryIds)
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT fn_gl_reverse_entry(@entryId, @userId, @date::date)",
                new { entryId, userId, date = DateTime.Today }, tx, cancellationToken: ct));

        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE cashier_shifts SET status = 'open', closed_at = NULL, counted_cash = NULL,
                    variance = NULL, closed_by = NULL, auto_closed = false,
                    review_status = 'none', reviewed_at = NULL, reviewed_by = NULL,
                    reopened_by = @userId, reopened_at = now(), reopen_reason = @reason,
                    updated_by = @userId
                WHERE id = @shiftId
                """, new { userId, reason = reason.Trim(), shiftId }, tx, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.ConstraintName == "ux_shift_open")
        {
            throw new ValidationAppException("validation.shift_already_open");
        }

        // 0362: إعادة الفتح فترة فتح جديدة مستقلة، فلا تمتد نافذة تحصيل
        // الشفت فوق الشفتات التي جاءت بعده ولا يتكرر إيصال منها.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO shift_open_periods (id, shift_id, opened_at)
            VALUES (@periodId, @shiftId, now())
            """, new { periodId = Guid.CreateVersion7(), shiftId }, tx,
            cancellationToken: ct));

        // 0318: إعادة الفتح تجعل لقطة رصيد العملاء جيلاً سابقاً غير حالي
        // بلا حذف — العرض حي أثناء الفتح، وإعادة الإغلاق جيل جديد.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_customer_balance_snapshots SET is_current = false
            WHERE shift_id = @shiftId AND is_current
            """, new { shiftId }, tx, cancellationToken: ct));

        // 0345: إعادة الفتح تجعل لقطة التقرير جيلاً سابقاً بلا حذف —
        // العرض حي أثناء الفتح، وإعادة الإغلاق جيل جديد.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_report_snapshots SET is_current = false
            WHERE shift_id = @shiftId AND is_current
            """, new { shiftId }, tx, cancellationToken: ct));

        // 0281: إعادة الفتح تُلغي لقطة حالة سداد الخدمات — تُعاد عند الإغلاق التالي.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM shift_service_status WHERE shift_id = @shiftId", new { shiftId }, tx,
            cancellationToken: ct));

        // إعادة فتح الشفت: المتوقع يعود لأول المدة — وصفر للخزينة غير المتابَعة
        // (نفس قاعدة تقرير الشفت والإغلاق)؛ القيمة المخزّنة opening_cash لا تُمسّ.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_cash_counts c
            SET status = 'open', counted_cash = NULL, variance = NULL,
                expected_cash = CASE WHEN t.follow_in_shift THEN c.opening_cash ELSE 0 END,
                posted_at = NULL, posted_by = NULL, journal_entry_id = NULL
            FROM treasuries t
            WHERE c.shift_id = @shiftId AND t.id = c.treasury_id AND NOT t.payroll_only
            """, new { shiftId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM shift_review_items WHERE shift_id = @shiftId", new { shiftId }, tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (await GetShiftAsync(shiftId, ct))!;
    }
}

