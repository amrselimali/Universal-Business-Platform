using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// إصلاح فرق تسوية شراء خدمة أخرى القديم — 0323: معاينة أولاً، ثم إنشاء
/// booking_payments فقط مرتبطاً بإيصال التحصيل القائم. لا إيصال ولا حركة
/// خزينة ولا قيد جديد ولا حذف. إن وقعت التسوية في شفت مغلق تُحدَّث لقطتا
/// حالة سداد الخدمات ورصيد العميل لذلك الشفت داخل المعاملة نفسها.
/// </summary>
public sealed partial class TreasuryRepository
{
    private sealed class DifferenceRepairRow : SettlementDifferenceRepairRow
    {
        public string BookingStatus { get; set; } = "";
        public string BookingSource { get; set; } = "";
        public Guid BookingCustomerId { get; set; }
        public Guid BookingBranchId { get; set; }
        public decimal SettledAmount { get; set; }
        public decimal TotalRefund { get; set; }
        public string? VoucherStatus { get; set; }
        public decimal? VoucherTotal { get; set; }
        public Guid? VoucherBranchId { get; set; }
        public Guid? VoucherPartyId { get; set; }
        public bool AlreadyAllocated { get; set; }
        public bool LaterSettled { get; set; }
        public Guid? ClosedShiftId { get; set; }
    }

    private const string DifferenceRepairSql = """
        SELECT s.id AS SettlementId, s.doc_date AS DocDate,
               s.branch_id AS BranchId, br.name_ar AS BranchName,
               s.customer_id AS CustomerId, c.name_ar AS CustomerName,
               s.new_booking_id AS NewBookingId, b.doc_no AS NewBookingNo,
               s.voucher_id AS VoucherId, v.doc_no AS VoucherNo,
               b.total_amount AS OfferTotal, b.deposit_amount AS DepositAmount,
               cl.amount AS CollectedDifference,
               COALESCE(bal.remaining_amount, 0) AS DueBefore,
               b.status AS BookingStatus, b.source AS BookingSource,
               b.customer_id AS BookingCustomerId, b.branch_id AS BookingBranchId,
               b.settled_amount AS SettledAmount, s.total_refund AS TotalRefund,
               v.status AS VoucherStatus, v.total_amount AS VoucherTotal,
               v.branch_id AS VoucherBranchId, v.party_id AS VoucherPartyId,
               EXISTS (SELECT 1 FROM booking_payments bp
                       WHERE bp.booking_id = b.id
                         AND (bp.voucher_id = s.voucher_id
                              OR bp.source_settlement_id = s.id))
                   AS AlreadyAllocated,
               (b.settled_amount > 0
                OR EXISTS (SELECT 1 FROM customer_account_settlement_lines sl
                           WHERE sl.booking_id = b.id)
                OR EXISTS (SELECT 1 FROM reservation_adjustments ra
                           WHERE ra.booking_id = b.id AND ra.kind = 'SETTLEMENT'))
                   AS LaterSettled,
               (SELECT sh.id FROM cashier_shifts sh
                WHERE sh.branch_id = s.branch_id AND sh.status = 'closed'
                  AND sh.opened_at <= s.created_at
                  AND sh.closed_at >= s.created_at
                ORDER BY sh.opened_at DESC LIMIT 1) AS ClosedShiftId
        FROM customer_account_settlements s
        JOIN customer_account_settlement_cash_lines cl
          ON cl.settlement_id = s.id AND cl.direction = 'collect'
        JOIN bookings b ON b.id = s.new_booking_id
        JOIN customers c ON c.id = s.customer_id
        JOIN branches br ON br.id = s.branch_id
        LEFT JOIN vouchers v ON v.id = s.voucher_id
        LEFT JOIN v_customer_booking_balances bal ON bal.booking_id = b.id
        WHERE s.settlement_type = 'new_booking' AND s.new_booking_id IS NOT NULL
          AND (@allBranches OR s.branch_id = ANY(@branchIds))
          AND (@branchId::uuid IS NULL OR s.branch_id = @branchId::uuid)
          AND (@settlementIds::uuid[] IS NULL
               OR s.id = ANY(@settlementIds::uuid[]))
        ORDER BY s.doc_date DESC, s.created_at DESC
        LIMIT 500
        """;

    public async Task<IReadOnlyList<SettlementDifferenceRepairRow>>
        PreviewSettlementDifferenceRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await LoadDifferenceRepairRowsAsync(connection, null, branchIds,
            allBranches, branchId, null, ct);
        return rows.Cast<SettlementDifferenceRepairRow>().ToList();
    }

    public async Task<SettlementDifferenceRepairResult>
        ApplySettlementDifferenceRepairAsync(
            IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
            IReadOnlyCollection<Guid> settlementIds, Guid userId,
            CancellationToken ct = default)
    {
        var result = new SettlementDifferenceRepairResult();
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // قفل التسويات والحجوزات والإيصالات المختارة قبل إعادة فحص الأهلية
        // حتى لا يتكرر التخصيص عند تطبيقين متزامنين.
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT s.id FROM customer_account_settlements s
            JOIN bookings b ON b.id = s.new_booking_id
            LEFT JOIN vouchers v ON v.id = s.voucher_id
            WHERE s.id = ANY(@settlementIds)
            FOR UPDATE OF s, b
            """, new { settlementIds = settlementIds.ToArray() }, tx,
            cancellationToken: ct));
        var rows = await LoadDifferenceRepairRowsAsync(connection, tx, branchIds,
            allBranches, branchId, settlementIds, ct);
        var closedShiftIds = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (!row.IsEligible || row.VoucherId is not { } voucherId)
            {
                result.Exceptions++;
                continue;
            }
            var inserted = await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO booking_payments
                    (booking_id, voucher_id, amount, created_by, notes,
                     allocation_kind, source_settlement_id)
                VALUES (@bookingId, @voucherId, @amount, @userId,
                        'فرق تسوية شراء خدمة أخرى — إصلاح قديم',
                        'settlement_difference', @settlementId)
                ON CONFLICT DO NOTHING
                """, new
            {
                bookingId = row.NewBookingId, voucherId,
                amount = row.CollectedDifference, userId,
                settlementId = row.SettlementId
            }, tx, cancellationToken: ct));
            if (inserted == 0)
            {
                result.Exceptions++;
                continue;
            }
            result.SettlementsApplied++;
            result.AllocationsCreated += inserted;
            result.AllocatedAmount += row.CollectedDifference;
            if (row.ClosedShiftId is { } shiftId) closedShiftIds.Add(shiftId);
        }
        // تسويات مختارة خارج النطاق/غير موجودة تُحسب استثناءات لا تُطبق.
        result.Exceptions += Math.Max(settlementIds.Count - rows.Count, 0);
        foreach (var shiftId in closedShiftIds)
        {
            var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(
                new CommandDefinition(ShiftSelect + " WHERE s.id = @shiftId",
                    new { shiftId }, tx, cancellationToken: ct));
            if (shift is not null)
            {
                await RefreshDoctorRepairSnapshotsAsync(connection, tx, shift,
                    userId, ct);
                await CaptureRepairReportSnapshotAsync(connection, tx, shift,
                    "settlement_difference_repair", userId, ct);
            }
        }
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task<List<DifferenceRepairRow>> LoadDifferenceRepairRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx,
        IReadOnlyCollection<Guid> branchIds, bool allBranches, Guid? branchId,
        IReadOnlyCollection<Guid>? settlementIds, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<DifferenceRepairRow>(
            new CommandDefinition(DifferenceRepairSql, new
            {
                branchIds = branchIds.ToArray(), allBranches, branchId,
                settlementIds = settlementIds?.ToArray()
            }, tx, cancellationToken: ct))).ToList();
        foreach (var row in rows)
        {
            row.DueAfter = Math.Max(row.DueBefore - row.CollectedDifference, 0);
            row.ReasonCode = DifferenceRepairReason(row);
            row.IsEligible = row.ReasonCode == "eligible";
        }
        return rows;
    }

    private static string DifferenceRepairReason(DifferenceRepairRow row)
    {
        if (row.AlreadyAllocated) return "already_allocated";
        if (row.VoucherId is null || row.VoucherStatus is null or "cancelled" or "reversed"
            || row.VoucherBranchId != row.BranchId
            || row.VoucherPartyId != row.CustomerId)
            return "voucher_invalid";
        if (row.BookingStatus is "draft" or "cancelled" or "reversed"
            || row.BookingSource == BookingSources.Appointment
            || row.BookingCustomerId != row.CustomerId
            || row.BookingBranchId != row.BranchId)
            return "booking_invalid";
        if (row.LaterSettled) return "later_settled";
        // الفرق المحصّل يجب أن يساوي قيمة العرض ناقص مستحق العميل، وأن
        // يساوي إجمالي الإيصال؛ غير ذلك حالة لا تُصلح تلقائياً.
        if (row.CollectedDifference <= 0
            || row.VoucherTotal != row.CollectedDifference
            || Math.Round(row.OfferTotal - row.TotalRefund, 2)
               != row.CollectedDifference
            || row.DepositAmount != Math.Min(row.TotalRefund, row.OfferTotal))
            return "amount_mismatch";
        if (row.DueBefore < row.CollectedDifference)
            return "due_less_than_difference";
        return "eligible";
    }
}
