using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// لقطة رصيد عملاء تقرير الشفت (0318): عند الإغلاق تُحفظ داخل معاملة الإغلاق
/// نفسها رصيد كل عميل ظاهر في التقرير بفرع الشفت، بالحساب المشترك نفسه
/// للعرض الحي، فترى المراجعة وAudit رصيد الإغلاق ولا يدخل عليه شغل لاحق.
/// الشفت المفتوح حي، وإعادة الفتح تجعل اللقطة جيلاً سابقاً بلا حذف،
/// وإعادة الإغلاق جيلاً جديداً. الشفت القديم المغلق بلا لقطة تُحفظ له لقطة
/// من الرصيد الحالي عند أول فتح لتقريره، بوقت حفظها الفعلي، ثم تثبت.
/// </summary>
public sealed partial class TreasuryRepository
{
    /// <summary>
    /// عملاء تقرير الشفت: نفس مصادر سطور التقرير (إيصالات، فواتير بيع،
    /// تنفيذات، تحويلات من/إلى، تسويات، استرداد دكتور، جلسات موظفين،
    /// تحميلات) داخل نافذة الشفت وفرعه، بلا تكرار وبلا صفوف بلا عميل.
    /// </summary>
    private const string ReportCustomerIdsSql = """
        SELECT DISTINCT customer_id FROM (
            SELECT CASE WHEN v.party_type = 'C' THEN v.party_id END AS customer_id
            FROM vouchers v
            WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
              AND v.status <> 'cancelled' AND v.created_at >= @openedAt
              AND v.created_at <= @until
              AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                              WHERE bs.voucher_id = v.id)
            UNION ALL
            SELECT d.customer_id FROM commercial_documents d
            WHERE d.branch_id = @branchId AND d.doc_type = 'sales_invoice'
              AND d.status <> 'cancelled' AND d.created_at >= @openedAt
              AND d.created_at <= @until
            UNION ALL
            SELECT b.customer_id
            FROM booking_executions be
            JOIN bookings b ON b.id = be.booking_id
            WHERE be.branch_id = @branchId AND be.status IN ('draft', 'posted')
              AND (be.shift_id = @shiftId
                   OR (be.shift_id IS NULL AND be.created_at >= @openedAt
                       AND be.created_at <= @until))
            UNION ALL
            SELECT st.from_customer_id FROM service_transfers st
            WHERE st.branch_id = @branchId AND st.status IN ('draft', 'posted')
              AND st.created_at >= @openedAt AND st.created_at <= @until
            UNION ALL
            SELECT st.to_customer_id FROM service_transfers st
            WHERE st.branch_id = @branchId AND st.status IN ('draft', 'posted')
              AND st.created_at >= @openedAt AND st.created_at <= @until
            UNION ALL
            SELECT s.customer_id FROM customer_account_settlements s
            WHERE s.branch_id = @branchId AND s.created_at >= @openedAt
              AND s.created_at <= @until
            UNION ALL
            SELECT CASE WHEN v.party_type = 'C' THEN v.party_id END
            FROM vouchers v
            WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
              AND v.is_shift_settlement AND v.status <> 'cancelled'
              AND v.created_at >= @openedAt AND v.created_at <= @until
            UNION ALL
            SELECT es.customer_id FROM employee_sessions es
            WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
              AND (es.shift_id = @shiftId
                   OR (es.shift_id IS NULL AND es.created_at >= @openedAt
                       AND es.created_at <= @until))
            UNION ALL
            SELECT bc.customer_id FROM booking_charges bc
            WHERE bc.shift_id = @shiftId AND bc.status <> 'cancelled'
        ) report_customers
        WHERE customer_id IS NOT NULL
        """;

    /// <summary>
    /// حفظ لقطة جيل جديد لكل عملاء التقرير بإدخال جماعي داخل معاملة القائم
    /// بالإغلاق/أول فتح — استعلام تجميعي واحد للسطور، لا استعلام لكل عميل.
    /// عميل بلا رصيد له رأس لقطة فارغ يميز الصفر عن غياب اللقطة.
    /// </summary>
    private static async Task CaptureShiftBalanceSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid shiftId,
        Guid branchId, DateTimeOffset openedAt, DateTimeOffset until,
        DateTimeOffset? shiftClosedAt, Guid userId, string source,
        CancellationToken ct)
    {
        var customerIds = (await connection.QueryAsync<Guid>(new CommandDefinition(
            ReportCustomerIdsSql,
            new { shiftId, branchId, openedAt, until }, tx, cancellationToken: ct)))
            .ToArray();
        if (customerIds.Length == 0) return;

        var generation = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COALESCE(MAX(generation), 0) + 1
            FROM shift_customer_balance_snapshots WHERE shift_id = @shiftId
            """, new { shiftId }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO shift_customer_balance_snapshots
                (id, shift_id, customer_id, branch_id, customer_name, branch_name,
                 generation, is_current, source, shift_closed_at, captured_at,
                 captured_by, unallocated_advance_amount)
            SELECT gen_random_uuid(), @shiftId, c.id, @branchId, c.name_ar,
                   b.name_ar, @generation, true, @source, @shiftClosedAt,
                   now(), @userId,
                   COALESCE((SELECT SUM(m.amount)
                             FROM customer_unallocated_advance_movements m
                             LEFT JOIN vouchers v ON v.id = m.voucher_id
                             WHERE m.branch_id = @branchId AND m.customer_id = c.id
                               AND m.status = 'active'
                               AND (v.id IS NULL OR (v.status IN ('draft', 'posted')
                                    AND NOT v.is_reversed))), 0)
            FROM customers c CROSS JOIN branches b
            WHERE c.id = ANY(@customerIds) AND b.id = @branchId
            """, new
        {
            shiftId, branchId, customerIds, generation, source, shiftClosedAt, userId
        }, tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition(
            CustomerBalanceSql.CalcCte + """
            INSERT INTO shift_customer_balance_snapshot_lines
                (id, snapshot_id, booking_id, booking_no, booking_date,
                 booking_line_id, item_id, item_code, item_name, unit_price,
                 remaining_qty, uncollected_amount, overpaid_amount,
                 due_to_customer, unpaid_amount)
            SELECT gen_random_uuid(), h.id, bl.booking_id, bl.booking_no,
                   bl.booking_date, bl.booking_line_id, bl.item_id,
                   bl.item_code, bl.item_name, bl.unit_price,
                   bl.remaining_qty, bl.uncollected_amount,
                   bl.overpaid_amount, bl.due_to_customer,
                   bl.uncollected_amount - bl.overpaid_amount
            FROM balance_lines bl
            JOIN shift_customer_balance_snapshots h
              ON h.shift_id = @shiftId AND h.generation = @generation
             AND h.customer_id = bl.customer_id
            """, new { branchId, customerIds, shiftId, generation }, tx,
            cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE shift_customer_balance_snapshots h
            SET total_unpaid = COALESCE((
                SELECT SUM(l.unpaid_amount)
                FROM shift_customer_balance_snapshot_lines l
                WHERE l.snapshot_id = h.id), 0)
            WHERE h.shift_id = @shiftId AND h.generation = @generation
            """, new { shiftId, generation }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// شفت قديم مغلق بلا لقطة: حفظ لقطة الرصيد الحالي لعملاء تقريره عند أول
    /// فتح، ذرياً بقفل صف الشفت حتى لا تتكرر عند فتح متزامن من أكثر من
    /// مستخدم. لا تُحفظ لقطة لشفت مفتوح بهذه الطريقة، ولا يتغير أي حساب
    /// أو اعتماد للشفت القديم — الحفظ إضافة فقط.
    /// </summary>
    public async Task EnsureLegacyShiftBalanceSnapshotAsync(
        Guid shiftId, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(
            new CommandDefinition(
                ShiftSelect + " WHERE s.id = @shiftId FOR UPDATE OF s",
                new { shiftId }, tx, cancellationToken: ct))
            ?? throw new NotFoundAppException();
        if (shift.Status == ShiftStatuses.Closed)
        {
            var hasCurrent = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                    SELECT EXISTS (SELECT 1 FROM shift_customer_balance_snapshots
                                   WHERE shift_id = @shiftId AND is_current)
                    """, new { shiftId }, tx, cancellationToken: ct));
            if (!hasCurrent)
                await CaptureShiftBalanceSnapshotAsync(connection, tx, shiftId,
                    shift.BranchId, shift.OpenedAt,
                    shift.ClosedAt ?? DateTimeOffset.UtcNow, shift.ClosedAt,
                    userId, "legacy_first_open", ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// رصيد عميل من تقرير شفت: المفتوح حي لحظة الضغط، والمغلق لقطته
    /// المحفوظة فقط بلا إعادة حساب. عميل ظهر في التقرير بعد اللقطة يعرض
    /// رصيده الحالي مع علم صريح بذلك.
    /// </summary>
    public async Task<CustomerServiceBalance?> GetShiftCustomerBalanceAsync(
        Guid shiftId, Guid customerId, Guid userId, CancellationToken ct = default)
    {
        var shift = await GetShiftAsync(shiftId, ct)
                    ?? throw new NotFoundAppException();
        if (shift.Status != ShiftStatuses.Closed)
            return await LiveCustomerBalanceAsync(shift.BranchId, customerId, ct);

        // شفت قديم لم تُحفظ لقطته بعد (فتح الحوار قبل التقرير مثلاً):
        // نفس حفظ أول فتح، ذرياً وبلا تكرار.
        await EnsureLegacyShiftBalanceSnapshotAsync(shiftId, userId, ct);

        await using var connection = await _factory.OpenAsync(ct);
        var head = await connection.QuerySingleOrDefaultAsync<CustomerServiceBalance>(
            new CommandDefinition("""
                SELECT h.customer_id AS CustomerId, h.customer_name AS CustomerName,
                       (SELECT NULLIF(BTRIM(c.custom_fields ->> d.field_key), '')
                        FROM custom_field_definitions d
                        WHERE d.entity_name = 'customers' AND d.is_active
                          AND (d.field_key ILIKE '%paper%'
                               OR d.field_key ILIKE '%waraq%'
                               OR d.label_ar LIKE '%ورق%'
                               OR d.label_en ILIKE '%paper%')
                        ORDER BY d.sort_order, d.field_key LIMIT 1) AS CustomerPaperCode,
                       c.phone AS CustomerPhone,
                       h.branch_id AS BranchId, h.branch_name AS BranchName,
                       CASE WHEN h.source = 'legacy_first_open'
                            THEN 'legacy_snapshot'
                            WHEN h.source = 'repair' THEN 'repair_snapshot'
                            WHEN h.source = 'review_edit'
                                THEN 'review_edit_snapshot'
                            ELSE 'close_snapshot' END AS Source,
                       h.generation AS Generation,
                       h.shift_closed_at AS ShiftClosedAt,
                       h.captured_at AS CapturedAt,
                       h.unallocated_advance_amount AS UnallocatedAdvanceAmount,
                       u.username AS CapturedByName
                FROM shift_customer_balance_snapshots h
                LEFT JOIN customers c ON c.id = h.customer_id
                LEFT JOIN users u ON u.id = h.captured_by
                WHERE h.shift_id = @shiftId AND h.customer_id = @customerId
                  AND h.is_current AND h.branch_id = @branchId
                """, new { shiftId, customerId, branchId = shift.BranchId },
                cancellationToken: ct));
        if (head is null)
        {
            var live = await LiveCustomerBalanceAsync(shift.BranchId, customerId, ct);
            if (live is not null) live.Source = CustomerBalanceSources.LiveNotInSnapshot;
            return live;
        }

        var lines = await connection.QueryAsync<CustomerServiceBalanceLine>(
            new CommandDefinition("""
                SELECT h.customer_id AS CustomerId, l.booking_id AS BookingId,
                       l.booking_no AS BookingNo, l.booking_date AS BookingDate,
                       l.booking_line_id AS BookingLineId, l.item_id AS ItemId,
                       l.item_code AS ItemCode, l.item_name AS ItemName,
                       l.unit_price AS UnitPrice,
                       l.remaining_qty AS RemainingQty,
                       l.uncollected_amount AS UncollectedAmount,
                       l.overpaid_amount AS OverpaidAmount,
                       l.due_to_customer AS DueToCustomer
                FROM shift_customer_balance_snapshot_lines l
                JOIN shift_customer_balance_snapshots h ON h.id = l.snapshot_id
                JOIN bookings bk ON bk.id = l.booking_id
                WHERE h.shift_id = @shiftId AND h.customer_id = @customerId
                  AND h.is_current
                  -- لقطة قديمة قبل استبعاد المواعيد: سطور الموعد لا تُعرض
                  -- ولا تدخل الإجمالي، دون حذفها أو مساس بحساب الشفت.
                  AND bk.source <> 'appointment' AND bk.starts_at IS NULL
                ORDER BY l.item_name, l.item_code, l.booking_date, l.booking_no
                """, new { shiftId, customerId }, cancellationToken: ct));
        var lineList = lines.ToList();
        // لقطة ملتقطة قبل 0367 لشفت لم تُعتمد مراجعته: الجلسة العلاجية
        // فيها غير مسددة رغم تحميلها على الموظف، فيُصحح عرض حجوزاتها
        // وحدها من الحساب الحي؛ المعتمد لا تُمس لقطته المجمدة.
        if (shift.ReviewStatus != ShiftReviewStatuses.Reviewed)
            lineList = await CorrectTreatmentBalanceLinesAsync(
                connection, shift.BranchId, customerId, lineList, ct);
        head.Rows = CustomerBalanceSql.Aggregate(lineList);
        return head;
    }

    private static async Task<List<CustomerServiceBalanceLine>>
        CorrectTreatmentBalanceLinesAsync(NpgsqlConnection connection,
            Guid branchId, Guid customerId,
            List<CustomerServiceBalanceLine> lines, CancellationToken ct)
    {
        if (lines.Count == 0) return lines;
        var treatmentBookings = (await connection.QueryAsync<Guid>(
            new CommandDefinition("""
                SELECT DISTINCT booking_id FROM booking_lines
                WHERE booking_id = ANY(@bookingIds)
                  AND operation_type = 'treatment'
                """, new { bookingIds = lines.Select(l => l.BookingId).Distinct().ToArray() },
                cancellationToken: ct))).ToHashSet();
        if (treatmentBookings.Count == 0) return lines;
        var live = await connection.QueryAsync<CustomerServiceBalanceLine>(
            new CommandDefinition(CustomerBalanceSql.LinesSelect,
                new { branchId, customerIds = new[] { customerId } },
                cancellationToken: ct));
        return lines.Where(l => !treatmentBookings.Contains(l.BookingId))
            .Concat(live.Where(l => treatmentBookings.Contains(l.BookingId)))
            .ToList();
    }

    private async Task<CustomerServiceBalance?> LiveCustomerBalanceAsync(
        Guid branchId, Guid customerId, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var head = await connection.QuerySingleOrDefaultAsync<CustomerServiceBalance>(
            new CommandDefinition("""
                SELECT c.id AS CustomerId, c.name_ar AS CustomerName,
                       (SELECT NULLIF(BTRIM(c.custom_fields ->> d.field_key), '')
                        FROM custom_field_definitions d
                        WHERE d.entity_name = 'customers' AND d.is_active
                          AND (d.field_key ILIKE '%paper%'
                               OR d.field_key ILIKE '%waraq%'
                               OR d.label_ar LIKE '%ورق%'
                               OR d.label_en ILIKE '%paper%')
                        ORDER BY d.sort_order, d.field_key LIMIT 1) AS CustomerPaperCode,
                       c.phone AS CustomerPhone,
                       b.id AS BranchId, b.name_ar AS BranchName
                FROM customers c CROSS JOIN branches b
                WHERE c.id = @customerId AND b.id = @branchId
                """, new { branchId, customerId }, cancellationToken: ct));
        if (head is null) return null;
        var lines = await connection.QueryAsync<CustomerServiceBalanceLine>(
            new CommandDefinition(CustomerBalanceSql.LinesSelect,
                new { branchId, customerIds = new[] { customerId } },
                cancellationToken: ct));
        head.Rows = CustomerBalanceSql.Aggregate(lines);
        head.UnallocatedAdvanceAmount = await UnallocatedAdvanceLedger.BalanceAsync(
            connection, branchId, customerId, ct);
        head.Source = CustomerBalanceSources.Live;
        return head;
    }
}
