using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع دورات المرتبات — جزء الدفعات والنتائج. الصنف partial: كل جزء مسؤولية واحدة.</summary>
public sealed partial class PayrollRunRepository
{
    public async Task<IReadOnlyList<PayrollPayment>> ListPaymentsAsync(Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPayment>(new CommandDefinition("""
            SELECT p.id AS Id, p.payroll_run_id AS PayrollRunId, p.employee_id AS EmployeeId,
                p.payment_method_code AS PaymentMethodCode, p.amount AS Amount,
                p.currency_code AS CurrencyCode, p.status AS Status,
                p.external_reference AS ExternalReference, p.idempotency_key AS IdempotencyKey,
                p.treasury_id AS TreasuryId, p.journal_entry_id AS JournalEntryId,
                p.paid_at AS PaidAt, p.transfer_fee AS TransferFee,
                p.payment_plan_line_id AS PaymentPlanLineId,
                t.name_ar AS TreasuryName,
                m.name_ar AS MethodNameAr, m.name_en AS MethodNameEn
            FROM payroll_payments p
            LEFT JOIN employees e ON e.id = p.employee_id
            LEFT JOIN treasuries t ON t.id = p.treasury_id
            LEFT JOIN treasury_methods m
                ON m.treasury_id = p.treasury_id AND m.code = p.payment_method_code
            WHERE p.payroll_run_id = @payrollRunId
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code, p.paid_at NULLS LAST, p.id
            """, new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    // أعمدة تفاصيل البند للعرض: الاسم والطبيعة والكود اليدوي لترتيب
    // الأعمدة (0293) وهل يؤثر في الصافي (المعلوماتي) — بضم payroll_items.
    private const string ResultDetailSelect = """
        SELECT d.id AS Id, d.payroll_result_id AS PayrollResultId,
            d.item_code AS ItemCode, d.amount AS Amount,
            d.formula_reference AS FormulaReference,
            pi.name_ar AS ItemNameAr, pi.name_en AS ItemNameEn,
            pi.nature AS ItemNature, pi.manual_sort_code AS ItemManualSortCode,
            pi.affects_net_salary AS ItemAffectsNetSalary
        FROM payroll_result_details d
        LEFT JOIN payroll_items pi ON pi.code = d.item_code
        """;

    private const string ResultDetailOrder =
        " ORDER BY pi.manual_sort_code ASC NULLS LAST, " +
        "COALESCE(pi.name_ar, d.item_code), d.item_code";

    public async Task<IReadOnlyList<PayrollResultDetail>> ListResultDetailsAsync(Guid payrollResultId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollResultDetail>(new CommandDefinition(
            ResultDetailSelect + " WHERE d.payroll_result_id = @payrollResultId" + ResultDetailOrder,
            new { payrollResultId }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>تفاصيل بنود الدورة كلها — أعمدة جدول النتائج (0293).</summary>
    public async Task<IReadOnlyList<PayrollResultDetail>> ListRunResultDetailsAsync(
        Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollResultDetail>(new CommandDefinition(
            ResultDetailSelect +
            " JOIN payroll_results r ON r.id = d.payroll_result_id" +
            " WHERE r.payroll_run_id = @payrollRunId" + ResultDetailOrder,
            new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task SaveResultDetailsAsync(Guid payrollRunId, Guid employeeId,
        IReadOnlyCollection<PayrollResultDetail> details, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var resultId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM payroll_results WHERE payroll_run_id = @payrollRunId AND employee_id = @employeeId",
            new { payrollRunId, employeeId }, cancellationToken: ct));
        if (resultId is null) throw new InvalidOperationException("Payroll result was not found.");
        using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_result_details WHERE payroll_result_id = @resultId",
            new { resultId }, transaction, cancellationToken: ct));
        foreach (var detail in details)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_result_details (id, payroll_result_id, item_code, amount, formula_reference)
                VALUES (@Id, @PayrollResultId, @ItemCode, @Amount, @FormulaReference)
                """, new { detail.Id, PayrollResultId = resultId.Value, detail.ItemCode,
                    detail.Amount, detail.FormulaReference }, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PayrollResult>> ListResultsAsync(Guid payrollRunId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollResult>(new CommandDefinition("""
            SELECT r.id AS Id, r.payroll_run_id AS PayrollRunId, r.employee_id AS EmployeeId,
                r.currency_code AS CurrencyCode, r.gross_amount AS GrossAmount,
                r.deductions_amount AS DeductionsAmount, r.net_amount AS NetAmount,
                r.calculation_version AS CalculationVersion,
                e.code AS EmployeeCode, e.name_ar AS EmployeeName,
                e.manual_sort_code AS ManualSortCode
            FROM payroll_results r
            LEFT JOIN employees e ON e.id = r.employee_id
            WHERE r.payroll_run_id = @payrollRunId
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code
            """, new { payrollRunId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task UpsertResultAsync(PayrollResult result, CancellationToken ct = default)
    {
        if (result.GrossAmount < 0 || result.DeductionsAmount < 0)
            throw new ArgumentOutOfRangeException(nameof(result), "Payroll amounts cannot be negative.");
        // الصافي قد يكون سالباً: دورة تسوية استقطاعات فقط = استرداد من الموظف (net = gross - deductions).
        if (string.IsNullOrWhiteSpace(result.CurrencyCode) || string.IsNullOrWhiteSpace(result.CalculationVersion))
            throw new ArgumentException("Currency and calculation version are required.", nameof(result));

        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_results
                (id, payroll_run_id, employee_id, currency_code, gross_amount, deductions_amount, net_amount, calculation_version)
            VALUES (@Id, @PayrollRunId, @EmployeeId, @CurrencyCode, @GrossAmount, @DeductionsAmount, @NetAmount, @CalculationVersion)
            ON CONFLICT (payroll_run_id, employee_id) DO UPDATE SET
                currency_code = EXCLUDED.currency_code, gross_amount = EXCLUDED.gross_amount,
                deductions_amount = EXCLUDED.deductions_amount, net_amount = EXCLUDED.net_amount,
                calculation_version = EXCLUDED.calculation_version
            """, result, cancellationToken: ct));
    }

    public async Task DeleteResultAsync(Guid payrollRunId, Guid employeeId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_results WHERE payroll_run_id = @payrollRunId AND employee_id = @employeeId",
            new { payrollRunId, employeeId }, cancellationToken: ct));
    }

    public Task<Guid> AddPaymentAsync(PayrollPayment payment, CancellationToken ct = default) =>
        AddPaymentAsync(null, null, payment, ct);

    public async Task<Guid> AddPaymentAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        PayrollPayment payment, CancellationToken ct = default)
    {
        if (payment.Amount <= 0 || string.IsNullOrWhiteSpace(payment.IdempotencyKey))
            throw new ArgumentException("A positive payment amount and idempotency key are required.", nameof(payment));
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            // ON CONFLICT يعيد معرّف الصف الموجود — فيميّز المتصل الدفعة المكررة
            // (نفس مفتاح عدم التكرار) عن دفعة جديدة فلا ينشئ لها قيداً ثانياً.
            // دفعة التسوية النهائية (0246) بلا دورة: payroll_run_id = NULL وsettlement_id
            // ممتلئ؛ ودفعة الدورة بلا تسوية كالسابق.
            return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                INSERT INTO payroll_payments
                    (id, payroll_run_id, employee_id, payment_method_code, amount, currency_code,
                     status, external_reference, idempotency_key,
                     treasury_id, journal_entry_id, paid_at, settlement_id,
                     transfer_fee, payment_plan_line_id)
                VALUES (@Id, @RunId, @EmployeeId, @PaymentMethodCode, @Amount, @CurrencyCode,
                    @Status, @ExternalReference, @IdempotencyKey,
                    @TreasuryId, @JournalEntryId, @PaidAt, @SettlementId,
                    @TransferFee, @PaymentPlanLineId)
                ON CONFLICT (idempotency_key) DO UPDATE SET id = payroll_payments.id
                RETURNING id
                """, new
            {
                payment.Id,
                RunId = payment.SettlementId.HasValue ? (Guid?)null : payment.PayrollRunId,
                payment.EmployeeId, payment.PaymentMethodCode, payment.Amount,
                payment.CurrencyCode, payment.Status, payment.ExternalReference,
                payment.IdempotencyKey, payment.TreasuryId, payment.JournalEntryId,
                payment.PaidAt, payment.SettlementId,
                payment.TransferFee, payment.PaymentPlanLineId
            }, tx, cancellationToken: ct));
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }

    public async Task SetPaymentJournalAsync(NpgsqlConnection? connection, NpgsqlTransaction? tx,
        Guid paymentId, Guid journalEntryId, CancellationToken ct = default)
    {
        var ownsConnection = connection is null;
        connection ??= await _factory.OpenAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_payments SET journal_entry_id = @journalEntryId WHERE id = @paymentId
                """, new { paymentId, journalEntryId }, tx, cancellationToken: ct));
        }
        finally
        {
            if (ownsConnection) await connection.DisposeAsync();
        }
    }
}
