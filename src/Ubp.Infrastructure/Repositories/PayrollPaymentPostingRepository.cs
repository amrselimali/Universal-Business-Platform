using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// طريقة دفع فرع محلولة لصرف المرتبات: الطريقة + خزينتها وحساباتها.
/// <see cref="IsCashTreasury"/> من نوع الخزينة نفسها (لا من نوع الطريقة):
/// الخزينة النقدية تُدفع من حسابها ويُفحص رصيدها وتخضع لبوابة الشفت،
/// وغير النقدية تُدفع من حساب المقاصة الخاص بالطريقة وتُرحَّل فوراً.
/// </summary>
public sealed record PayrollPaymentMethod(
    Guid MethodId,
    Guid TreasuryId,
    string Code,
    string NameAr,
    string MethodType,
    Guid? ClearingAccountId,
    Guid TreasuryAccountId,
    string TreasuryType,
    string TreasuryName)
{
    public bool IsCashTreasury => TreasuryType == TreasuryTypes.Cash;
}

/// <summary>مدخلات قيد صرف مرتبات لموظف واحد — القيد يُبنى من الصفر (سطران، بلا رسوم).</summary>
public sealed record PayrollPaymentEntryInput(
    Guid PaymentId,
    Guid BranchId,
    DateTime EntryDate,
    string Reference,
    string Description,
    Guid PayableAccountId,
    Guid CreditAccountId,
    decimal Amount,
    string TreasuryType);

/// <summary>
/// قيد صرف المرتبات + فحص رصيد الخزينة (البند 1 من خطة باقي دورة المرتبات).
/// إنشاء القيد يقبل اتصالاً/معاملة خارجية اختيارية: إن مُرِّرا استُخدما كما هما
/// (ليستطيع البند 2 تغليف ترحيل الدورة كاملاً في معاملة واحدة وإعادة استخدام
/// نفس الدوال)، وإن لم يُمرَّرا فُتح اتصال ومعاملة خاصان بهذا القيد.
/// </summary>
public interface IPayrollPaymentPostingRepository
{
    /// <summary>طريقة دفع نشطة لخزينة نشطة ظاهرة للفرع، بكود الطريقة؛ null إن لم توجد.</summary>
    Task<PayrollPaymentMethod?> GetBranchMethodAsync(Guid branchId, string methodCode,
        CancellationToken ct = default);

    /// <summary>الرصيد المتاح للخزينة — نفس معادلة المصروفات التشغيلية (الأستاذ + مسودات الشفت).</summary>
    Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, CancellationToken ct = default);

    /// <summary>مانع: يرفض إن كان المتاح أقل من المطلوب (نفس رسالة المصروفات التشغيلية).</summary>
    Task EnsureTreasuryCoversAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid treasuryId, decimal total, CancellationToken ct = default);

    /// <summary>
    /// ينشئ قيد صرف المرتبات: مدين <c>payroll_payable</c> / دائن حساب الخزينة أو المقاصة،
    /// دفتر <c>cash</c> للخزينة النقدية وإلا <c>bank</c>، <c>source_type='payroll_payment'</c>،
    /// و<c>source_id</c> هو معرّف الدفعة (فهرس المصدر الفريد يمنع قيداً ثانياً لنفس الدفعة).
    /// النقدي يمر ببوابة الشفت (مسودة حتى اعتماد المراجعة إن وُجد شفت مفتوح)،
    /// وغير النقدي يُرحَّل فوراً دائماً.
    /// </summary>
    Task<Guid> CreatePaymentEntryAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        PayrollPaymentEntryInput input, Guid userId, CancellationToken ct = default);
}

public sealed class PayrollPaymentPostingRepository : IPayrollPaymentPostingRepository
{
    private readonly IDbConnectionFactory _factory;

    public PayrollPaymentPostingRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<PayrollPaymentMethod?> GetBranchMethodAsync(Guid branchId,
        string methodCode, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollPaymentMethod>(
            new CommandDefinition("""
                SELECT m.id AS MethodId, m.treasury_id AS TreasuryId, m.code AS Code,
                       m.name_ar AS NameAr, m.method_type AS MethodType,
                       m.clearing_account_id AS ClearingAccountId,
                       t.account_id AS TreasuryAccountId, t.treasury_type AS TreasuryType,
                       t.name_ar AS TreasuryName
                FROM treasury_methods m
                JOIN treasuries t ON t.id = m.treasury_id
                WHERE m.code = @methodCode AND m.is_active AND t.is_active
                  AND (t.is_company_wide OR t.branch_id = @branchId
                       OR EXISTS (SELECT 1 FROM treasury_branches tb
                                  WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
                ORDER BY t.code, m.code
                LIMIT 1
                """, new { branchId, methodCode }, cancellationToken: ct));
    }

    public Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, CancellationToken ct = default) =>
        OperatingExpenseRepository.TreasuryAvailableBalanceAsync(connection, tx, treasuryId,
            null, ct);

    public async Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, decimal total, CancellationToken ct = default)
    {
        if (tx is not null)
        {
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
                treasuryId, total, null, ct);
            return;
        }

        // بلا معاملة خارجية: معاملة قراءة قصيرة خاصة بهذا الفحص فقط.
        await using var ownTx = await connection.BeginTransactionAsync(ct);
        try
        {
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, ownTx,
                treasuryId, total, null, ct);
            await ownTx.CommitAsync(ct);
        }
        catch
        {
            await ownTx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<Guid> CreatePaymentEntryAsync(NpgsqlConnection? connection,
        NpgsqlTransaction? tx, PayrollPaymentEntryInput input, Guid userId,
        CancellationToken ct = default)
    {
        // قيد صرف المرتبات يُبنى من الصفر بلا رسوم إطلاقاً — لا يُنسخ نمط قيد
        // سند الصرف BuildVoucherGl (غير متوازن مع الرسوم بمقدار 2×Fee).
        if (input.Amount <= 0)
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
                            @amount, @amount, @userId)
                    """, new
                {
                    entryId, journalId, branchId = input.BranchId, entryDate,
                    reference = input.Reference, description = input.Description,
                    sourceId = input.PaymentId, amount = input.Amount, userId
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

                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                        debit, credit, branch_id, entry_date)
                    VALUES (@lineId, @entryId, 2, @accountId, @description, 0, @amount,
                            @branchId, @entryDate)
                    """, new
                {
                    lineId = Guid.CreateVersion7(), entryId, accountId = input.CreditAccountId,
                    description = "Payroll payment", amount = input.Amount,
                    branchId = input.BranchId, entryDate
                }, tx, cancellationToken: ct));

                // النقدي فقط يمر ببوابة الشفت: مسودة مرتبطة بالشفت المفتوح حتى اعتماد
                // مراجعته، وإلا يُرحَّل فوراً؛ غير النقدي يُرحَّل فوراً دائماً.
                var isCash = input.TreasuryType == TreasuryTypes.Cash;
                if (isCash && await ShiftPostingGate.TryDeferAsync(connection, tx,
                        input.BranchId, entryId, ct))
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
