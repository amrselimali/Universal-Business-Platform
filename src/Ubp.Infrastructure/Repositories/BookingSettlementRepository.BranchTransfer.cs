using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class BookingSettlementRepository
{
    private sealed class BranchTransferContext
    {
        public Guid SourceCurrentAccountId { get; set; }
        public Guid TargetCurrentAccountId { get; set; }
        public string SourceBranchName { get; set; } = "";
        public string TargetBranchName { get; set; } = "";
        public string TargetCustomerName { get; set; } = "";
    }

    /// <summary>
    /// تحقق «تحويل لفرع آخر» — 0379: فرع هدف مختلف، حساب جارٍ مربوط
    /// للفرعين، شفت مفتوح في الفرعين، وعميلة هدف نشطة مربوطة بالفرع
    /// الهدف (أو نطاق الشركة). أي نقص يرفض العملية كلها قبل الكتابة.
    /// </summary>
    private static async Task<BranchTransferContext> ValidateBranchTransferAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSettlementInput input, CancellationToken ct)
    {
        if (input.TargetBranchId == Guid.Empty ||
            input.TargetCustomerId == Guid.Empty ||
            input.TargetBranchId == input.BranchId)
            throw new ValidationAppException(
                "validation.branch_transfer_target_required");

        var branches = (await connection.QueryAsync<(Guid Id, string Name,
            Guid? CurrentAccountId, bool HasOpenShift)>(new CommandDefinition("""
            SELECT b.id, b.name_ar, b.current_account_id,
                   EXISTS (SELECT 1 FROM cashier_shifts s
                           WHERE s.branch_id = b.id AND s.status = 'open')
            FROM branches b
            WHERE b.id IN (@sourceId, @targetId) AND b.is_active
            """, new { sourceId = input.BranchId, targetId = input.TargetBranchId },
            tx, cancellationToken: ct))).ToList();
        var source = branches.FirstOrDefault(b => b.Id == input.BranchId);
        var target = branches.FirstOrDefault(b => b.Id == input.TargetBranchId);
        if (source.Id == Guid.Empty || target.Id == Guid.Empty)
            throw new ValidationAppException("validation.branch_not_found");
        if (source.CurrentAccountId is null || target.CurrentAccountId is null)
            throw new ValidationAppException(
                "validation.branch_current_account_missing");
        if (!source.HasOpenShift || !target.HasOpenShift)
            throw new ValidationAppException(
                "validation.branch_open_shift_required");

        var targetCustomer = await connection.QuerySingleOrDefaultAsync<
            (Guid Id, string Name)>(new CommandDefinition("""
            SELECT c.id, c.name_ar FROM customers c
            WHERE c.id = @id AND c.is_active
              AND (c.scope_type = 'COMPANY' OR c.branch_id = @branchId
                   OR EXISTS (SELECT 1 FROM customer_branches cb
                              WHERE cb.customer_id = c.id
                                AND cb.branch_id = @branchId))
            """, new { id = input.TargetCustomerId, branchId = input.TargetBranchId },
            tx, cancellationToken: ct));
        if (targetCustomer.Id == Guid.Empty)
            throw new ValidationAppException(
                "validation.branch_transfer_customer_not_in_branch");

        return new BranchTransferContext
        {
            SourceCurrentAccountId = source.CurrentAccountId.Value,
            TargetCurrentAccountId = target.CurrentAccountId.Value,
            SourceBranchName = source.Name, TargetBranchName = target.Name,
            TargetCustomerName = targetCustomer.Name
        };
    }

    /// <summary>
    /// حجز العميلة الجديدة في الفرع الهدف بنفس الخدمة والكمية وسعر
    /// الوحدة المنقولة: دفعته المقدمة هي المدفوع المنقول بحد قيمة
    /// الحجز، والمستحق الزائد على المدفوع يبقى مستحقًا عليه كما كان
    /// في المصدر (منفذ غير مسدد مخفي عند تجاوزه قيمة الحجز) — 0379.
    /// </summary>
    private static async Task<(Guid Id, string DocNo, decimal Total)>
        CreateBranchTransferBookingAsync(NpgsqlConnection connection,
            NpgsqlTransaction tx, BookingSettlementInput input,
            IReadOnlyList<SettlementCalc> calcs, decimal totalRefund,
            string sourceCustomerName, Guid userId, CancellationToken ct)
    {
        var warehouseId = await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition("""
            SELECT w.id FROM warehouses w
            JOIN warehouse_branches wb ON wb.warehouse_id = w.id
            WHERE wb.branch_id = @branchId AND w.is_active
            ORDER BY w.code LIMIT 1
            """, new { branchId = input.TargetBranchId }, tx,
            cancellationToken: ct));
        if (warehouseId is null)
            throw new ValidationAppException("validation.warehouse_required");

        var total = Math.Round(calcs.Sum(c => c.SettledQty * c.UnitPrice), 2,
            MidpointRounding.AwayFromZero);
        var deposit = Math.Min(Math.Max(totalRefund, 0), total);
        var openingDue = Math.Max(-totalRefund, 0);
        var bookingId = Guid.CreateVersion7();
        var docNo = await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT next_document_number('BOOK'::varchar, @branchId::uuid,
                                        @docDate::date, 'BK'::varchar, 6::smallint)
            """, new { branchId = input.TargetBranchId, docDate = input.DocDate.Date },
            tx, cancellationToken: ct));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bookings
                (id, branch_id, doc_no, booking_date, status, notes, customer_id,
                 source, total_amount, deposit_amount, opening_executed_due_amount,
                 expires_at, created_by)
            VALUES (@bookingId, @branchId, @docNo, @docDate, 'confirmed', @notes,
                    @customerId, 'settlement', @total, @deposit, @openingDue,
                    now() + interval '6 months', @userId)
            """, new
        {
            bookingId, branchId = input.TargetBranchId, docNo,
            docDate = input.DocDate.Date,
            notes = $"تحويل رصيد من فرع آخر — {sourceCustomerName}",
            customerId = input.TargetCustomerId, total, deposit, openingDue, userId
        }, tx, cancellationToken: ct));

        short lineNo = 0;
        foreach (var calc in calcs.Where(c => c.SettledQty > 0))
        {
            lineNo++;
            var unitId = await connection.ExecuteScalarAsync<Guid?>(
                new CommandDefinition(
                    "SELECT base_unit_id FROM items WHERE id = @id",
                    new { id = calc.ItemId }, tx, cancellationToken: ct))
                ?? throw new ValidationAppException("validation.item_not_found");
            var lineTotal = Math.Round(calc.SettledQty * calc.UnitPrice, 2,
                MidpointRounding.AwayFromZero);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO booking_lines
                    (id, booking_id, line_no, item_id, unit_id, warehouse_id,
                     quantity, unit_price, discount_percent, net_amount,
                     tax_amount, total_amount, reserved_qty, operation_type, notes)
                VALUES (@lineId, @bookingId, @lineNo, @itemId, @unitId,
                        @warehouseId, @qty, @price, 0, @total, 0, @total, @qty,
                        'normal', 'تحويل لفرع آخر')
                """, new
            {
                lineId = Guid.CreateVersion7(), bookingId, lineNo,
                itemId = calc.ItemId, unitId, warehouseId = warehouseId.Value,
                qty = calc.SettledQty, price = calc.UnitPrice, total = lineTotal
            }, tx, cancellationToken: ct));
            // حجز مخزون البضاعة في فرع الهدف بقدر الكمية المنقولة، كما
            // حُرّر حجزها في المصدر عند إقفال سطر التسوية.
            if (calc.ItemType == "GOODS")
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE stock_balances
                    SET reserved_qty = reserved_qty + @qty, updated_at = now()
                    WHERE item_id = @itemId AND warehouse_id = @warehouseId
                    """, new { qty = calc.SettledQty, itemId = calc.ItemId,
                        warehouseId = warehouseId.Value }, tx,
                    cancellationToken: ct));
        }
        return (bookingId, docNo, total);
    }

    /// <summary>
    /// نقل الدفعة المقدمة غير المخصصة بين الفرعين — 0379: حركات سالبة
    /// في المصدر بالأقدم أولاً مرتبطة بإيداعاتها فلا تُستخدم مرتين،
    /// وحركة إيداع واحدة موجبة للعميلة الجديدة في الهدف تجمع المنقول
    /// وزيادة المدفوع على قيمة الحجز الجديد إن وُجدت.
    /// </summary>
    private static async Task TransferUnallocatedAdvanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSettlementInput input, Guid settlementId, decimal amount,
        decimal excess, Guid userId, CancellationToken ct)
    {
        if (amount > 0)
        {
            var deposits = (await connection.QueryAsync<(Guid Id, decimal Remaining)>(
                new CommandDefinition("""
                SELECT m.id,
                       m.amount + COALESCE((SELECT SUM(a.amount)
                           FROM customer_unallocated_advance_movements a
                           WHERE a.source_movement_id = m.id
                             AND a.status = 'active'), 0) AS remaining
                FROM customer_unallocated_advance_movements m
                LEFT JOIN vouchers v ON v.id = m.voucher_id
                WHERE m.branch_id = @branchId AND m.customer_id = @customerId
                  AND m.status = 'active' AND m.movement_type = 'deposit'
                  AND (v.id IS NULL OR (v.status IN ('draft', 'posted')
                       AND NOT v.is_reversed))
                ORDER BY m.created_at, m.id
                FOR UPDATE OF m
                """, new { branchId = input.BranchId, customerId = input.CustomerId },
                tx, cancellationToken: ct))).ToList();
            if (deposits.Sum(d => Math.Max(d.Remaining, 0)) < amount)
                throw new ValidationAppException(
                    "validation.unallocated_advance_insufficient");
            var remaining = amount;
            foreach (var deposit in deposits)
            {
                if (remaining <= 0) break;
                var take = Math.Min(Math.Max(deposit.Remaining, 0), remaining);
                if (take <= 0) continue;
                remaining -= take;
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO customer_unallocated_advance_movements
                        (id, branch_id, customer_id, settlement_id,
                         source_movement_id, movement_type, source_kind, amount,
                         status, notes, created_by)
                    VALUES (@id, @branchId, @customerId, @settlementId, @sourceId,
                            'branch_transfer', 'branch_transfer', @amount,
                            'active', 'تحويل دفعة مقدمة لفرع آخر', @userId)
                    """, new
                {
                    id = Guid.CreateVersion7(), branchId = input.BranchId,
                    customerId = input.CustomerId, settlementId,
                    sourceId = deposit.Id, amount = -take, userId
                }, tx, cancellationToken: ct));
            }
        }
        var targetDeposit = Math.Round(amount + excess, 2,
            MidpointRounding.AwayFromZero);
        if (targetDeposit > 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO customer_unallocated_advance_movements
                    (id, branch_id, customer_id, settlement_id, movement_type,
                     source_kind, amount, status, notes, created_by)
                VALUES (@id, @branchId, @customerId, @settlementId, 'deposit',
                        'branch_transfer', @amount, 'active',
                        'دفعة مقدمة محوّلة من فرع آخر', @userId)
                """, new
            {
                id = Guid.CreateVersion7(), branchId = input.TargetBranchId,
                customerId = input.TargetCustomerId, settlementId,
                amount = targetDeposit, userId
            }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// قيدا الجاري بين الفرعين مرحّلين فورًا داخل معاملة التحويل —
    /// 0379: المصدر مدين جاري الهدف ودائن مقدمات العميلة القديمة
    /// بالمدفوع المنقول (ومدين الجاري ودائن العملاء بالمستحق المنقول)،
    /// والهدف عكسهما للعميلة الجديدة على جاري المصدر، مع فرق إعادة
    /// تسعير المنفذ في قيد المصدر كما في التسوية. بلا خزينة ولا نقدية،
    /// وإجمالي الجاري على مستوى الشركة صفر.
    /// </summary>
    private static async Task<(Guid? SourceEntryId, Guid? TargetEntryId)>
        CreateBranchTransferJournalsAsync(NpgsqlConnection connection,
            NpgsqlTransaction tx, Guid settlementId, BookingSettlementInput input,
            BranchTransferContext context, string sourceCustomerName,
            IReadOnlyList<SettlementCalc> calcs, decimal totalRefund,
            decimal advanceAmount, Guid userId, CancellationToken ct)
    {
        var revenueAdjustment = Math.Round(calcs.Sum(c => c.RevenueAdjustment), 2,
            MidpointRounding.AwayFromZero);
        var paidPart = Math.Round(Math.Max(totalRefund, 0) + advanceAmount, 2,
            MidpointRounding.AwayFromZero);
        var duePart = Math.Round(Math.Max(-totalRefund, 0), 2,
            MidpointRounding.AwayFromZero);
        if (paidPart == 0 && duePart == 0 && revenueAdjustment == 0)
            return (null, null);

        var defaults = (await connection.QueryAsync<(string Key, Guid? AccountId)>(
            new CommandDefinition("SELECT setting_key, account_id FROM posting_defaults",
                transaction: tx, cancellationToken: ct)))
            .Where(r => r.AccountId.HasValue)
            .ToDictionary(r => r.Key, r => r.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        Guid Need(string key) => defaults.TryGetValue(key, out var account) ? account
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "treasury" });

        var sourceLegs = new List<JournalLeg>();
        var targetLegs = new List<JournalLeg>();
        if (revenueAdjustment > 0)
        {
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.CustomerReceivable),
                revenueAdjustment, 0, input.CustomerId));
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.SalesRevenue), 0,
                revenueAdjustment, null));
        }
        else if (revenueAdjustment < 0)
        {
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.SalesRevenue),
                -revenueAdjustment, 0, null));
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.CustomerReceivable), 0,
                -revenueAdjustment, input.CustomerId));
        }
        if (paidPart > 0)
        {
            sourceLegs.Add(new JournalLeg(context.TargetCurrentAccountId,
                paidPart, 0, null));
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.CustomerAdvances), 0,
                paidPart, input.CustomerId));
            targetLegs.Add(new JournalLeg(Need(PostingKeys.CustomerAdvances),
                paidPart, 0, input.TargetCustomerId));
            targetLegs.Add(new JournalLeg(context.SourceCurrentAccountId, 0,
                paidPart, null));
        }
        if (duePart > 0)
        {
            sourceLegs.Add(new JournalLeg(context.TargetCurrentAccountId,
                duePart, 0, null));
            sourceLegs.Add(new JournalLeg(Need(PostingKeys.CustomerReceivable), 0,
                duePart, input.CustomerId));
            targetLegs.Add(new JournalLeg(Need(PostingKeys.CustomerReceivable),
                duePart, 0, input.TargetCustomerId));
            targetLegs.Add(new JournalLeg(context.SourceCurrentAccountId, 0,
                duePart, null));
        }

        var sourceEntryId = await InsertPostedEntryAsync(connection, tx,
            input.BranchId, input.DocDate,
            $"تحويل رصيد عميلة لفرع {context.TargetBranchName} — {sourceCustomerName}",
            settlementId, sourceLegs, userId, ct);
        var targetEntryId = targetLegs.Count == 0 ? null
            : await InsertPostedEntryAsync(connection, tx, input.TargetBranchId,
                input.DocDate,
                $"تحويل رصيد عميلة من فرع {context.SourceBranchName} — {context.TargetCustomerName}",
                Guid.CreateVersion7(), targetLegs, userId, ct);
        return (sourceEntryId, targetEntryId);
    }

    private static async Task<Guid?> InsertPostedEntryAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid branchId,
        DateTime docDate, string description, Guid sourceId,
        IReadOnlyList<JournalLeg> legs, Guid userId, CancellationToken ct)
    {
        var gl = legs.Where(l => l.Debit != 0 || l.Credit != 0).ToList();
        if (gl.Count == 0) return null;
        var debit = Math.Round(gl.Sum(l => l.Debit), 2, MidpointRounding.AwayFromZero);
        var credit = Math.Round(gl.Sum(l => l.Credit), 2,
            MidpointRounding.AwayFromZero);
        if (debit != credit)
            throw new ValidationAppException("validation.entry_not_balanced");
        var journalId = await connection.ExecuteScalarAsync<Guid?>(
            new CommandDefinition("""
            SELECT id FROM journals WHERE is_active
            ORDER BY (journal_type = 'general') DESC, sort_order LIMIT 1
            """, transaction: tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.journal_not_found");
        var entryId = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, description, status,
                 source_type, source_id, total_debit, total_credit, created_by)
            VALUES (@entryId, @journalId, @branchId, @docDate, @description,
                    'draft', 'manual', @sourceId, @debit, @credit, @userId)
            """, new
        {
            entryId, journalId, branchId, docDate = docDate.Date, description,
            sourceId, debit, credit, userId
        }, tx, cancellationToken: ct));
        var lineNo = 0;
        foreach (var leg in gl)
        {
            lineNo++;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO journal_entry_lines
                    (id, entry_id, line_no, account_id, description, debit, credit,
                     customer_id, branch_id, entry_date)
                VALUES (@id, @entryId, @lineNo, @accountId, @description, @debit,
                        @credit, @customerId, @branchId, @docDate)
                """, new
            {
                id = Guid.CreateVersion7(), entryId, lineNo, accountId = leg.AccountId,
                description, debit = leg.Debit, credit = leg.Credit,
                customerId = leg.CustomerId, branchId, docDate = docDate.Date
            }, tx, cancellationToken: ct));
        }
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT fn_gl_post_entry(@entryId, @userId)",
            new { entryId, userId }, tx, cancellationToken: ct));
        return entryId;
    }
}
