using Dapper;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء المخرجات من PayrollValidationRepository (0288): فئات نقدية وخطة سداد وملاحظات فحص.</summary>
public sealed partial class PayrollValidationRepository
{
    public async Task<IReadOnlyList<PayrollCashDenomination>> ListDenominationsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCashDenomination>(new CommandDefinition("""
            SELECT id AS Id, value AS Value, label_ar AS LabelAr, label_en AS LabelEn,
                   sort_order AS SortOrder, is_enabled AS IsEnabled
            FROM payroll_cash_denominations ORDER BY value DESC
            """, cancellationToken: ct))).ToList();
    }

    public async Task SaveDenominationAsync(PayrollCashDenomination denomination,
        Guid? userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (denomination.Id == Guid.Empty) denomination.Id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_cash_denominations
                (id, value, label_ar, label_en, sort_order, is_enabled, updated_by)
            VALUES (@Id, @Value, @LabelAr, @LabelEn, @SortOrder, @IsEnabled, @userId)
            ON CONFLICT (id) DO UPDATE SET value = EXCLUDED.value,
                label_ar = EXCLUDED.label_ar, label_en = EXCLUDED.label_en,
                sort_order = EXCLUDED.sort_order, is_enabled = EXCLUDED.is_enabled,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new
        {
            denomination.Id, denomination.Value, denomination.LabelAr,
            denomination.LabelEn, denomination.SortOrder, denomination.IsEnabled, userId
        }, cancellationToken: ct));
    }

    public async Task DeleteDenominationAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_cash_denominations WHERE id = @id",
            new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollPaymentPlanLine>> ListPlanLinesAsync(Guid runId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollPaymentPlanLine>(new CommandDefinition("""
            SELECT p.id AS Id, p.payroll_run_id AS PayrollRunId, p.employee_id AS EmployeeId,
                   e.code AS EmployeeCode, e.name_ar AS EmployeeNameAr,
                   p.method_code AS MethodCode, p.treasury_method_id AS TreasuryMethodId,
                   p.amount AS Amount,
                   p.transfer_fee AS TransferFee, p.account_reference AS AccountReference, p.notes AS Notes
            FROM payroll_payment_plan_lines p
            JOIN employees e ON e.id = p.employee_id
            WHERE p.payroll_run_id = @runId
            ORDER BY ubp_natural_sort_key(e.manual_sort_code) ASC NULLS LAST, e.code, p.created_at
            """, new { runId }, cancellationToken: ct))).ToList();
    }

    public async Task<Guid> SavePlanLineAsync(PayrollPaymentPlanLine line, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        if (line.Id == Guid.Empty) line.Id = Guid.CreateVersion7();
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_payment_plan_lines
                (id, payroll_run_id, employee_id, method_code, treasury_method_id, amount,
                 transfer_fee, account_reference, notes, created_by, updated_by)
            VALUES (@Id, @PayrollRunId, @EmployeeId, @MethodCode, @TreasuryMethodId, @Amount,
                    @TransferFee, @AccountReference, @Notes, @userId, @userId)
            ON CONFLICT (id) DO UPDATE SET employee_id = EXCLUDED.employee_id,
                method_code = EXCLUDED.method_code,
                treasury_method_id = EXCLUDED.treasury_method_id, amount = EXCLUDED.amount,
                transfer_fee = EXCLUDED.transfer_fee, account_reference = EXCLUDED.account_reference, notes = EXCLUDED.notes,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new
        {
            line.Id, line.PayrollRunId, line.EmployeeId, line.MethodCode, line.TreasuryMethodId,
            line.Amount, line.TransferFee, line.AccountReference, line.Notes, userId
        }, cancellationToken: ct));
        return line.Id;
    }

    public async Task DeletePlanLineAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_payment_plan_lines WHERE id = @id",
            new { id }, cancellationToken: ct));
    }

    /// <summary>
    /// إعادة توليد ملاحظات الفحص (VAL_*) للدورة: تُحذف غير المتجاوَزة
    /// وتُدرج النتائج الحالية، وما طابق نتيجة متجاوَزة موثقة (نفس الكود
    /// والرسالة) يبقى متجاوَزاً فلا يعود مانعاً بعد تجاوزه بسبب.
    /// </summary>
    public async Task ReplaceValidationIssuesAsync(Guid runId,
        IReadOnlyList<PayrollCheckFinding> findings, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var overridden = (await connection.QueryAsync<(string Code, string Message)>(
            new CommandDefinition("""
                SELECT code, message FROM payroll_run_issues
                WHERE payroll_run_id = @runId AND code LIKE 'VAL_%' AND is_overridden
                """, new { runId }, tx, cancellationToken: ct)))
            .Select(x => (x.Code, x.Message)).ToHashSet();
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM payroll_run_issues
            WHERE payroll_run_id = @runId AND code LIKE 'VAL_%' AND NOT is_overridden
            """, new { runId }, tx, cancellationToken: ct));
        foreach (var finding in findings)
        {
            var code = PayrollCheckCodes.IssueCode(finding.CheckCode);
            if (overridden.Contains((code, finding.Message))) continue;
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_run_issues
                    (id, payroll_run_id, severity, code, message, message_en, is_overridden)
                VALUES (@id, @runId, @severity, @code, @message, @messageEn, false)
                """, new
            {
                id = Guid.NewGuid(), runId, severity = finding.Severity,
                code, message = finding.Message, messageEn = finding.MessageEn
            }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }
}
