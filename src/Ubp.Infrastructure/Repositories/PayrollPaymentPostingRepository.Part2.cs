using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من PayrollPaymentPostingRepository — تقسيم لسقف 300 سطر (السلوك لم يتغير).</summary>
public sealed partial class PayrollPaymentPostingRepository
{
    public async Task<Guid> CreatePaymentEntryAsync(NpgsqlConnection? connection,
        NpgsqlTransaction? tx, PayrollPaymentEntryInput input, Guid userId,
        CancellationToken ct = default)
    {
        // قيد صرف المرتبات يُبنى من الصفر — لا يُنسخ نمط قيد سند الصرف
        // BuildVoucherGl (غير متوازن مع الرسوم بمقدار 2×Fee). عمولة
        // التحويل المدخلة في خطة السداد (0288) سطر مدين متوازن هنا.
        if (input.Amount <= 0 || input.TransferFee < 0
            || (input.TransferFee > 0 && input.TransferFeeAccountId is null))
            throw new ValidationAppException("validation.payment_amount_invalid");

        var entryId = Guid.CreateVersion7();
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            var ownsTx = tx is null;
            tx ??= await connection.BeginTransactionAsync(ct);
            try
            {
                // قيد الصرف يسوّي الصافي فقط (قرار المستخدم 2026-12-06): حسابا
                // 2290 (مساهمات صاحب العمل) و2260 (الضريبة) لا يدخلان القيد
                // إطلاقاً — يُسوَّيان لاحقاً بسند صرف يدوي.
                var totalAmount = input.Amount + input.TransferFee;

                var journalType = input.TreasuryType == TreasuryTypes.Cash ? "cash" : "bank";
                var journalId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                    "SELECT id FROM journals WHERE journal_type = @journalType AND is_active " +
                    "ORDER BY sort_order LIMIT 1", new { journalType }, tx,
                    cancellationToken: ct))
                    ?? throw new ValidationAppException("validation.journal_not_found");

                var entryDate = input.EntryDate.Date;
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entries (id, journal_id, branch_id, entry_date, reference,
                        description, status, source_type, source_id, total_debit, total_credit, created_by)
                    VALUES (@entryId, @journalId, @branchId, @entryDate, @reference,
                            @description, 'draft', 'payroll_payment', @sourceId,
                            @totalAmount, @totalAmount, @userId)
                    """, new
                {
                    entryId, journalId, branchId = input.BranchId, entryDate,
                    reference = input.Reference, description = input.Description,
                    sourceId = input.PaymentId, totalAmount, userId
                }, tx, cancellationToken: ct));

                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                        debit, credit, branch_id, entry_date)
                    VALUES (@lineId, @entryId, 1, @accountId, @description, @amount, 0,
                            @branchId, @entryDate)
                    """, new
                {
                    lineId = Guid.CreateVersion7(), entryId, accountId = input.PayableAccountId,
                    description = "Payroll net payable", amount = input.Amount,
                    branchId = input.BranchId, entryDate
                }, tx, cancellationToken: ct));

                if (input.TransferFee > 0)
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                            debit, credit, branch_id, entry_date)
                        VALUES (@lineId, @entryId, 2, @accountId, @description, @amount, 0,
                                @branchId, @entryDate)
                        """, new
                    {
                        lineId = Guid.CreateVersion7(), entryId,
                        accountId = input.TransferFeeAccountId!.Value,
                        description = "Payroll transfer fee", amount = input.TransferFee,
                        branchId = input.BranchId, entryDate
                    }, tx, cancellationToken: ct));

                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                        debit, credit, branch_id, entry_date)
                    VALUES (@lineId, @entryId, @lineNo, @accountId, @description, 0, @amount,
                            @branchId, @entryDate)
                    """, new
                {
                    lineId = Guid.CreateVersion7(), entryId,
                    lineNo = input.TransferFee > 0 ? 3 : 2,
                    accountId = input.CreditAccountId,
                    description = "Payroll payment", amount = totalAmount,
                    branchId = input.BranchId, entryDate
                }, tx, cancellationToken: ct));


                // النقدي فقط يمر ببوابة الشفت: مسودة مرتبطة بالشفت المفتوح — أو
                // المغلق بانتظار اعتماد مراجعته (طفيفة 5) — حتى اعتمادها، وإلا
                // يُرحَّل فوراً؛ غير النقدي يُرحَّل فوراً دائماً.
                var isCash = input.TreasuryType == TreasuryTypes.Cash;
                if (isCash && await ShiftPostingGate.TryDeferAsync(connection, tx,
                        input.BranchId, entryId, ct, includeAwaitingReview: true))
                {
                    // بقي مسودة مرتبطة بالشفت — يُرحَّل مع اعتماد المراجعة.
                }
                else
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        "SELECT fn_gl_post_entry(@entryId, @userId)",
                        new { entryId, userId }, tx, cancellationToken: ct));
                }

                if (ownsTx) await tx.CommitAsync(ct);
                return entryId;
            }
            catch
            {
                if (ownsTx) await tx.RollbackAsync(ct);
                throw;
            }
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

}