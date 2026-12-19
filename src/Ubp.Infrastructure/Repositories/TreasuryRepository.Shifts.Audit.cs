using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    public async Task<IReadOnlyList<ShiftReviewItem>> ListReviewItemsAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await QueryReviewItemsAsync(connection, shiftId, ct)).ToList();
    }

    private static async Task<IReadOnlyList<ShiftReviewItem>> QueryReviewItemsAsync(
        NpgsqlConnection connection, Guid shiftId, CancellationToken ct) =>
        (await connection.QueryAsync<ShiftReviewItem>(new CommandDefinition("""
            SELECT i.id AS Id, i.shift_id AS ShiftId, i.screen_code AS ScreenCode,
                   i.entity_type AS EntityType, i.entity_id AS EntityId, i.doc_no AS DocNo,
                   i.doc_date AS DocDate, i.party_name AS PartyName, i.amount AS Amount,
                   i.doc_status AS DocStatus, i.status AS Status, i.reviewed_at AS ReviewedAt,
                   u.username AS ReviewedBy
            FROM shift_review_items i
            LEFT JOIN users u ON u.id = i.reviewed_by
            WHERE i.shift_id = @shiftId
            ORDER BY i.doc_date, i.doc_no, i.entity_id
            """, new { shiftId }, cancellationToken: ct))).ToList();

    /// <summary>ترحيل الشفت للحسابات: تعليمها «تحت المراجعة» حتى لو بلا بيانات — 0079.</summary>
    public async Task<bool> PostShiftAsync(Guid shiftId, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE cashier_shifts SET review_status = 'pending', updated_by = @userId
            WHERE id = @shiftId AND status = 'closed'
            """, new { shiftId, userId }, tx, cancellationToken: ct)) > 0;
        if (!updated) return false;

        // ترحيل إيصالات تسوية حساب العميل المسودة مع الشفت (القيد المسودة يصبح مرحّلًا) — 0096.
        var settlements = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT v.id
            FROM vouchers v
            JOIN customer_account_settlements bs ON bs.voucher_id = v.id AND bs.status = 'draft'
            JOIN cashier_shifts s ON s.id = @shiftId
            WHERE v.status = 'draft' AND v.branch_id = s.branch_id
              AND v.created_at >= s.opened_at
              AND (s.closed_at IS NULL OR v.created_at <= s.closed_at)
            """, new { shiftId }, tx, cancellationToken: ct));
        foreach (var voucherId in settlements)
            await BookingSettlementRepository.PostCoreAsync(connection, tx, voucherId, userId, ct);

        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// الحركات المسودة المعلّقة على الشفت والتي ستُرحَّل عند «اعتماد المراجعة» (0220):
    /// قيود مسودة + إيصالات/تنفيذات مسودة بلا قيد بعد + مصروفات تشغيلية مسودة (0227).
    /// تُعرض للمحاسب قبل التأكيد.
    /// </summary>
    public async Task<IReadOnlyList<ShiftDraftPosting>> ListDraftPostingsAsync(Guid shiftId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<ShiftDraftPosting>(new CommandDefinition("""
            SELECT e.id AS EntryId, e.source_type AS SourceType,
                   CASE e.source_type
                       WHEN 'voucher' THEN 'سند/إيصال'
                       WHEN 'execution' THEN 'تنفيذ خدمة'
                       WHEN 'employee_advance' THEN 'سلفة موظف'
                       WHEN 'operating_expense' THEN 'مصروف تشغيلي'
                       WHEN 'clearing_settlement' THEN 'تسوية حساب وسيط'
                       WHEN 'cash_handover' THEN 'تسليم نقدية'
                       WHEN 'purchase_return' THEN 'مرتجع مشتريات'
                       WHEN 'invoice' THEN 'فاتورة'
                       WHEN 'service_transfer' THEN 'تحويل خدمات'
                       WHEN 'service_transfer_correction' THEN 'تصحيح تحويل خدمات قديم'
                       WHEN 'service_transfer_reversal' THEN 'عكس تحويل خدمات'
                       WHEN 'stock_document' THEN 'حركة مخزون'
                       WHEN 'cash_shift' THEN 'فرق شفت'
                       WHEN 'employee_session' THEN 'جلسة موظف'
                       ELSE e.source_type END AS SourceLabel,
                   e.reference AS DocNo, e.entry_date AS EntryDate,
                   e.description AS Description, e.total_debit AS Amount,
                   NULL::text AS PartyName
            FROM journal_entries e
            WHERE e.shift_id = @shiftId AND e.status = 'draft'
            UNION ALL
            SELECT v.id, 'voucher', 'سند/إيصال', v.doc_no, v.doc_date,
                   COALESCE(v.notes, 'إيصال مسودة يُرحَّل مع الاعتماد'), v.total_amount,
                   v.party_name
            FROM vouchers v
            WHERE v.shift_id = @shiftId AND v.status = 'draft'
              AND NOT EXISTS (SELECT 1 FROM journal_entries e
                              WHERE e.source_type = 'voucher' AND e.source_id = v.id)
            UNION ALL
            SELECT be.id, 'execution', 'تنفيذ خدمة', be.doc_no, be.execution_date,
                   'تنفيذ خدمات مسودة يُرحَّل مع الاعتماد',
                   COALESCE((SELECT SUM(el.total_amount) FROM booking_execution_lines el
                             WHERE el.execution_id = be.id), 0),
                   c.name_ar
            FROM booking_executions be
            LEFT JOIN bookings b ON b.id = be.booking_id
            LEFT JOIN customers c ON c.id = b.customer_id
            WHERE be.shift_id = @shiftId AND be.status = 'draft'
            UNION ALL
            -- مصروفات تشغيلية مسودة بلا قيد بعد: تُرحَّل تلقائيًا مع الاعتماد — 0227.
            SELECT o.id, 'operating_expense', 'مصروف تشغيلي',
                   COALESCE(o.doc_no, 'EXP-' || left(replace(o.id::text, '-', ''), 8)),
                   o.doc_date, COALESCE(o.notes, 'مصروف تشغيلي مسودة يُرحَّل مع الاعتماد'),
                   o.total_amount, s.name_ar
            FROM operating_expenses o
            JOIN cashier_shifts sh ON sh.id = @shiftId
            JOIN suppliers s ON s.id = o.supplier_id
            WHERE o.branch_id = sh.branch_id AND o.status = 'DRAFT'
              AND o.created_at >= sh.opened_at
              AND (sh.closed_at IS NULL OR o.created_at <= sh.closed_at)
              AND NOT EXISTS (SELECT 1 FROM journal_entries e
                              WHERE e.source_type = 'operating_expense' AND e.source_id = o.id)
            ORDER BY 4, 2
            """, new { shiftId }, cancellationToken: ct))).ToList();
    }

}
