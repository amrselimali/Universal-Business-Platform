using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>إيداع «دفعة مقدمة غير مخصصة» المستقل ورصيدها لكل عميل وفرع — 0358.</summary>
public sealed partial class BookingCollectionRepository
{
    public async Task<AdvancePaymentResult> CollectUnallocatedAdvanceAsync(Guid voucherId,
        AdvancePaymentInput input, Guid? shiftId, string customerName, Guid methodId,
        decimal fee, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers (id, branch_id, doc_date, status, voucher_type, party_type,
                party_id, party_name, treasury_id, total_amount, fee_total, receipt_type,
                shift_id, notes, created_by)
            VALUES (@voucherId, @BranchId, @docDate, 'draft', 'receipt', 'C', @CustomerId,
                    @customerName, @TreasuryId, @Amount, @fee, 'UNALLOCATED_ADVANCE',
                    @shiftId, @notes, @userId)
            """, new { voucherId, input.BranchId, docDate = DateTime.Today, input.CustomerId,
                customerName, input.TreasuryId, input.Amount, fee, shiftId,
                notes = string.IsNullOrWhiteSpace(input.Notes)
                    ? "دفعة مقدمة غير مخصصة" : input.Notes.Trim(), userId }, tx,
            cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id, amount, fee_amount)
            VALUES (@voucherId, 1, @methodId, @Amount, @fee)
            """, new { voucherId, methodId, input.Amount, fee }, tx, cancellationToken: ct));
        await UnallocatedAdvanceLedger.InsertDepositAsync(connection, tx, input.BranchId,
            input.CustomerId, voucherId, TreasuryFeeRules.Net(input.Amount, fee),
            UnallocatedAdvanceLedger.Standalone, userId, ct);
        await tx.CommitAsync(ct);
        return new AdvancePaymentResult { VoucherId = voucherId, Amount = input.Amount, Fee = fee };
    }

    public async Task<decimal> UnallocatedAdvanceBalanceAsync(Guid branchId, Guid customerId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await UnallocatedAdvanceLedger.BalanceAsync(connection, branchId, customerId, ct);
    }
}
