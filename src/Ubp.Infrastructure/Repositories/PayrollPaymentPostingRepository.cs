using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;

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

/// <summary>مدخلات قيد صرف مرتبات لموظف واحد — القيد يُبنى من الصفر؛
/// عمولة التحويل (0288) إن وُجدت سطر مدين إضافي على حساب مصروفها
/// ويُدائن حساب الخزينة بالمبلغ + العمولة (متوازن دائماً).</summary>
public sealed record PayrollPaymentEntryInput(
    Guid PaymentId,
    Guid BranchId,
    DateTime EntryDate,
    string Reference,
    string Description,
    Guid PayableAccountId,
    Guid CreditAccountId,
    decimal Amount,
    string TreasuryType,
    decimal TransferFee = 0,
    Guid? TransferFeeAccountId = null);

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

    /// <summary>
    /// طريقة الخزينة بمعرّفها (0314): يحلّ غموض الكود 'DEFAULT' المتكرر بين الخزائن —
    /// يُستخدم أولاً في الصرف، والكود يبقى للمسار القديم فقط.
    /// </summary>
    Task<PayrollPaymentMethod?> GetBranchMethodAsync(Guid branchId, Guid methodId,
        CancellationToken ct = default);

    /// <summary>الرصيد المتاح للخزينة — نفس معادلة المصروفات التشغيلية (الأستاذ + مسودات الشفت).</summary>
    Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId,
        CancellationToken ct = default);

    /// <summary>مانع: يرفض إن كان المتاح أقل من المطلوب (نفس رسالة المصروفات التشغيلية).</summary>
    Task EnsureTreasuryCoversAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid treasuryId, Guid branchId, decimal total,
        CancellationToken ct = default);

    /// <summary>
    /// ينشئ قيد صرف المرتبات: مدين <c>payroll_payable</c> / دائن حساب الخزينة أو المقاصة،
    /// دفتر <c>cash</c> للخزينة النقدية وإلا <c>bank</c>، <c>source_type='payroll_payment'</c>،
    /// و<c>source_id</c> هو معرّف الدفعة (فهرس المصدر الفريد يمنع قيداً ثانياً لنفس الدفعة).
    /// النقدي يمر ببوابة الشفت (مسودة حتى اعتماد المراجعة إن وُجد شفت مفتوح أو مغلق
    /// بانتظار المراجعة)، وغير النقدي يُرحَّل فوراً دائماً.
    /// قيد الصرف يسوّي الصافي فقط (قرار المستخدم 2026-12-06): حسابا
    /// <c>payroll_employer_payable</c> (2290) و<c>payroll_tax_payable</c> (2260)
    /// لا يدخلان القيد إطلاقاً — يُسوَّيان لاحقاً بسند صرف يدوي.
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

public sealed partial class PayrollPaymentPostingRepository : IPayrollPaymentPostingRepository, IPayrollDraftPaymentsQuery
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

    public async Task<PayrollPaymentMethod?> GetBranchMethodAsync(Guid branchId,
        Guid methodId, CancellationToken ct = default)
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
                WHERE m.id = @methodId AND m.is_active AND t.is_active
                  AND (t.is_company_wide OR t.branch_id = @branchId
                       OR EXISTS (SELECT 1 FROM treasury_branches tb
                                  WHERE tb.treasury_id = t.id AND tb.branch_id = @branchId))
                """, new { branchId, methodId }, cancellationToken: ct));
    }

    public Task<decimal> TreasuryAvailableBalanceAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId,
        CancellationToken ct = default) =>
        OperatingExpenseRepository.TreasuryAvailableBalanceAsync(connection, tx, treasuryId,
            branchId, null, ct);

    public async Task EnsureTreasuryCoversAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid treasuryId, Guid branchId, decimal total,
        CancellationToken ct = default)
    {
        if (tx is not null)
        {
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, tx,
                treasuryId, branchId, total, null, ct);
            return;
        }

        // بلا معاملة خارجية: معاملة قراءة قصيرة خاصة بهذا الفحص فقط.
        await using var ownTx = await connection.BeginTransactionAsync(ct);
        try
        {
            await OperatingExpenseRepository.EnsureTreasuryCoversAsync(connection, ownTx,
                treasuryId, branchId, total, null, ct);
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
}
