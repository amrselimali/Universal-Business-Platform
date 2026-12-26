using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class PosRepository
{
    private static async Task<ReceiptEditRow> LoadEditableAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        var original = await connection.QuerySingleOrDefaultAsync<ReceiptEditRow>(
            new CommandDefinition("""
            SELECT v.id AS Id, v.branch_id AS BranchId, v.doc_date AS DocDate,
                   v.party_id AS CustomerId, v.party_name AS PartyName,
                   v.treasury_id AS TreasuryId, v.total_amount AS TotalAmount,
                   v.fee_total AS FeeTotal, v.provider_fee_total AS ProviderFeeTotal,
                   v.shift_id AS ShiftId, v.status AS Status,
                   v.is_reversed AS IsReversed, v.receipt_type AS ReceiptType,
                   COALESCE((SELECT s.review_status FROM cashier_shifts s
                             WHERE s.id = v.shift_id), '') AS ShiftReviewStatus
            FROM vouchers v
            WHERE v.id = @id AND v.voucher_type = 'receipt' FOR UPDATE OF v
            """, new { id }, tx, cancellationToken: ct)) ?? throw new NotFoundAppException();
        // التعديل صار بصلاحية مستقلة: يقبل المسودة والمُرحّل، ولا يشترط بقاء شفت الأصل مفتوحًا.
        if (original.Status is not (VoucherStatuses.Draft or VoucherStatuses.Posted) ||
            original.IsReversed || original.ReceiptType == VoucherReceiptTypes.Reversal)
            throw new ValidationAppException("validation.receipt_not_editable");
        var isSettlement = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM customer_account_settlements WHERE voucher_id = @id)",
            new { id }, tx, cancellationToken: ct));
        if (isSettlement) throw new ValidationAppException("validation.receipt_not_editable");
        return original;
    }

    private static async Task<string> NextReceiptNoAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid branchId, DateTime docDate, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT next_document_number('RCV'::varchar, @branchId::uuid, @date::date, " +
            "'RCV'::varchar, 6::smallint)", new { branchId, date = docDate.Date }, tx,
            cancellationToken: ct));

    private static Task InsertEditedVoucherAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid voucherId, string docNo, ReceiptEditRow original,
        Guid customerId, string customerName, Guid treasuryId, decimal amount, decimal fee,
        decimal providerFee, string receiptType, Guid parentId, Guid? shiftId, string status,
        Guid userId, string notes, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers
                (id, branch_id, doc_date, doc_no, status, voucher_type, party_type, party_id,
                 party_name, treasury_id, total_amount, fee_total, provider_fee_total,
                 receipt_type, parent_receipt_id, shift_id, notes, created_by)
            VALUES (@voucherId, @branchId, @docDate, @docNo, @status, 'receipt', 'C',
                    @customerId, @customerName, @treasuryId, @amount, @fee, @providerFee,
                    @receiptType, @parentId, @shiftId, @notes, @userId)
            """, new
        {
            voucherId, branchId = original.BranchId, docDate = original.DocDate.Date, docNo,
            status, customerId, customerName, treasuryId, amount, fee, providerFee, receiptType,
            parentId, shiftId, notes, userId
        }, tx, cancellationToken: ct));

    private static Task InsertEditedLineAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid voucherId, int lineNo, Guid methodId, decimal amount,
        decimal fee, string? reference, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount, fee_amount,
                reference)
            VALUES (@voucherId, @lineNo, @methodId, @amount, @fee, @reference)
            """, new { voucherId, lineNo, methodId, amount, fee, reference }, tx,
            cancellationToken: ct));

    /// <summary>
    /// نقل تخصيصات الأصل (حجوزات وفواتير معاً) للإيصال المعدّل بنفس
    /// دورة العمل الحالية: مجموع التخصيص = صافي المعدّل كاملاً موزعاً
    /// بنسب التخصيصات الأصلية — فلا يبقى تخصيص فاتورة على الأصل
    /// المعكوس ولا يتجاوز المجموع الصافي.
    /// </summary>
    private static async Task ReallocateBookingPaymentsAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid originalId, Guid adjustedId, ReceiptEditInput input,
        CancellationToken ct)
    {
        var allocatedBefore = await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition("""
                SELECT COALESCE((SELECT SUM(amount) FROM booking_payments
                                 WHERE voucher_id = @originalId), 0)
                     + COALESCE((SELECT SUM(amount) FROM document_allocations
                                 WHERE source_voucher_id = @originalId), 0)
                     + COALESCE((SELECT SUM(amount)
                                 FROM customer_unallocated_advance_movements
                                 WHERE voucher_id = @originalId AND status = 'active'), 0)
                """, new { originalId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE booking_payments SET voucher_id = @adjustedId WHERE voucher_id = @originalId",
            new { adjustedId, originalId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE document_allocations SET source_voucher_id = @adjustedId
            WHERE source_voucher_id = @originalId
            """, new { adjustedId, originalId }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE customer_unallocated_advance_movements
            SET voucher_id = @adjustedId, customer_id = @customerId
            WHERE voucher_id = @originalId AND status = 'active'
            """, new { adjustedId, originalId, customerId = input.CustomerId }, tx,
            cancellationToken: ct));
        // الأساس هو مجموع التخصيص الأصلي حتى يصل المجموع لصافي
        // المعدّل كاملاً كما كانت دورة تعديل POS، بسقف الصافي نفسه.
        await VoucherAllocationCap.RescaleAndCapAsync(connection, tx, adjustedId,
            allocatedBefore, input.Amount - input.FeeAmount, ct);
    }

    private sealed class ReceiptEditRow
    {
        public Guid Id { get; set; }
        public Guid BranchId { get; set; }
        public DateTime DocDate { get; set; }
        public Guid CustomerId { get; set; }
        public string? PartyName { get; set; }
        public Guid TreasuryId { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal FeeTotal { get; set; }
        public decimal ProviderFeeTotal { get; set; }
        public Guid? ShiftId { get; set; }
        public string Status { get; set; } = "";
        public bool IsReversed { get; set; }
        public string ReceiptType { get; set; } = VoucherReceiptTypes.Original;
        /// <summary>إيصال تسوية شفت الدكتور الخارجي (يُنشأ عند الإقفال ولا يُحذف يدويًا).</summary>
        public bool IsShiftSettlement { get; set; }
        public string ShiftReviewStatus { get; set; } = "";
    }
}
