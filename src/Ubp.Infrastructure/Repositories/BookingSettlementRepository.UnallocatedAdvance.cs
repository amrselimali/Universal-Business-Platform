using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// استرداد نقدي جزئي/كلي من «دفعة مقدمة غير مخصصة» من تسوية العميلة — 0361:
/// سند صرف مسودة مرتبط بشفت الفرع المفتوح وخزينته، بحارس متاح الخزينة،
/// وحركة استرداد سالبة مرتبطة بحركات الإيداع الأقدم أولاً. حذف/إلغاء
/// سند الصرف المسودة يعكس حركاته فيعود الرصيد، ولا رصيد سالب ولا
/// استخدام مزدوج. ترحيل السند يقيّد مدين دفعات العملاء المقدمة مقابل
/// الخزينة (وسم UNALLOCATED_ADVANCE_REFUND).
/// </summary>
public sealed partial class BookingSettlementRepository
{
    public async Task<UnallocatedAdvanceRefundResult> RefundUnallocatedAdvanceAsync(
        Guid voucherId, UnallocatedAdvanceRefundInput input, Guid userId,
        CancellationToken ct = default)
    {
        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        if (input.BranchId == Guid.Empty || input.CustomerId == Guid.Empty ||
            input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (amount <= 0)
            throw new ValidationAppException("validation.unallocated_advance_amount");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var customer = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Name)>(
            new CommandDefinition(
                "SELECT id, name_ar FROM customers WHERE id = @id AND is_active",
                new { id = input.CustomerId }, tx, cancellationToken: ct));
        if (customer.Id == Guid.Empty)
            throw new NotFoundAppException("validation.customer_not_found");

        var shiftId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'open'
            ORDER BY opened_at DESC LIMIT 1
            """, new { branchId = input.BranchId }, tx, cancellationToken: ct));
        if (shiftId is null)
            throw new ValidationAppException("validation.shift_required");

        var treasury = await connection.QuerySingleOrDefaultAsync<TreasuryRow>(
            new CommandDefinition("""
            SELECT t.id AS Id, t.branch_id AS BranchId, t.account_id AS AccountId,
                   t.name_ar AS Name, t.treasury_type AS TreasuryType,
                   (SELECT m.id FROM treasury_methods m
                    WHERE m.treasury_id = t.id AND m.is_active
                    ORDER BY (m.code = 'DEFAULT') DESC, m.code LIMIT 1) AS MethodId
            FROM treasuries t
            WHERE t.id = @treasuryId AND (t.is_company_wide OR t.branch_id = @branchId
                  OR EXISTS (SELECT 1 FROM treasury_branches tb
                             WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
              AND t.is_active
            """, new { treasuryId = input.TreasuryId, branchId = input.BranchId }, tx,
            cancellationToken: ct));
        if (treasury.Id == Guid.Empty || treasury.MethodId == Guid.Empty)
            throw new ValidationAppException("validation.treasury_method_not_found");

        // حارس الخزينة نفسه: لا صرف فوق متاح خزينة الفرع في الشفت المفتوح.
        await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
            input.TreasuryId, input.BranchId, amount, null, ct, treasury.MethodId);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers
                (id, branch_id, doc_date, status, voucher_type, party_type, party_id,
                 party_name, treasury_id, total_amount, fee_total, receipt_type,
                 shift_id, notes, created_by)
            VALUES (@voucherId, @branchId, @docDate, 'draft', 'payment', 'C', @customerId,
                    @customerName, @treasuryId, @amount, 0, 'UNALLOCATED_ADVANCE_REFUND',
                    @shiftId, @notes, @userId)
            """, new
        {
            voucherId, branchId = input.BranchId, docDate = input.DocDate.Date,
            customerId = input.CustomerId, customerName = customer.Name,
            treasuryId = input.TreasuryId, amount, shiftId,
            notes = "استرداد دفعة مقدمة غير مخصصة" +
                    (string.IsNullOrWhiteSpace(input.Notes)
                        ? "" : " — " + input.Notes.Trim()),
            userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount, fee_amount)
            VALUES (@voucherId, 1, @methodId, @amount, 0)
            """, new { voucherId, methodId = treasury.MethodId, amount }, tx,
            cancellationToken: ct));

        await UnallocatedAdvanceLedger.RefundAsync(connection, tx, input.BranchId,
            input.CustomerId, voucherId, amount, userId, ct);
        var remaining = await UnallocatedAdvanceLedger.BalanceAsync(connection,
            input.BranchId, input.CustomerId, ct, tx);
        await tx.CommitAsync(ct);
        return new UnallocatedAdvanceRefundResult
        {
            VoucherId = voucherId, Amount = amount, RemainingBalance = remaining
        };
    }
}
