using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من TreasuryRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class TreasuryRepository
{
    /// <summary>
    /// حفظ النقد المعدود لخزينة في الشفت المفتوح فور الكتابة (مسودة) مع حساب الفرق،
    /// حتى لا يضيع ما سجّله المستخدم عند إعادة فتح التقرير أو طباعته — 0095.
    /// </summary>
    public async Task<bool> SaveCashCountAsync(Guid shiftId, Guid treasuryId,
        decimal countedCash, CancellationToken ct = default)
    {
        if (countedCash < 0) throw new ValidationAppException("validation.shift_counted_cash");
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الشفت المفتوح فقط يقبل العدّ (مسودة قبل الإغلاق).
        var shift = await connection.QuerySingleOrDefaultAsync<(DateTimeOffset OpenedAt,
            DateTimeOffset? ClosedAt, Guid BranchId)>(new CommandDefinition("""
            SELECT opened_at AS OpenedAt, closed_at AS ClosedAt, branch_id AS BranchId
            FROM cashier_shifts WHERE id = @shiftId AND status = 'open'
            FOR UPDATE
            """, new { shiftId }, tx, cancellationToken: ct));
        if (shift.OpenedAt == default) { await tx.RollbackAsync(ct); return false; }

        var row = await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal OpeningCash, bool FollowInShift)>(
            new CommandDefinition("""
            SELECT c.id AS Id, c.opening_cash AS OpeningCash, t.follow_in_shift AS FollowInShift
            FROM shift_cash_counts c
            JOIN treasuries t ON t.id = c.treasury_id
            WHERE c.shift_id = @shiftId AND c.treasury_id = @treasuryId
              AND NOT t.payroll_only
            FOR UPDATE OF c
            """, new { shiftId, treasuryId }, tx, cancellationToken: ct));
        if (row.Id == Guid.Empty) { await tx.RollbackAsync(ct); return false; }

        // القيم تُحسب ديناميكيًا عند كل حفظ: أي إيصال/عمولة/تسليم جديد ينعكس فورًا
        // على حركة اليوم والنقد المتوقع والفرق بدون انتظار إغلاق الشفت.
        var movement = await TreasuryMovementAsync(connection, tx, treasuryId, shift.BranchId,
            shiftId, shift.OpenedAt, null, ct, countExpenseDocuments: true);
        // الخزينة غير المتابَعة: أول مدتها صفر — نفس قاعدة تقرير الشفت والإغلاق.
        var opening = row.FollowInShift ? row.OpeningCash : 0m;
        var expected = Math.Round(opening + movement, 2,
            MidpointRounding.AwayFromZero);
        var counted = Math.Round(countedCash, 2, MidpointRounding.AwayFromZero);
        var variance = Math.Round(counted - expected, 2, MidpointRounding.AwayFromZero);

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_cash_counts
            SET expected_cash = @expected, counted_cash = @counted, variance = @variance
            WHERE id = @id
            """, new { expected, counted, variance, id = row.Id }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<ShiftCashCount>> ListCashCountsAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await QueryCashCountsAsync(connection, shiftId, null, ct);
    }
}
