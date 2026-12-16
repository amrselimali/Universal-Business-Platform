using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// رصيد الخزينة المتاح **لكل فرع على حدة** حتى لو كانت الخزينة مشتركة:
/// داخل شفت مفتوح = آخر نقد معدود في آخر شفت مقفول لنفس الخزينة والفرع
/// + الوارد والصادر المسجل بين الإغلاق والفتح + حركة الشفت نفسه
/// + القيود اليدوية والمسودة غير الممثلة بسند أو مستند آخر
/// − مسودات مصروفات نفس الفرع غير المخصومة ضمناً في العدّ.
/// وبلا شفت مفتوح = رصيد الأستاذ المرحّل لنفس الفرع + المسودات الحديثة
/// لنفس الفرع فقط، فلا تحجز حركة فرع على فرع آخر ولا تخنق مسودة منسية
/// قديمة الرصيد للأبد.
/// فرع القيد وتاريخه من **رأس القيد** وحده — نفس مصدر شاشة المطابقة (0306):
/// القيد لا يدخل المتاح قبل تاريخه المحاسبي، ونوافذ الشفت والعدّ تبقى بوقت
/// الإنشاء والمستندات كما هي.
/// </summary>
public sealed partial class OperatingExpenseRepository
{
    // مسودة أقدم من ذلك بلا شفت مفتوح لا تحجز الرصيد: تُراجع أو تُلغى
    // من شاشتها، لكنها لا تمنع الصرف الحالي للأبد.
    private const int DraftReserveDays = 30;

    private static async Task LockTreasuryRowAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, CancellationToken ct)
    {
        if (tx is null) return;
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL lock_timeout = '5s'",
            transaction: tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT 1 FROM treasuries WHERE id = @treasuryId FOR UPDATE",
            new { treasuryId }, tx, cancellationToken: ct));
    }

    /// <summary>المتاح بلا شفت مفتوح، مقيداً بالفرع وبتاريخ معقول للمسودات.</summary>
    internal static async Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId, Guid? excludeExpenseId,
        CancellationToken ct)
    {
        await LockTreasuryRowAsync(connection, tx, treasuryId, ct);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT ROUND(
                COALESCE((SELECT SUM(l.debit - l.credit)
                          FROM journal_entry_lines l
                          JOIN journal_entries e ON e.id = l.entry_id
                          WHERE e.status = 'posted' AND l.account_id = t.account_id
                            AND e.branch_id = @branchId
                            AND e.entry_date <= @today::date), 0)
                + COALESCE((SELECT SUM(l.debit - l.credit)
                            FROM journal_entry_lines l
                            JOIN journal_entries e ON e.id = l.entry_id
                            WHERE e.status = 'draft' AND l.account_id = t.account_id
                              AND e.branch_id = @branchId
                              AND e.entry_date <= @today::date
                              AND e.created_at >= now() - make_interval(days => @draftDays)
                              AND (@excludeId::uuid IS NULL
                                   OR e.source_type <> 'operating_expense'
                                   OR e.source_id IS DISTINCT FROM @excludeId::uuid)), 0)
                + COALESCE((SELECT SUM(CASE
                            WHEN v.voucher_type = 'receipt'
                                THEN v.total_amount - v.provider_fee_total
                            WHEN v.voucher_type = 'payment' THEN -v.total_amount
                            WHEN v.voucher_type = 'transfer' AND v.treasury_id = t.id
                                THEN -(v.total_amount + v.fee_total)
                            WHEN v.voucher_type = 'transfer' AND v.to_treasury_id = t.id
                                THEN v.total_amount
                            ELSE 0 END)
                      FROM vouchers v
                      WHERE v.journal_entry_id IS NULL AND v.status IN ('draft', 'posted')
                        AND v.branch_id = @branchId
                        AND v.created_at >= now() - make_interval(days => @draftDays)
                        AND (v.treasury_id = t.id OR v.to_treasury_id = t.id)), 0)
                - COALESCE((SELECT SUM(o.total_amount) FROM operating_expenses o
                            WHERE o.treasury_id = t.id AND o.branch_id = @branchId
                              AND o.status = 'DRAFT'
                              AND o.created_at >= now() - make_interval(days => @draftDays)
                              AND (@excludeId::uuid IS NULL
                                   OR o.id <> @excludeId::uuid)), 0)
            , 2)
            FROM treasuries t WHERE t.id = @treasuryId
            """, new { treasuryId, branchId, excludeId = excludeExpenseId,
                draftDays = DraftReserveDays, today = DateTime.Today }, tx,
            cancellationToken: ct));
    }

    /// <summary>
    /// حركة نقدية مسجلة في نافذة زمنية لنفس الفرع لا تمثلها حركة الشفت:
    /// سندات بلا قيد أو بقيد، وقيود يدوية/مسودة على حساب الخزينة، مع
    /// استبعاد المصادر الممثلة أصلاً في حركة الشفت أو في خصم المسودات
    /// حتى لا تُحسب الحركة مرتين.
    /// </summary>
    private static async Task<decimal> RecordedMovementAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId, DateTimeOffset from,
        DateTimeOffset? until, bool includeVouchers, CancellationToken ct,
        bool journalDraftOnly = false) =>
        await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT
              CASE WHEN @includeVouchers THEN COALESCE((SELECT SUM(CASE
                        WHEN v.voucher_type = 'receipt'
                            THEN v.total_amount - v.provider_fee_total
                        WHEN v.voucher_type = 'payment' THEN -v.total_amount
                        WHEN v.voucher_type = 'transfer' AND v.treasury_id = @treasuryId
                            THEN -(v.total_amount + v.fee_total)
                        WHEN v.voucher_type = 'transfer' AND v.to_treasury_id = @treasuryId
                            THEN v.total_amount
                        ELSE 0 END)
                  FROM vouchers v
                  WHERE v.branch_id = @branchId AND v.status <> 'cancelled'
                    AND v.created_at > @from
                    AND (@until::timestamptz IS NULL OR v.created_at < @until::timestamptz)
                    AND (v.treasury_id = @treasuryId OR v.to_treasury_id = @treasuryId)
                    AND NOT EXISTS (SELECT 1 FROM operating_expenses o
                                    WHERE o.voucher_id = v.id)), 0)
              ELSE 0 END
              + COALESCE((SELECT SUM(l.debit - l.credit)
                  FROM journal_entry_lines l
                  JOIN journal_entries e ON e.id = l.entry_id
                  JOIN treasuries t ON t.id = @treasuryId AND t.account_id = l.account_id
                  WHERE e.branch_id = @branchId
                    AND e.entry_date <= @today::date
                    AND (e.status = 'draft' OR (NOT @journalDraftOnly AND e.status = 'posted'))
                    AND e.created_at > @from
                    AND (@until::timestamptz IS NULL OR e.created_at < @until::timestamptz)
                    AND e.source_type NOT IN ('voucher', 'operating_expense',
                        'employee_advance', 'cash_handover', 'clearing_settlement')), 0)
              - CASE WHEN @includeVouchers THEN COALESCE((SELECT SUM(h.amount + h.commission_amount)
                  FROM cash_handovers h
                  WHERE h.treasury_id = @treasuryId AND h.branch_id = @branchId
                    AND h.created_at > @from
                    AND (@until::timestamptz IS NULL OR h.created_at < @until::timestamptz)), 0)
              ELSE 0 END
              - CASE WHEN @includeVouchers THEN COALESCE((SELECT SUM(a.amount)
                  FROM employee_advances a
                  WHERE a.treasury_id = @treasuryId AND a.branch_id = @branchId
                    AND a.status = 'posted'
                    AND NOT EXISTS (SELECT 1 FROM treasury_methods m
                                    WHERE m.id = a.treasury_method_id
                                      AND m.clearing_account_id IS NOT NULL)
                    AND a.created_at > @from
                    AND (@until::timestamptz IS NULL OR a.created_at < @until::timestamptz)), 0)
              ELSE 0 END
              + CASE WHEN @includeVouchers THEN COALESCE((SELECT SUM(cs.amount)
                  FROM treasury_clearing_settlements cs
                  WHERE cs.treasury_id = @treasuryId AND cs.branch_id = @branchId
                    AND cs.created_at > @from
                    AND (@until::timestamptz IS NULL OR cs.created_at < @until::timestamptz)), 0)
              ELSE 0 END
            """, new { treasuryId, branchId, from, until, includeVouchers, journalDraftOnly,
                today = DateTime.Today }, tx,
            cancellationToken: ct));

    /// <summary>المتاح داخل شفت الفرع المفتوح وحده؛ null إن لا شفت مفتوحاً لهذا الفرع.</summary>
    private static async Task<decimal?> OpenShiftCashAvailableAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId, Guid? excludeExpenseId,
        CancellationToken ct)
    {
        var shift = await connection.QuerySingleOrDefaultAsync<(Guid ShiftId,
            DateTimeOffset OpenedAt, decimal? CountedCash, DateTimeOffset? ClosedAt,
            decimal GlOpening)>(new CommandDefinition("""
            SELECT s.id AS ShiftId, s.opened_at AS OpenedAt,
                   prev.counted_cash AS CountedCash, prev.closed_at AS ClosedAt,
                   COALESCE((SELECT SUM(l.debit - l.credit)
                             FROM journal_entry_lines l
                             JOIN journal_entries e ON e.id = l.entry_id
                             WHERE e.status = 'posted' AND l.account_id = t.account_id
                               AND e.branch_id = @branchId
                               AND e.entry_date <= @today::date
                               AND e.created_at < s.opened_at), 0) AS GlOpening
            FROM cashier_shifts s
            JOIN treasuries t ON t.id = @treasuryId
            LEFT JOIN LATERAL (
                SELECT c.counted_cash, p.closed_at
                FROM shift_cash_counts c
                JOIN cashier_shifts p ON p.id = c.shift_id
                WHERE c.treasury_id = t.id AND p.branch_id = @branchId
                  AND p.status = 'closed' AND c.counted_cash IS NOT NULL
                  AND p.closed_at < s.opened_at
                ORDER BY p.closed_at DESC LIMIT 1) prev ON true
            WHERE s.status = 'open' AND s.branch_id = @branchId
            """, new { treasuryId, branchId, today = DateTime.Today }, tx,
            cancellationToken: ct));
        if (shift.ShiftId == Guid.Empty) return null;

        // أول المدة: آخر نقد معدود لنفس الخزينة والفرع + المسجل بين
        // الإغلاق والفتح؛ وبلا عدّ سابق: رصيد الأستاذ المرحّل لنفس الفرع
        // قبل الفتح + القيود المسودة/اليدوية غير الممثلة فيه.
        decimal opening;
        if (shift.CountedCash is { } counted && shift.ClosedAt is { } closedAt)
            opening = counted + await RecordedMovementAsync(connection, tx, treasuryId,
                branchId, closedAt, shift.OpenedAt, true, ct);
        else
            opening = shift.GlOpening + await RecordedMovementAsync(connection, tx,
                treasuryId, branchId, DateTimeOffset.MinValue, shift.OpenedAt, false, ct, true);

        var movement = await TreasuryRepository.TreasuryMovementAsync(connection, tx,
            treasuryId, branchId, shift.ShiftId, shift.OpenedAt, null, ct);
        // قيود يدوية ومسودة أثناء الشفت لا تراها حركة السندات.
        var journalMovement = await RecordedMovementAsync(connection, tx, treasuryId,
            branchId, shift.OpenedAt.AddTicks(-1), null, false, ct);

        // مسودات مصروفات نفس الفرع فقط، مرة واحدة: القديمة المخصومة ضمناً
        // في آخر عدّ لا تُخصم ثانية، والجديدة داخل الشفت أو بعد العدّ تُخصم.
        var draftExpenses = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(o.total_amount), 0) FROM operating_expenses o
            WHERE o.treasury_id = @treasuryId AND o.branch_id = @branchId
              AND o.status = 'DRAFT'
              AND (@excludeId::uuid IS NULL OR o.id <> @excludeId::uuid)
              AND NOT EXISTS (
                    SELECT 1 FROM shift_cash_counts pc
                    JOIN cashier_shifts prev ON prev.id = pc.shift_id
                    WHERE pc.treasury_id = o.treasury_id
                      AND pc.counted_cash IS NOT NULL
                      AND prev.status = 'closed' AND prev.branch_id = o.branch_id
                      AND prev.closed_at >= o.created_at
                      AND prev.closed_at < @openedAt)
            """, new { treasuryId, branchId, excludeId = excludeExpenseId,
                openedAt = shift.OpenedAt }, tx, cancellationToken: ct));

        return Math.Round(opening + movement + journalMovement - draftExpenses, 2,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// لا صرف نقدي فوق متاح خزينة الفرع. طريقة بحساب وسيط (بطاقة/محفظة)
    /// لا تمس نقد الدرج فلا تُفحص عليه.
    /// </summary>
    internal static async Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid? treasuryId, Guid branchId, decimal total,
        Guid? excludeExpenseId, CancellationToken ct, Guid? treasuryMethodId = null)
    {
        if (treasuryId is not { } id) return;
        total = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        if (total <= 0) return;

        await LockTreasuryRowAsync(connection, tx, id, ct);

        if (treasuryMethodId is { } methodId)
        {
            var clearing = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                "SELECT clearing_account_id FROM treasury_methods WHERE id = @methodId",
                new { methodId }, tx, cancellationToken: ct));
            if (clearing is not null) return;
        }

        var available = await OpenShiftCashAvailableAsync(connection, tx, id, branchId,
                            excludeExpenseId, ct)
                        ?? await TreasuryAvailableBalanceAsync(connection, tx, id, branchId,
                            excludeExpenseId, ct);
        if (available >= total) return;

        var name = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name_ar FROM treasuries WHERE id = @id", new { id }, tx,
            cancellationToken: ct)) ?? "";
        throw new ValidationAppException("validation.expense_treasury_balance",
            new Dictionary<string, string>
            {
                ["treasury"] = name,
                ["available"] = available.ToString("N2"),
                ["required"] = total.ToString("N2")
            });
    }

    private static Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, OperatingExpenseInput input, Guid? excludeExpenseId,
        CancellationToken ct) =>
        EnsureTreasuryCoversAsync(connection, tx, input.TreasuryId, input.BranchId,
            input.Lines.Sum(l => l.Amount), excludeExpenseId, ct, input.TreasuryMethodId);
}
