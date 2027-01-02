using Dapper;
using Npgsql;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// قفل الشفت عند اعتماد المراجعة (بنود صاحب المشروع):
/// ١) عدّ الشفت يتقفل مرة واحدة — بعد اعتماد المراجعة ممنوع يتعدل، ولو لازم
///    فإعادة الفتح تعكس قيد الفرق ويتعمل من جديد (ReopenShiftAsync).
/// ٣) قبل اعتماد مراجعة أي شفت نبص على الفرق: يُعاد حساب المتوقع والفرق لكل
///    خزينة من الحركة الحالية داخل نافذة الشفت (فأي تعديل مسودة أثناء انتظار
///    المراجعة ينعكس)، ولو الفرق مش صفر يتعمل قيد عجز أو زيادة فورًا في نفس
///    الاعتماد ولا يُترك — وهو ما يفعله ReviewShiftAsync بعد هذا التحديث.
/// </summary>
public sealed partial class TreasuryRepository
{
    /// <summary>
    /// إعادة حساب المتوقع والفرق لعدّات الشفت المسودة قبل اعتماد المراجعة، بنفس
    /// معادلة الإغلاق: المتوقع = أول المدة (صفر لغير المتابَعة) + حركة الشفت،
    /// والمعدود كما سُجّل (أو المتوقع إن لم يُعدّ)، والفرق = المعدود − المتوقع.
    /// </summary>
    private static async Task RefreshDraftCountsForReviewAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, ShiftRow shift, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(Guid Id, Guid TreasuryId, decimal OpeningCash,
            bool FollowInShift, decimal? CountedCash)>(new CommandDefinition("""
            SELECT c.id, c.treasury_id, c.opening_cash, t.follow_in_shift, c.counted_cash
            FROM shift_cash_counts c
            JOIN treasuries t ON t.id = c.treasury_id
            WHERE c.shift_id = @shiftId AND c.status = 'draft' AND NOT t.payroll_only
            FOR UPDATE OF c
            """, new { shiftId = shift.Id }, tx, cancellationToken: ct));

        foreach (var row in rows)
        {
            var movement = await TreasuryMovementAsync(connection, tx, row.TreasuryId,
                shift.BranchId, shift.Id, shift.OpenedAt, shift.ClosedAt, ct,
                countExpenseDocuments: true);
            var opening = row.FollowInShift ? row.OpeningCash : 0m;
            var expected = Math.Round(opening + movement, 2, MidpointRounding.AwayFromZero);
            var counted = Math.Round(row.CountedCash ?? expected, 2,
                MidpointRounding.AwayFromZero);
            var variance = Math.Round(counted - expected, 2, MidpointRounding.AwayFromZero);
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE shift_cash_counts
                SET expected_cash = @expected, counted_cash = @counted, variance = @variance
                WHERE id = @id AND status = 'draft'
                """, new { expected, counted, variance, id = row.Id }, tx,
                cancellationToken: ct));
        }

        // إجماليات الشفت تتبع العدّات المحدّثة حتى لا يعرض الشفت فرقاً قديماً.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE cashier_shifts s
            SET expected_cash = x.expected, counted_cash = x.counted, variance = x.variance
            FROM (SELECT COALESCE(SUM(expected_cash), 0) AS expected,
                         COALESCE(SUM(counted_cash), 0) AS counted,
                         COALESCE(SUM(variance), 0) AS variance
                  FROM shift_cash_counts c
                  JOIN treasuries t ON t.id = c.treasury_id
                  WHERE c.shift_id = @shiftId AND NOT t.payroll_only) x
            WHERE s.id = @shiftId
            """, new { shiftId = shift.Id }, tx, cancellationToken: ct));
    }
}
