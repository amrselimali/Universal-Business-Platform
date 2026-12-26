using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    /// <summary>
    /// تحويل بين خزينتين من مصروفات التشغيل (0363): سند تحويل مسودة
    /// مرتبط بالشفت المفتوح في الفرع، فتدخل حركته فورًا في حركة
    /// الخزينتين ومتوقعهما وحارس النقدية كما تدخل مسودة سند التحويل
    /// القائمة، ويرحّل مع اعتماد مراجعة الشفت. حارس النقدية يفحص متاح
    /// المرسلة قبل الحفظ فيُرفض ما فوقه، والرسوم صفر للتحويل الداخلي.
    /// </summary>
    public async Task<Guid> CreateTreasuryTransferAsync(Guid id,
        TreasuryTransferInput input, Guid userId, CancellationToken ct = default)
    {
        input.Amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        if (input.Amount <= 0)
            throw new ValidationAppException("validation.voucher_amount");
        if (input.FromTreasuryId == Guid.Empty || input.ToTreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        if (input.FromTreasuryId == input.ToTreasuryId)
            throw new ValidationAppException("validation.transfer_same_treasury");

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var shiftId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM cashier_shifts
            WHERE branch_id = @branchId AND status = 'open'
            ORDER BY opened_at DESC LIMIT 1
            """, new { branchId = input.BranchId }, tx, cancellationToken: ct));
        if (shiftId is null)
            throw new ValidationAppException("validation.shift_not_open");

        foreach (var treasuryId in new[] { input.FromTreasuryId, input.ToTreasuryId })
        {
            var treasury = await GetTreasuryRowAsync(connection, tx, treasuryId, ct,
                    input.BranchId)
                ?? throw new ValidationAppException("validation.treasury_not_found");
            if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId
                && !treasury.IsLinked)
                throw new ValidationAppException("validation.treasury_branch_mismatch");
        }

        // طريقة دفع المرسلة الأولى النشطة لسطر السند، بلا رسوم داخلية.
        var methodId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM treasury_methods
            WHERE treasury_id = @treasuryId AND is_active
            ORDER BY code LIMIT 1
            """, new { treasuryId = input.FromTreasuryId }, tx, cancellationToken: ct));
        if (methodId is null)
            throw new ValidationAppException("validation.treasury_method_not_found");

        await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
            input.FromTreasuryId, input.BranchId, input.Amount, null, ct);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO vouchers (id, branch_id, doc_date, status, voucher_type,
                treasury_id, to_treasury_id, total_amount, fee_total, receipt_type,
                shift_id, notes, created_by)
            VALUES (@id, @BranchId, CURRENT_DATE, 'draft', 'transfer',
                    @FromTreasuryId, @ToTreasuryId, @Amount, 0, 'ORIGINAL',
                    @shiftId, @Notes, @userId)
            """, new
        {
            id, input.BranchId, input.FromTreasuryId, input.ToTreasuryId,
            input.Amount, shiftId, input.Notes, userId
        }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO voucher_lines (voucher_id, line_no, treasury_method_id,
                amount, fee_amount)
            VALUES (@id, 1, @methodId, @Amount, 0)
            """, new { id, methodId, input.Amount }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return id;
    }
}
