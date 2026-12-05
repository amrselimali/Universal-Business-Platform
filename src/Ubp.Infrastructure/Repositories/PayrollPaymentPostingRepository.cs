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
    /// النقدي يمر ببوابة الشفت (مسودة حتى اعتماد المراجعة إن وُجد شفت مفتوح أو مغلق
    /// بانتظار المراجعة)، وغير النقدي يُرحَّل فوراً دائماً.
    /// حصة صاحب العمل (المشكلة 5): تُسوَّى في القيد نفسه بسطرين إضافيين — مدين
    /// <c>payroll_employer_payable</c> / دائن الخزينة أو المقاصة — بقيمة حصة الموظف
    /// في الدورة (من تفاصيل نتيجته المخزنة، نفس مصدر قيد الاستحقاق)، كاملةً عند
    /// الصرف الكامل ومتناسبةً مع المدفوع عند الصرف الجزئي؛ وإن لم يُضبط الحساب
    /// المربوط فشل الصرف صراحةً برمز <c>validation.posting_account_missing</c>
    /// (بلا احتياطي صامت وبلا سند منفصل). دفعات التسوية النهائية (بلا دورة) لا
    /// تُسوِّي حصة صاحب عمل هنا.
    /// </summary>
    Task<Guid> CreatePaymentEntryAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        PayrollPaymentEntryInput input, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// الدورات التي لها قيود دفع مسودة معلّقة (نقدي مؤجَّل عبر بوابة الشفت بانتظار
    /// اعتماد مراجعة الشفت) — لمؤشر شاشة الدورات (المشكلة 8): حالة <c>Paid</c>
    /// تعني أن النقد سُجَّل في صفوف الدفعات، وهذا الاستعلام يبيّن أن ترحيل قيود
    /// الدفع نفسه ما زال معلّقاً. يُرجع معرّفات الدورات المطلوبة التي لها قيد
    /// دفع واحد على الأقل بحالة مسودة فقط.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> ListRunsWithPendingDraftPaymentsAsync(
        IEnumerable<Guid> runIds, CancellationToken ct = default);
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

    public async Task<IReadOnlyCollection<Guid>> ListRunsWithPendingDraftPaymentsAsync(
        IEnumerable<Guid> runIds, CancellationToken ct = default)
    {
        var ids = runIds.Distinct().ToArray();
        if (ids.Length == 0) return Array.Empty<Guid>();
        await using var connection = await _factory.OpenAsync(ct);
        // قيد الدفع يُربط بالدفعة عبر payroll_payments.journal_entry_id؛ والمسودة
        // تعني أنه مؤجَّل عبر بوابة الشفت (أو لم يُرحَّل بعد) لا أنه لم يُنشأ.
        var rows = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT DISTINCT p.payroll_run_id
            FROM payroll_payments p
            JOIN journal_entries e ON e.id = p.journal_entry_id
            WHERE p.payroll_run_id = ANY(@ids)
              AND e.source_type = 'payroll_payment' AND e.status = 'draft'
            """, new { ids }, cancellationToken: ct));
        return rows.ToList();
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
                // تسوية حصة صاحب العمل في القيد نفسه (المشكلة 5 — قرار المستخدم):
                // تُرحَّل مع قيد دفع المرتبات في الحساب المربوط لها فقط.
                // تُحسب قبل إنشاء القيد لتدخل في إجماليه وفي فحص رصيد الخزينة.
                var employer = await ResolveEmployerSettlementAsync(connection, tx,
                    input.PaymentId, input.Amount, ct);
                var employerAmount = employer?.Amount ?? 0m;
                var totalAmount = input.Amount + employerAmount;

                // الخزينة النقدية: فحص الرصيد يغطي صافي الموظف + حصة صاحب العمل معاً
                // (فحص المتصل المسبق يغطي الصافي فقط)؛ غير النقدي بلا فحص رصيد أصلاً.
                if (employer is { Amount: > 0 } && input.TreasuryType == TreasuryTypes.Cash
                    && employer.TreasuryId is { } treasuryId)
                    await EnsureTreasuryCoversAsync(connection, tx, treasuryId, totalAmount, ct);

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

                if (employer is { Amount: > 0 })
                {
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                            debit, credit, branch_id, entry_date)
                        VALUES (@lineId, @entryId, 3, @accountId, @description, @amount, 0,
                                @branchId, @entryDate)
                        """, new
                    {
                        lineId = Guid.CreateVersion7(), entryId,
                        accountId = employer.PayableAccountId,
                        description = "Employer contributions payable", amount = employerAmount,
                        branchId = input.BranchId, entryDate
                    }, tx, cancellationToken: ct));

                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO journal_entry_lines (id, entry_id, line_no, account_id, description,
                            debit, credit, branch_id, entry_date)
                        VALUES (@lineId, @entryId, 4, @accountId, @description, 0, @amount,
                                @branchId, @entryDate)
                        """, new
                    {
                        lineId = Guid.CreateVersion7(), entryId, accountId = input.CreditAccountId,
                        description = "Employer contributions payment", amount = employerAmount,
                        branchId = input.BranchId, entryDate
                    }, tx, cancellationToken: ct));
                }

                // النقدي فقط يمر ببوابة الشفت: مسودة مرتبطة بالشفت المفتوح — أو
                // المغلق بانتظار اعتماد مراجعته (طفيفة 5) — حتى اعتمادها، وإلا
                // يُرحَّل فوراً؛ غير النقدي يُرحَّل فوراً دائماً. وحصة صاحب العمل
                // في سطور القيد نفسه فتخضع لنفس التأجيل تلقائياً.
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

    /// <summary>حصة صاحب العمل المستحقة تسويتها في هذه الدفعة، أو null إن لم توجد.</summary>
    private sealed record EmployerSettlement(decimal Amount, Guid PayableAccountId, Guid? TreasuryId);

    /// <summary>
    /// حصة صاحب العمل للموظف في دورته (المشكلة 5) — من نفس مصدر قيد الاستحقاق
    /// تماماً (<c>PayrollPostingService</c>): تفاصيل النتيجة المخزنة
    /// (<c>payroll_result_details</c> بند <c>EMPLOYER_COST</c>) ناقص الإجمالي،
    /// وبحد أدنى صفر. لا تُخزَّن حصة مستقلة لكل موظف: التفاصيل المخزنة هي المصدر،
    /// فأي تغيير في الاستحقاق (عكس/إعادة ترحيل) يغيّر المصدر نفسه ولا يخلق
    /// انجرافاً بين قيمتين مخزنتين.
    /// الصرف الجزئي يصفّي الحصة متناسبةً مع المدفوع من الصافي، والصرف المكمل
    /// للصافي يصفّي الباقي كاملاً (فلا يتبقى كسر تقريب)؛ وما سُدِّد من الحصة في
    /// دفعات سابقة (مدين حساب حصة صاحب العمل في قيود دفع الدورة نفسها) يُخصم.
    /// دفعة بلا دورة (تسوية نهائية) أو بلا نتيجة/بلا حصة تعيد null بلا أي أثر.
    /// الحساب المربوط يُحل من <c>posting_defaults</c> عبر <c>Need</c> — فإن لم
    /// يكن مضبوطاً فشل الصرف صراحةً برمز <c>validation.posting_account_missing</c>
    /// (بلا احتياطي صامت على حساب صافي الموظفين).
    /// </summary>
    private static async Task<EmployerSettlement?> ResolveEmployerSettlementAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid paymentId, decimal paymentAmount,
        CancellationToken ct)
    {
        var payment = await connection.QuerySingleOrDefaultAsync<(Guid? RunId, Guid EmployeeId, Guid? TreasuryId)>(
            new CommandDefinition("""
                SELECT payroll_run_id AS RunId, employee_id AS EmployeeId,
                       treasury_id AS TreasuryId
                FROM payroll_payments WHERE id = @paymentId
                """, new { paymentId }, tx, cancellationToken: ct));
        // دفعة بلا دورة (تسوية نهائية، payroll_run_id NULL) أو بلا صف: لا حصة هنا.
        if (payment.RunId is not { } runId) return null;

        var result = await connection.QuerySingleOrDefaultAsync<(Guid Id, decimal Gross, decimal Net)>(
            new CommandDefinition("""
                SELECT id AS Id, gross_amount AS Gross, net_amount AS Net
                FROM payroll_results
                WHERE payroll_run_id = @runId AND employee_id = @employeeId
                """, new { runId, employeeId = payment.EmployeeId }, tx, cancellationToken: ct));
        if (result.Id == Guid.Empty || result.Net <= 0) return null;

        var employerCost = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0) FROM payroll_result_details
            WHERE payroll_result_id = @resultId AND item_code ILIKE 'EMPLOYER_COST'
            """, new { resultId = result.Id }, tx, cancellationToken: ct));
        var total = Math.Round(Math.Max(0, employerCost - result.Gross), 2,
            MidpointRounding.AwayFromZero);
        if (total <= 0) return null;

        // الحساب المربوط فقط — بلا احتياطي صامت (قرار المستخدم في المشكلة 5).
        var employerPayable = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key",
            new { key = PostingKeys.PayrollEmployerPayable }, tx, cancellationToken: ct))
            ?? throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.PayrollEmployerPayable, ["module"] = "payroll"
                });

        var alreadySettled = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(l.debit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.source_type = 'payroll_payment'
              AND e.source_id IN (SELECT id FROM payroll_payments
                                  WHERE payroll_run_id = @runId AND employee_id = @employeeId)
              AND l.account_id = @employerPayable
            """, new { runId, employeeId = payment.EmployeeId, employerPayable }, tx,
            cancellationToken: ct));
        var remainder = Math.Round(total - alreadySettled, 2, MidpointRounding.AwayFromZero);
        if (remainder <= 0) return null;

        // المدفوع من الصافي حتى الآن يشمل هذه الدفعة (صفها سُجِّل قبل إنشاء القيد):
        // اكتمال الصافي يعني تصفية باقي الحصة كاملاً بلا كسر تقريب.
        var paidNet = await connection.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0) FROM payroll_payments
            WHERE payroll_run_id = @runId AND employee_id = @employeeId
            """, new { runId, employeeId = payment.EmployeeId }, tx, cancellationToken: ct));
        decimal settle;
        if (paidNet + 0.005m >= result.Net)
            settle = remainder;
        else
            settle = Math.Min(remainder, Math.Round(total * paymentAmount / result.Net, 2,
                MidpointRounding.AwayFromZero));
        if (settle <= 0) return null;
        return new EmployerSettlement(settle, employerPayable, payment.TreasuryId);
    }
}
