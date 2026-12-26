using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Infrastructure.Repositories;

/// <summary>قراءة إيصالات القبض وعرضها (مفصولة عن دورة البيع للحفاظ على حدود الملف).</summary>
public sealed partial class PosRepository
{
    private sealed class ReceiptDbLine
    {
        public Guid BookingId { get; set; }
        public string? BookingNo { get; set; }
        public bool IsSale { get; set; }
        public string? ItemName { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal NetAmount { get; set; }
        public decimal TaxAmount { get; set; }
        public decimal BookingTotal { get; set; }
        public decimal BookingRemaining { get; set; }
        public decimal PaidBefore { get; set; }
        public decimal PaidThis { get; set; }
    }

    public async Task<IReadOnlyList<CommercialDocument>> ListReceiptsAsync(Guid? branchId,
        DateTime? from, DateTime? to, int limit, string? search = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<CommercialDocument>(new CommandDefinition("""
            SELECT v.id AS Id, v.voucher_type AS DocType, v.doc_no AS DocNo, v.doc_date AS DocDate,
                   v.status AS Status, v.branch_id AS BranchId,
                   -- اسم العميل من الإيصال، وبطاقته إن كان الاسم غير مسجَّل — شاشة إيصالات POS.
                   COALESCE(NULLIF(v.party_name, ''), c.name_ar) AS PartyName,
                   v.total_amount AS Total, v.fee_total AS AllocatedTotal,
                   v.receipt_type AS ReceiptType, v.is_reversed AS IsReversed,
                   v.parent_receipt_id AS ParentReceiptId, v.shift_id AS ShiftId,
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           WHERE bs.voucher_id = v.id) AS IsSettlementReceipt,
                   -- اتجاه الإيصال: استرداد للعميل (direction = 'refund') — يُخصم من إجمالي
                   -- الشاشة ويُوسم «استرداد» بدل ما يتجمّع كإيصال قبض — 0309.
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           JOIN customer_account_settlement_cash_lines cl
                             ON cl.settlement_id = bs.id
                           WHERE bs.voucher_id = v.id AND cl.direction = 'refund') AS IsRefund,
                   EXISTS (SELECT 1 FROM cashier_shifts s
                           WHERE s.id = v.shift_id AND s.status = 'open') AS ShiftOpen,
                   v.journal_entry_id AS JournalEntryId,
                   t.name_ar AS TreasuryName,
                   -- مضمون جدول الإيصال في خلية واحدة: دفعة مقدمة/تسوية/خدمات البيع/حجوزات السداد — 0096.
                   COALESCE(
                     CASE WHEN v.receipt_type = 'UNALLOCATED_ADVANCE'
                          THEN 'دفعة مقدمة غير مخصصة — ' || COALESCE(t.name_ar, '')
                          WHEN v.receipt_type = 'ADVANCE'
                          THEN 'دفعة مقدمة — ' || COALESCE(t.name_ar, '') END,
                     (SELECT string_agg(i.name_ar || ' × ' ||
                              trim(to_char(bsl.settled_qty, 'FM999999990.##')) || ' — ' ||
                              trim(to_char(bsl.refund_amount, 'FM999999990.00')), ' • ')
                      FROM customer_account_settlements bs
                      JOIN customer_account_settlement_lines bsl ON bsl.settlement_id = bs.id
                      JOIN items i ON i.id = bsl.item_id
                      WHERE bs.voucher_id = v.id),
                     (SELECT string_agg(x.txt, ' • ')
                      FROM (
                        SELECT i.name_ar || ' × ' ||
                               trim(to_char(bl.quantity, 'FM999999990.##')) || ' — ' ||
                               trim(to_char(bl.net_amount, 'FM999999990.00')) AS txt
                        FROM booking_payments bp
                        JOIN bookings b ON b.id = bp.booking_id AND b.created_at >= v.created_at
                        JOIN booking_lines bl ON bl.booking_id = b.id
                        JOIN items i ON i.id = bl.item_id
                        WHERE bp.voucher_id = v.id
                        ORDER BY bl.line_no
                      ) x),
                     (SELECT string_agg(y.txt, ' • ')
                      FROM (
                        SELECT b.doc_no || ' — ' ||
                               (SELECT string_agg(DISTINCT i2.name_ar, '، ')
                                FROM booking_lines bl2 JOIN items i2 ON i2.id = bl2.item_id
                                WHERE bl2.booking_id = b.id) || ' — ' ||
                               (SELECT string_agg(DISTINCT trim(to_char(bl3.unit_price, 'FM999999990.00')), '، ')
                                FROM booking_lines bl3 WHERE bl3.booking_id = b.id) AS txt
                        FROM booking_payments bp
                        JOIN bookings b ON b.id = bp.booking_id
                        WHERE bp.voucher_id = v.id
                        ORDER BY b.doc_no
                      ) y)) AS Description,
                   COALESCE(
                     (SELECT string_agg(DISTINCT b2.notes, ' • ')
                      FROM booking_payments bp2
                      JOIN bookings b2 ON b2.id = bp2.booking_id
                      WHERE bp2.voucher_id = v.id AND b2.notes IS NOT NULL),
                     (SELECT string_agg(DISTINCT b3.notes, ' • ')
                      FROM customer_account_settlements s3
                      JOIN customer_account_settlement_lines sl3 ON sl3.settlement_id = s3.id
                      JOIN bookings b3 ON b3.id = sl3.booking_id
                      WHERE s3.voucher_id = v.id AND b3.notes IS NOT NULL),
                     v.notes) AS Notes
            FROM vouchers v
            LEFT JOIN treasuries t ON t.id = v.treasury_id
            LEFT JOIN customers c ON c.id = v.party_id
            WHERE v.voucher_type = 'receipt' AND v.party_type = 'C'
              AND (EXISTS (SELECT 1 FROM bookings b
                           WHERE b.customer_id = v.party_id AND b.source = 'pos'
                             AND b.branch_id = v.branch_id AND b.booking_date = v.doc_date)
                   OR EXISTS (SELECT 1 FROM booking_payments bp WHERE bp.voucher_id = v.id)
                   OR EXISTS (SELECT 1 FROM customer_account_settlements bs WHERE bs.voucher_id = v.id)
                   -- إيصال دفعة مقدمة (شفت دكتور خارجي) يُعامل كإيصال التحصيل العادي — 0215.
                   OR v.receipt_type IN ('ADVANCE', 'UNALLOCATED_ADVANCE'))
              AND (@branchId::uuid IS NULL OR v.branch_id = @branchId::uuid)
              AND (@from::date IS NULL OR v.doc_date >= @from::date)
              AND (@to::date IS NULL OR v.doc_date <= @to::date)
              -- بحث باسم العميل (بتطبيع الحروف العربية) أو بكوده — فلتر شاشة إيصالات POS.
              AND (@search::varchar IS NULL
                   OR normalize_search(COALESCE(NULLIF(v.party_name, ''), c.name_ar))
                      LIKE '%' || normalize_search(@search) || '%'
                   OR COALESCE(c.code, '') ILIKE '%' || @search || '%')
            ORDER BY v.doc_date DESC, v.id DESC LIMIT @limit
            """, new { branchId, from, to, limit = Math.Clamp(limit, 1, 500),
                search = string.IsNullOrWhiteSpace(search) ? null : search.Trim() },
            cancellationToken: ct))).ToList();
    }


    /// <summary>
    /// صفحة إيصالات من الخادم (0347): نفس مجموعة الشاشة الحالية بسقفها
    /// 500 ونفس الترتيب، لكن لا تُبنى أوصاف إلا صفوف الصفحة المعروضة.
    /// </summary>
    public async Task<PagedResult<CommercialDocument>> ListReceiptsPageAsync(
        Guid? branchId, DateTime? from, DateTime? to, string? search,
        int page, int pageSize, CancellationToken ct = default)
    {
        var take = pageSize is 25 or 50 ? pageSize : 25;
        var offset = Math.Max(page - 1, 0) * take;
        await using var connection = await _factory.OpenAsync(ct);
        var parameters = new
        {
            branchId, from, to,
            search = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            take, offset
        };
        var pageRows = (await connection.QueryAsync<(Guid? Id, int Total)>(
            new CommandDefinition($"""
            WITH capped AS MATERIALIZED (
                SELECT v.id, v.doc_date
                FROM vouchers v
                LEFT JOIN customers c ON c.id = v.party_id
            WHERE v.voucher_type = 'receipt' AND v.party_type = 'C'
              AND (EXISTS (SELECT 1 FROM bookings b
                           WHERE b.customer_id = v.party_id AND b.source = 'pos'
                             AND b.branch_id = v.branch_id AND b.booking_date = v.doc_date)
                   OR EXISTS (SELECT 1 FROM booking_payments bp WHERE bp.voucher_id = v.id)
                   OR EXISTS (SELECT 1 FROM customer_account_settlements bs WHERE bs.voucher_id = v.id)
                   -- إيصال دفعة مقدمة (شفت دكتور خارجي) يُعامل كإيصال التحصيل العادي — 0215.
                   OR v.receipt_type IN ('ADVANCE', 'UNALLOCATED_ADVANCE'))
              AND (@branchId::uuid IS NULL OR v.branch_id = @branchId::uuid)
              AND (@from::date IS NULL OR v.doc_date >= @from::date)
              AND (@to::date IS NULL OR v.doc_date <= @to::date)
              -- بحث باسم العميل (بتطبيع الحروف العربية) أو بكوده — فلتر شاشة إيصالات POS.
              AND (@search::varchar IS NULL
                   OR normalize_search(COALESCE(NULLIF(v.party_name, ''), c.name_ar))
                      LIKE '%' || normalize_search(@search) || '%'
                   OR COALESCE(c.code, '') ILIKE '%' || @search || '%')
                ORDER BY v.doc_date DESC, v.id DESC LIMIT 500
            )
            SELECT p.id AS Id, t.total AS Total
            FROM (SELECT count(*)::int AS total FROM capped) t
            LEFT JOIN (SELECT id, doc_date FROM capped
                       ORDER BY doc_date DESC, id DESC
                       LIMIT @take OFFSET @offset) p ON true
            ORDER BY p.doc_date DESC, p.id DESC
            """, parameters, cancellationToken: ct))).ToList();
        var ids = pageRows.Where(r => r.Id is not null)
            .Select(r => r.Id!.Value).ToArray();
        var total = pageRows.FirstOrDefault().Total;
        if (ids.Length == 0)
            return new PagedResult<CommercialDocument>
            {
                Items = Array.Empty<CommercialDocument>(), Total = total,
                Page = Math.Max(page, 1), PageSize = take
            };
        var items = (await connection.QueryAsync<CommercialDocument>(
            new CommandDefinition("""
            SELECT v.id AS Id, v.voucher_type AS DocType, v.doc_no AS DocNo, v.doc_date AS DocDate,
                   v.status AS Status, v.branch_id AS BranchId,
                   -- اسم العميل من الإيصال، وبطاقته إن كان الاسم غير مسجَّل — شاشة إيصالات POS.
                   COALESCE(NULLIF(v.party_name, ''), c.name_ar) AS PartyName,
                   v.total_amount AS Total, v.fee_total AS AllocatedTotal,
                   v.receipt_type AS ReceiptType, v.is_reversed AS IsReversed,
                   v.parent_receipt_id AS ParentReceiptId, v.shift_id AS ShiftId,
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           WHERE bs.voucher_id = v.id) AS IsSettlementReceipt,
                   -- اتجاه الإيصال: استرداد للعميل (direction = 'refund') — يُخصم من إجمالي
                   -- الشاشة ويُوسم «استرداد» بدل ما يتجمّع كإيصال قبض — 0309.
                   EXISTS (SELECT 1 FROM customer_account_settlements bs
                           JOIN customer_account_settlement_cash_lines cl
                             ON cl.settlement_id = bs.id
                           WHERE bs.voucher_id = v.id AND cl.direction = 'refund') AS IsRefund,
                   EXISTS (SELECT 1 FROM cashier_shifts s
                           WHERE s.id = v.shift_id AND s.status = 'open') AS ShiftOpen,
                   v.journal_entry_id AS JournalEntryId,
                   t.name_ar AS TreasuryName,
                   -- مضمون جدول الإيصال في خلية واحدة: دفعة مقدمة/تسوية/خدمات البيع/حجوزات السداد — 0096.
                   COALESCE(
                     CASE WHEN v.receipt_type = 'UNALLOCATED_ADVANCE'
                          THEN 'دفعة مقدمة غير مخصصة — ' || COALESCE(t.name_ar, '')
                          WHEN v.receipt_type = 'ADVANCE'
                          THEN 'دفعة مقدمة — ' || COALESCE(t.name_ar, '') END,
                     (SELECT string_agg(i.name_ar || ' × ' ||
                              trim(to_char(bsl.settled_qty, 'FM999999990.##')) || ' — ' ||
                              trim(to_char(bsl.refund_amount, 'FM999999990.00')), ' • ')
                      FROM customer_account_settlements bs
                      JOIN customer_account_settlement_lines bsl ON bsl.settlement_id = bs.id
                      JOIN items i ON i.id = bsl.item_id
                      WHERE bs.voucher_id = v.id),
                     (SELECT string_agg(x.txt, ' • ')
                      FROM (
                        SELECT i.name_ar || ' × ' ||
                               trim(to_char(bl.quantity, 'FM999999990.##')) || ' — ' ||
                               trim(to_char(bl.net_amount, 'FM999999990.00')) AS txt
                        FROM booking_payments bp
                        JOIN bookings b ON b.id = bp.booking_id AND b.created_at >= v.created_at
                        JOIN booking_lines bl ON bl.booking_id = b.id
                        JOIN items i ON i.id = bl.item_id
                        WHERE bp.voucher_id = v.id
                        ORDER BY bl.line_no
                      ) x),
                     (SELECT string_agg(y.txt, ' • ')
                      FROM (
                        SELECT b.doc_no || ' — ' ||
                               (SELECT string_agg(DISTINCT i2.name_ar, '، ')
                                FROM booking_lines bl2 JOIN items i2 ON i2.id = bl2.item_id
                                WHERE bl2.booking_id = b.id) || ' — ' ||
                               (SELECT string_agg(DISTINCT trim(to_char(bl3.unit_price, 'FM999999990.00')), '، ')
                                FROM booking_lines bl3 WHERE bl3.booking_id = b.id) AS txt
                        FROM booking_payments bp
                        JOIN bookings b ON b.id = bp.booking_id
                        WHERE bp.voucher_id = v.id
                        ORDER BY b.doc_no
                      ) y)) AS Description,
                   COALESCE(
                     (SELECT string_agg(DISTINCT b2.notes, ' • ')
                      FROM booking_payments bp2
                      JOIN bookings b2 ON b2.id = bp2.booking_id
                      WHERE bp2.voucher_id = v.id AND b2.notes IS NOT NULL),
                     (SELECT string_agg(DISTINCT b3.notes, ' • ')
                      FROM customer_account_settlements s3
                      JOIN customer_account_settlement_lines sl3 ON sl3.settlement_id = s3.id
                      JOIN bookings b3 ON b3.id = sl3.booking_id
                      WHERE s3.voucher_id = v.id AND b3.notes IS NOT NULL),
                     v.notes) AS Notes
            FROM vouchers v
            LEFT JOIN treasuries t ON t.id = v.treasury_id
            LEFT JOIN customers c ON c.id = v.party_id
            WHERE v.id = ANY(@ids)
            ORDER BY v.doc_date DESC, v.id DESC
            """, new { ids }, cancellationToken: ct))).ToList();
        return new PagedResult<CommercialDocument>
        {
            Items = items, Total = total, Page = Math.Max(page, 1), PageSize = take
        };
    }

    public async Task<(Guid? CustomerId, string? DocNo, decimal Total, Guid BranchId)>
        GetReceiptHeaderAsync(Guid voucherId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<(Guid? CustomerId, string? DocNo,
            decimal Total, Guid BranchId)>(new CommandDefinition("""
            SELECT party_id AS CustomerId, doc_no AS DocNo, total_amount AS Total,
                   branch_id AS BranchId
            FROM vouchers
            WHERE id = @id AND voucher_type = 'receipt' AND party_type = 'C'
            """, new { id = voucherId }, cancellationToken: ct));
    }

}
