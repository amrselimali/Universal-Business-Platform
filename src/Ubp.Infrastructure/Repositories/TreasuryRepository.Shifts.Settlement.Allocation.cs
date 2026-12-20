using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تخصيص دفعة/تسوية الدكتور الخارجي على حجوزاته — 0321. السندات كانت تسوّي
/// حساب الشفت محاسبياً دون booking_payments، فبقي الحجز غير مسدد في
/// تحصيلات مستحقة وتقرير الشفت والخدمات المحجوزة. التخصيص لا ينشئ تحصيلاً
/// ولا إيراداً ولا يغير الخزينة/حساب الدكتور؛ يربط السند القائم بالحجز فقط.
/// </summary>
public sealed partial class TreasuryRepository
{
    private sealed class DoctorAllocationSource
    {
        public Guid VoucherId { get; set; }
        public string Kind { get; set; } = "";
        public decimal Allocatable { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class DoctorAllocationTarget
    {
        public Guid BookingId { get; set; }
        public decimal ExecutedDue { get; set; }
        public decimal RemainingDue { get; set; }
    }

    private sealed class DoctorAllocationPlan
    {
        public decimal Revenues { get; set; }
        public decimal InvoiceRevenues { get; set; }
        public decimal AdvanceUnallocated { get; set; }
        public decimal SettlementUnallocated { get; set; }
        public decimal ExecutedDue { get; set; }
        public bool SettlementVoucherInvalid { get; set; }
        public List<(DoctorAllocationSource Source, Guid BookingId, decimal Amount)>
            Lines { get; } = new();
        public decimal Allocatable => Lines.Sum(l => l.Amount);
    }

    private static async Task<DoctorAllocationPlan> BuildDoctorAllocationPlanAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, ShiftRow shift,
        Guid customerId, CancellationToken ct)
    {
        var plan = new DoctorAllocationPlan();
        var (revenues, _) = await SettlementTotalsAsync(connection, tx, shift,
            customerId, ct);
        plan.Revenues = revenues;
        plan.InvoiceRevenues = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
                SELECT COALESCE(SUM(d.total), 0) FROM commercial_documents d
                WHERE d.branch_id = @branchId AND d.customer_id = @customerId
                  AND d.doc_type = 'sales_invoice' AND d.status = 'posted'
                  AND d.created_at >= @openedAt
                  AND (@until::timestamptz IS NULL OR d.created_at <= @until::timestamptz)
                """, new
            {
                branchId = shift.BranchId, customerId, openedAt = shift.OpenedAt,
                until = shift.ClosedAt
            }, tx, cancellationToken: ct));

        var sources = (await connection.QueryAsync<DoctorAllocationSource>(
            new CommandDefinition("""
                SELECT v.id AS VoucherId,
                       'external_doctor_advance' AS Kind,
                       GREATEST(v.total_amount - v.fee_total - COALESCE((
                           SELECT SUM(bp.amount) FROM booking_payments bp
                           WHERE bp.voucher_id = v.id), 0), 0) AS Allocatable,
                       v.created_at AS CreatedAt
                FROM vouchers v
                WHERE v.branch_id = @branchId AND v.voucher_type = 'receipt'
                  AND v.receipt_type = 'ADVANCE' AND v.party_type = 'C'
                  AND v.party_id = @customerId
                  AND v.status NOT IN ('cancelled', 'reversed')
                  AND NOT v.is_shift_settlement
                  AND (v.shift_id = @shiftId
                       OR (v.shift_id IS NULL AND v.created_at >= @openedAt
                           AND (@until::timestamptz IS NULL
                                OR v.created_at <= @until::timestamptz)))
                ORDER BY v.created_at, v.id
                """, new
            {
                branchId = shift.BranchId, customerId, shiftId = shift.Id,
                openedAt = shift.OpenedAt, until = shift.ClosedAt
            }, tx, cancellationToken: ct))).Where(s => s.Allocatable > 0).ToList();
        plan.AdvanceUnallocated = sources.Sum(s => s.Allocatable);

        var settlement = await connection.QuerySingleOrDefaultAsync<(
            Guid? VoucherId, decimal Amount, string? Status, string? VoucherType,
            decimal Total)>(new CommandDefinition("""
                SELECT s.settlement_voucher_id AS VoucherId,
                       s.settlement_amount AS Amount, v.status AS Status,
                       v.voucher_type AS VoucherType,
                       COALESCE(v.total_amount, 0) AS Total
                FROM cashier_shifts s
                LEFT JOIN vouchers v ON v.id = s.settlement_voucher_id
                WHERE s.id = @shiftId
                """, new { shiftId = shift.Id }, tx, cancellationToken: ct));
        if (settlement.Amount != 0 &&
            (settlement.VoucherId is null || settlement.Status is "cancelled" or "reversed"))
            plan.SettlementVoucherInvalid = true;
        if (settlement.Amount > 0 && settlement.VoucherId is { } settlementVoucherId &&
            settlement.Status is not ("cancelled" or "reversed"))
        {
            var already = await connection.ExecuteScalarAsync<decimal>(
                new CommandDefinition("""
                    SELECT COALESCE(SUM(amount), 0) FROM booking_payments
                    WHERE source_shift_id = @shiftId
                      AND allocation_kind = 'external_doctor_settlement'
                    """, new { shiftId = shift.Id }, tx, cancellationToken: ct));
            var allocatable = Math.Max(settlement.Total - already, 0);
            plan.SettlementUnallocated = allocatable;
            if (allocatable > 0)
                sources.Add(new DoctorAllocationSource
                {
                    VoucherId = settlementVoucherId,
                    Kind = "external_doctor_settlement",
                    Allocatable = allocatable,
                    CreatedAt = DateTimeOffset.MaxValue
                });
        }

        var executedTargets = (await connection.QueryAsync<DoctorAllocationTarget>(
            new CommandDefinition(DoctorTargetsSql + "\n" + """
                WHERE b.id IN (SELECT booking_id FROM executed)
                ORDER BY e.first_at, b.booking_date, b.doc_no, b.id
                """, DoctorTargetParams(shift, customerId), tx,
                cancellationToken: ct))).ToList();
        plan.ExecutedDue = executedTargets.Sum(t => t.ExecutedDue);

        var allocatedByBooking = new Dictionary<Guid, decimal>();
        var remainingBySource = sources.ToDictionary(s => s.VoucherId, s => s.Allocatable);
        var totalCap = Math.Max(plan.Revenues, 0);
        void Allocate(DoctorAllocationTarget target, decimal cap, bool advanceOnly)
        {
            foreach (var source in sources)
            {
                if (cap <= 0 || plan.Allocatable >= totalCap) return;
                if (advanceOnly && source.Kind != "external_doctor_advance") continue;
                var amount = Math.Min(cap, Math.Min(remainingBySource[source.VoucherId],
                    totalCap - plan.Allocatable));
                amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
                if (amount <= 0) continue;
                plan.Lines.Add((source, target.BookingId, amount));
                remainingBySource[source.VoucherId] -= amount;
                allocatedByBooking[target.BookingId] =
                    allocatedByBooking.GetValueOrDefault(target.BookingId) + amount;
                cap -= amount;
            }
        }

        foreach (var target in executedTargets)
            Allocate(target, target.ExecutedDue, advanceOnly: false);

        // فائض دفعة مقدمة فقط قد يغطي متبقي حجز آخر للطبيب؛ سند التسوية لا
        // يتجاوز المنفذ، وفائض التسوية السالبة مسترد فلا يصنع سداداً وهمياً.
        if (plan.InvoiceRevenues == 0 && settlement.Amount >= 0)
        {
            var remainingTargets = (await connection.QueryAsync<DoctorAllocationTarget>(
                new CommandDefinition(DoctorTargetsSql + "\n" + """
                    WHERE bb.remaining_amount > 0
                    ORDER BY b.booking_date, b.doc_no, b.id
                    """, DoctorTargetParams(shift, customerId), tx,
                    cancellationToken: ct))).ToList();
            foreach (var target in remainingTargets)
                Allocate(target,
                    target.RemainingDue -
                    allocatedByBooking.GetValueOrDefault(target.BookingId),
                    advanceOnly: true);
        }
        return plan;
    }

    private static object DoctorTargetParams(ShiftRow shift, Guid customerId) => new
    {
        branchId = shift.BranchId, customerId, shiftId = shift.Id,
        openedAt = shift.OpenedAt, until = shift.ClosedAt
    };

    private const string DoctorTargetsSql = """
        WITH executed AS (
            SELECT be.booking_id, MIN(be.created_at) AS first_at
            FROM booking_executions be
            JOIN bookings b ON b.id = be.booking_id
            WHERE b.customer_id = @customerId AND be.branch_id = @branchId
              AND be.status IN ('draft', 'posted')
              AND (be.shift_id = @shiftId
                   OR (be.shift_id IS NULL AND be.created_at >= @openedAt
                       AND (@until::timestamptz IS NULL
                            OR be.created_at <= @until::timestamptz)))
            GROUP BY be.booking_id
        ), totals AS (
            SELECT b.id AS booking_id,
                   LEAST(GREATEST(COALESCE((
                       SELECT SUM(ROUND((GREATEST(l.delivered_qty, l.invoiced_qty)
                                         + l.settled_qty) * l.unit_price, 2))
                       FROM booking_lines l WHERE l.booking_id = b.id), 0), 0),
                       b.total_amount) AS executed_value,
                   bb.paid_amount, b.settled_amount, bb.remaining_amount
            FROM bookings b
            JOIN v_customer_booking_balances bb ON bb.booking_id = b.id
            WHERE b.branch_id = @branchId AND b.customer_id = @customerId
              AND b.status NOT IN ('cancelled', 'reversed')
        )
        SELECT b.id AS BookingId,
               GREATEST(t.executed_value - t.paid_amount - t.settled_amount, 0)
                   AS ExecutedDue,
               t.remaining_amount AS RemainingDue
        FROM bookings b
        JOIN totals t ON t.booking_id = b.id
        JOIN v_customer_booking_balances bb ON bb.booking_id = b.id
        LEFT JOIN executed e ON e.booking_id = b.id
        """;

    private static async Task<(int Count, decimal Amount)> ApplyDoctorAllocationPlanAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftRow shift,
        DoctorAllocationPlan plan, Guid userId, CancellationToken ct)
    {
        foreach (var line in plan.Lines)
        {
            var notes = line.Source.Kind == "external_doctor_advance"
                ? "تخصيص دفعة مقدمة — شفت دكتور خارجى"
                : "تخصيص سند تسوية — شفت دكتور خارجى";
            var sql = line.Source.Kind == "external_doctor_advance"
                ? """
                  INSERT INTO booking_payments
                      (booking_id, voucher_id, amount, created_by, notes,
                       source_shift_id, allocation_kind)
                  VALUES (@bookingId, @voucherId, @amount, @userId, @notes,
                          @shiftId, @kind)
                  ON CONFLICT (voucher_id, booking_id) DO UPDATE
                  SET amount = booking_payments.amount + EXCLUDED.amount,
                      source_shift_id = EXCLUDED.source_shift_id,
                      allocation_kind = EXCLUDED.allocation_kind,
                      notes = EXCLUDED.notes
                  """
                : """
                  INSERT INTO booking_payments
                      (booking_id, voucher_id, amount, created_by, notes,
                       source_shift_id, allocation_kind)
                  VALUES (@bookingId, @voucherId, @amount, @userId, @notes,
                          @shiftId, @kind)
                  ON CONFLICT (source_shift_id, booking_id)
                      WHERE allocation_kind = 'external_doctor_settlement'
                        AND source_shift_id IS NOT NULL
                  DO UPDATE SET amount = booking_payments.amount + EXCLUDED.amount,
                      voucher_id = EXCLUDED.voucher_id, notes = EXCLUDED.notes
                  """;
            await connection.ExecuteAsync(new CommandDefinition(sql, new
            {
                bookingId = line.BookingId, voucherId = line.Source.VoucherId,
                amount = line.Amount, userId, notes, shiftId = shift.Id,
                kind = line.Source.Kind
            }, tx, cancellationToken: ct));
        }
        return (plan.Lines.Count, plan.Allocatable);
    }

    /// <summary>تخصيص عند إغلاق شفت الدكتور، قبل لقطتي حالة السداد والرصيد.</summary>
    private static async Task AllocateExternalDoctorSettlementAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftRow shift,
        Guid userId, CancellationToken ct)
    {
        if (shift.ShiftType != ShiftTypes.ExternalDoctor ||
            shift.ExternalDoctorCustomerId is not { } customerId) return;
        var plan = await BuildDoctorAllocationPlanAsync(connection, tx, shift,
            customerId, ct);
        if (!plan.SettlementVoucherInvalid)
            await ApplyDoctorAllocationPlanAsync(connection, tx, shift, plan, userId, ct);
    }
}
