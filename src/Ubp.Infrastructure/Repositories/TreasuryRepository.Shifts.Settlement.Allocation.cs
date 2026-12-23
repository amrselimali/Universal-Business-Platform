using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تخصيص دفعة/تسوية الدكتور الخارجي على حجوزاته — 0321، وإغلاق حصته غير
/// المستحقة — 0324. قيمة الحجز إجمالية والتنفيذ الفعّال هو إيراد المركز
/// الصحيح (350 مقابل 122.50)؛ الفرق حصة غير مستحقة على الدكتور تُغلق بسجل
/// مستقل، لا دفعة ولا مصدر ناقص. التخصيص والإغلاق لا ينشئان تحصيلاً ولا
/// إيراداً ولا يغيران الخزينة/حساب الدكتور.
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
        public string BookingNo { get; set; } = "";
        public decimal ExecutedDue { get; set; }
        public decimal RemainingDue { get; set; }
        public decimal GrossExecutedValue { get; set; }
        public decimal EffectiveNetAmount { get; set; }
        public decimal PaidAmount { get; set; }
        public decimal DoctorAllocatedBefore { get; set; }
        public decimal SettledAmount { get; set; }
        public decimal ExistingClosureAmount { get; set; }
        public decimal ExistingShiftClosureAmount { get; set; }
        public decimal ShareAmount { get; set; }
        public decimal ClosureTarget { get; set; }
        public decimal ClosureToAdd { get; set; }
        public decimal AllocatedAmount { get; set; }
        public decimal DueAfter { get; set; }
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
        public List<DoctorAllocationTarget> Targets { get; set; } = new();
        public decimal Allocatable => Lines.Sum(l => l.Amount);
        public decimal ClosureAdjustment => Targets.Sum(t => t.ClosureToAdd);
        public decimal ClosureAmount => Targets.Sum(t => Math.Max(t.ClosureToAdd, 0));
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
                WHERE b.id IN (SELECT booking_id FROM effective)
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

        // إغلاق حصة الدكتور غير المستحقة — 0324: إجمالي المنفذ بسعر الحجز
        // ناقص التنفيذ الفعّال (إيراد المركز الصحيح). لا يُغلق أكثر من
        // المستحق الباقي بعد التخصيص، ولا يُستخدم فائض شفت آخر.
        plan.Targets = executedTargets;
        foreach (var target in executedTargets)
        {
            target.AllocatedAmount = plan.Lines
                .Where(l => l.BookingId == target.BookingId).Sum(l => l.Amount);
            var dueAfterAllocation = Math.Max(
                target.ExecutedDue - target.AllocatedAmount, 0);
            target.ShareAmount = Math.Max(
                target.GrossExecutedValue - target.EffectiveNetAmount, 0);
            target.ClosureTarget = Math.Min(target.ShareAmount,
                target.ExistingShiftClosureAmount + dueAfterAllocation);
            target.ClosureToAdd = Math.Round(
                target.ClosureTarget - target.ExistingShiftClosureAmount, 2,
                MidpointRounding.AwayFromZero);
            target.DueAfter = Math.Max(
                dueAfterAllocation - target.ClosureToAdd, 0);
        }
        return plan;
    }

    private static object DoctorTargetParams(ShiftRow shift, Guid customerId) => new
    {
        branchId = shift.BranchId, customerId, shiftId = shift.Id,
        openedAt = shift.OpenedAt, until = shift.ClosedAt
    };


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
        foreach (var target in plan.Targets.Where(t => t.ClosureToAdd != 0))
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO external_doctor_booking_closures
                    (id, shift_id, booking_id, amount, created_by)
                VALUES (@id, @shiftId, @bookingId, @amount, @userId)
                ON CONFLICT (shift_id, booking_id) DO UPDATE
                SET amount = EXCLUDED.amount, updated_at = now()
                """, new
            {
                id = Guid.CreateVersion7(), shiftId = shift.Id,
                bookingId = target.BookingId, amount = target.ClosureTarget, userId
            }, tx, cancellationToken: ct));
        }
        return (plan.Lines.Count, plan.Allocatable);
    }

    /// <summary>
    /// إعادة حساب تخصيص وإغلاق حصة الدكتور الخارجي بعد تعديل إيصال
    /// (تعديل بيانات الشفت/تعديل مراجعة/إصلاح تخصيص): نفس خطة الإغلاق
    /// على الأرقام المعدَّلة، فتُخصَّص المصادر غير المخصصة وتُضبط
    /// حصة الإغلاق زيادة ونقصاً. شفت معتمد نهائياً لا يُمسّ، وشفت
    /// مفتوح بلا تخصيص/إغلاق قائم بعد يبقى لإغلاقه كما كان.
    /// </summary>
    internal async Task RecalculateExternalDoctorAllocationAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid shiftId,
        Guid userId, CancellationToken ct)
    {
        var shift = await connection.QuerySingleOrDefaultAsync<ShiftRow>(
            new CommandDefinition(ShiftSelect + " WHERE s.id = @shiftId",
                new { shiftId }, tx, cancellationToken: ct));
        if (shift is null || shift.ShiftType != ShiftTypes.ExternalDoctor ||
            shift.ExternalDoctorCustomerId is not { } customerId ||
            shift.ReviewStatus == ShiftReviewStatuses.Reviewed) return;
        if (shift.Status == ShiftStatuses.Open)
        {
            var hasExisting = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("""
                    SELECT EXISTS (SELECT 1 FROM external_doctor_booking_closures
                                   WHERE shift_id = @shiftId)
                        OR EXISTS (SELECT 1 FROM booking_payments
                                   WHERE source_shift_id = @shiftId)
                    """, new { shiftId }, tx, cancellationToken: ct));
            if (!hasExisting) return;
        }
        var plan = await BuildDoctorAllocationPlanAsync(connection, tx, shift,
            customerId, ct);
        if (!plan.SettlementVoucherInvalid)
            await ApplyDoctorAllocationPlanAsync(connection, tx, shift, plan,
                userId, ct);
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
