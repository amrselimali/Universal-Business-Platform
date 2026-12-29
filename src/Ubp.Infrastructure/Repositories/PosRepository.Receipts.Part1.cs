using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PosRepository — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PosRepository
{
    /// <summary>تفاصيل إيصال قبض: سطور الدفع + جدول الإيصال (خدمات/حجوزات) والإجماليات — 0095.</summary>
    public async Task<Voucher?> GetReceiptDetailAsync(Guid voucherId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var voucher = await connection.QuerySingleOrDefaultAsync<Voucher>(new CommandDefinition("""
            SELECT v.id AS Id, v.voucher_type AS VoucherType, v.branch_id AS BranchId,
                   v.doc_no AS DocNo, v.doc_date AS DocDate, v.status AS Status,
                   v.party_type AS PartyType,
                   COALESCE(NULLIF(v.party_name, ''), c.name_ar) AS PartyName,
                   v.party_id AS PartyId,
                   v.treasury_id AS TreasuryId, t.code AS TreasuryCode,
                   t.name_ar AS TreasuryName, v.total_amount AS TotalAmount,
                   v.fee_total AS FeeTotal, v.receipt_type AS ReceiptType,
                   v.is_reversed AS IsReversed, v.parent_receipt_id AS ParentReceiptId,
                   v.shift_id AS ShiftId,
                   EXISTS (SELECT 1 FROM cashier_shifts s
                           WHERE s.id = v.shift_id AND s.status = 'open') AS ShiftOpen,
                   v.reversed_at AS ReversedAt, v.notes AS Notes, v.posted_at AS PostedAt,
                   v.version AS Version
            FROM vouchers v JOIN treasuries t ON t.id = v.treasury_id
            LEFT JOIN customers c ON c.id = v.party_id
            WHERE v.id = @id AND v.voucher_type = 'receipt' AND v.party_type = 'C'
            """, new { id = voucherId }, cancellationToken: ct));
        if (voucher is null) return null;

        voucher.Lines = (await connection.QueryAsync<VoucherLine>(new CommandDefinition("""
            SELECT l.id AS Id, l.line_no AS LineNo, l.treasury_method_id AS TreasuryMethodId,
                   m.code AS MethodCode, m.name_ar AS MethodName, m.method_type AS MethodType,
                   l.amount AS Amount, l.fee_amount AS FeeAmount, l.reference AS Reference
            FROM voucher_lines l
            JOIN treasury_methods m ON m.id = l.treasury_method_id
            WHERE l.voucher_id = @id ORDER BY l.line_no
            """, new { id = voucherId }, cancellationToken: ct))).ToList();

        // إيصال دفعة مقدمة (شفت دكتور خارجي): يُعرض بجدول إيصال التحصيل العادي — 0215.
        if (voucher.ReceiptType is VoucherReceiptTypes.Advance
            or VoucherReceiptTypes.UnallocatedAdvance)
        {
            var net = Math.Round(voucher.TotalAmount - voucher.FeeTotal, 2,
                MidpointRounding.AwayFromZero);
            voucher.IsAdvanceReceipt = true;
            voucher.IsUnallocatedAdvanceReceipt =
                voucher.ReceiptType == VoucherReceiptTypes.UnallocatedAdvance;
            var advanceLabel = voucher.IsUnallocatedAdvanceReceipt
                ? "دفعة مقدمة غير مخصصة" : "دفعة مقدمة";
            voucher.IsCollectionReceipt = true;
            voucher.DisplayLines = new List<ReceiptLineDisplay>
            {
                new()
                {
                    Description = advanceLabel + " — " + (voucher.TreasuryName ?? ""),
                    ServiceName = advanceLabel, Quantity = 1, UnitPrice = net, Value = net
                }
            };
            voucher.DueTotal = net;
            voucher.TaxTotal = 0;
            voucher.PaidBefore = 0;
            voucher.RemainingDue = 0;
            return voucher;
        }

        var settlement = await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Total,
            string? UserName)>(new CommandDefinition("""
            SELECT bs.id, bs.total_refund,
                   (SELECT COALESCE(u.name, u.username) FROM users u WHERE u.id = bs.created_by)
            FROM customer_account_settlements bs WHERE bs.voucher_id = @id
            """, new { id = voucherId }, cancellationToken: ct));
        if (settlement.Id != Guid.Empty)
        {
            voucher.IsSettlementReceipt = true;
            voucher.CreatedByName = settlement.UserName;
            voucher.DueTotal = settlement.Total;
            voucher.TaxTotal = 0;
            voucher.PaidBefore = 0;
            voucher.RemainingDue = 0;
            voucher.SettlementLines = (await connection.QueryAsync<BookingSettlementReceiptLine>(
                new CommandDefinition("""
                SELECT i.name_ar AS ItemName, l.settled_qty AS SettledQty,
                       COALESCE(bl.reserved_qty, 0) AS RemainingQty,
                       l.external_unit_price AS ExternalUnitPrice,
                       l.refund_amount AS RefundAmount
                FROM customer_account_settlements bs
                JOIN customer_account_settlement_lines l ON l.settlement_id = bs.id
                JOIN items i ON i.id = l.item_id
                LEFT JOIN booking_lines bl ON bl.id = l.booking_line_id
                WHERE bs.voucher_id = @id ORDER BY l.line_no
                """, new { id = voucherId }, cancellationToken: ct))).ToList();
            return voucher;
        }

        var head = await connection.QuerySingleAsync<(DateTime CreatedAt, string? DocNo)>(
            new CommandDefinition(
                "SELECT created_at AS CreatedAt, doc_no AS DocNo FROM vouchers WHERE id = @id",
                new { id = voucherId }, cancellationToken: ct));
        var createdAt = head.CreatedAt;
        // ترتيب الإيصالات داخل نفس عملية التحصيل: الأقدم رقمًا هو الإيصال الأول — 0095.
        var docNo = head.DocNo ?? "";

        var rows = (await connection.QueryAsync<ReceiptDbLine>(new CommandDefinition("""
            SELECT b.id AS BookingId, b.doc_no AS BookingNo, i.name_ar AS ItemName,
                   bl.quantity AS Quantity, bl.unit_price AS UnitPrice,
                   bl.net_amount AS NetAmount, bl.tax_amount AS TaxAmount,
                   b.total_amount AS BookingTotal,
                   (b.created_at >= @createdAt) AS IsSale,
                   -- المتبقي بعد هذا الإيصال: يخصم دفعات هذا الإيصال والإيصالات الأسبق في نفس العملية.
                   GREATEST(b.total_amount + COALESCE(bal.supplement_amount, 0)
                       + b.opening_executed_due_amount
                       - b.deposit_amount
                       - COALESCE(bal.transferred_in_amount, 0)
                       + COALESCE(bal.transferred_out_amount, 0)
                       - b.settled_amount - COALESCE(bal.transfer_out_value, 0)
                       + COALESCE(bal.settlement_adjustment_amount, 0)
                       - COALESCE((
                       SELECT SUM(bp2.amount)
                       FROM booking_payments bp2
                       JOIN vouchers w2 ON w2.id = bp2.voucher_id
                       WHERE bp2.booking_id = b.id
                         AND (w2.created_at < @createdAt
                              OR (w2.created_at = @createdAt
                                  AND COALESCE(w2.doc_no, '') <= @docNo))), 0), 0)
                     AS BookingRemaining,
                   -- المسدد سابقًا: دفعات الإيصالات الأسبق فقط (ترتيب إنشاء الإيصال/رقمه).
                   b.deposit_amount + COALESCE(bal.transferred_in_amount, 0)
                       - COALESCE(bal.transferred_out_amount, 0) + COALESCE((
                       SELECT SUM(bp3.amount)
                       FROM booking_payments bp3
                       JOIN vouchers w3 ON w3.id = bp3.voucher_id
                       WHERE bp3.booking_id = b.id
                         AND (w3.created_at < @createdAt
                              OR (w3.created_at = @createdAt
                                  AND COALESCE(w3.doc_no, '') < @docNo))), 0)
                     AS PaidBefore,
                   COALESCE((SELECT SUM(bp4.amount) FROM booking_payments bp4
                             WHERE bp4.booking_id = b.id AND bp4.voucher_id = @id), 0)
                     AS PaidThis
            FROM booking_payments bp
            JOIN bookings b ON b.id = bp.booking_id
            JOIN booking_lines bl ON bl.booking_id = b.id
            JOIN items i ON i.id = bl.item_id
            LEFT JOIN v_customer_booking_balances bal ON bal.booking_id = b.id
            WHERE bp.voucher_id = @id
            ORDER BY b.doc_no, bl.line_no
            """, new { id = voucherId, createdAt, docNo }, cancellationToken: ct))).ToList();

        var sale = rows.Any(r => r.IsSale);
        voucher.IsCollectionReceipt = rows.Count > 0 && !sale;
        if (sale)
        {
            var saleRows = rows.Where(r => r.IsSale).ToList();
            voucher.DisplayLines = saleRows.Select(r => new ReceiptLineDisplay
            {
                Description = r.ItemName ?? "", ServiceName = r.ItemName,
                Quantity = r.Quantity, UnitPrice = r.UnitPrice, Value = r.NetAmount
            }).ToList();
            voucher.TaxTotal = Math.Round(saleRows.Sum(r => r.TaxAmount), 2,
                MidpointRounding.AwayFromZero);
            // المتبقي بعد هذا الإيصال = متبقي الحجوزات بعد خصم دفعات هذا الإيصال والأسبق منها.
            voucher.RemainingDue = Math.Round(rows.GroupBy(r => r.BookingId)
                .Sum(g => g.First().BookingRemaining), 2, MidpointRounding.AwayFromZero);
            voucher.PaidBefore = Math.Round(rows.GroupBy(r => r.BookingId)
                .Sum(g => g.First().PaidBefore), 2, MidpointRounding.AwayFromZero);
            // المستحق الفعال: لا يدخل المحوَّل صادرًا أو المسوّى في إجمالي
            // الإيصال، فيبقى GrandDue = المتبقي قبل هذا الإيصال — 0315.
            voucher.DueTotal = Math.Round(voucher.PaidBefore + voucher.RemainingDue
                + rows.GroupBy(r => r.BookingId).Sum(g => g.First().PaidThis)
                - voucher.TaxTotal, 2, MidpointRounding.AwayFromZero);
        }
        else
        {
            // سداد خدمات محجوزة: كل حجز صف واحد (رقم الحجز — الخدمة — سعر الوحدة) بقيمته الأصلية.
            voucher.DisplayLines = rows.GroupBy(r => r.BookingId).Select(g =>
            {
                var services = string.Join("، ", g.Select(x => x.ItemName).Distinct());
                var prices = string.Join("، ", g.Select(x => x.UnitPrice.ToString("N2"))
                    .Distinct());
                return new ReceiptLineDisplay
                {
                    Description = $"{g.First().BookingNo} — {services} — {prices}",
                    ServiceName = services, Quantity = g.Sum(x => x.Quantity),
                    UnitPrice = g.First().UnitPrice, Value = g.First().BookingTotal
                };
            }).ToList();
            voucher.TaxTotal = 0m;
            voucher.RemainingDue = Math.Round(rows.GroupBy(r => r.BookingId)
                .Sum(g => g.First().BookingRemaining), 2, MidpointRounding.AwayFromZero);
            voucher.PaidBefore = Math.Round(rows.GroupBy(r => r.BookingId)
                .Sum(g => g.First().PaidBefore), 2, MidpointRounding.AwayFromZero);
            // المستحق الفعال كما في فرع البيع أعلاه — 0315.
            voucher.DueTotal = Math.Round(voucher.PaidBefore + voucher.RemainingDue
                + rows.GroupBy(r => r.BookingId).Sum(g => g.First().PaidThis), 2,
                MidpointRounding.AwayFromZero);
        }

        return voucher;
    }
}
