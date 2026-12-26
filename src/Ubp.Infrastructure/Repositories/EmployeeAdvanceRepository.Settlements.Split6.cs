using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — إلغاء تسوية «ضمن المرتب» قبل ترحيل الدورة.</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// إلغاء تسوية «ضمن المرتب» (يدوية أو استهلاك محرك) ما دامت دورة المرتبات
    /// غير مرحّلة: يُحذف صف التسوية وحده ويُعاد قسطه مفتوحًا بمبلغه، فيعود
    /// المتبقي على السلفة ويظهر زر «تسوية» لتسويتها نقدًا أو على حساب.
    /// قيد الصرف والشفت والخزينة لا تُمسّ — قيد التسوية نفسه لا يُنشأ إلا عند
    /// ترحيل الدورة، فإن وُجد قيد مرتبط رُفض الإلغاء. بعد التسوية على حساب
    /// يصير القسط مدفوعًا فلا تعيد إعادة حساب الدورة خصمه.
    /// </summary>
    public async Task<EmployeeAdvanceSettlement> CancelPayrollSettlementAsync(Guid settlementId,
        Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var row = await connection.QuerySingleOrDefaultAsync<(Guid Id, string? DocNo,
            Guid BranchId, Guid? EmployeeId, Guid? AdvanceId, Guid? SourceLineId,
            Guid? InstallmentId, DateTime SettleDate, decimal Amount, string Method,
            Guid? PayrollRunId, string? RunStatus, Guid? JournalEntryId)>(
            new CommandDefinition("""
                SELECT s.id AS Id, s.doc_no AS DocNo, s.branch_id AS BranchId,
                       s.employee_id AS EmployeeId, s.advance_id AS AdvanceId,
                       s.source_line_id AS SourceLineId, s.installment_id AS InstallmentId,
                       s.settle_date AS SettleDate, s.amount AS Amount, s.method AS Method,
                       s.payroll_run_id AS PayrollRunId, pr.status AS RunStatus,
                       s.journal_entry_id AS JournalEntryId
                FROM employee_advance_settlements s
                LEFT JOIN payroll_runs pr ON pr.id = s.payroll_run_id
                WHERE s.id = @settlementId
                FOR UPDATE OF s
                """, new { settlementId }, tx, cancellationToken: ct));
        if (row.Id == Guid.Empty)
            throw new ValidationAppException("validation.advance_settlement_not_found");
        if (row.Method != EmployeeAdvanceSettlementMethods.Payroll || row.PayrollRunId is null)
            throw new ValidationAppException("validation.payroll_settlement_only");
        if (row.RunStatus is "posted" or "partially_paid" or "paid" or "closed"
            || row.JournalEntryId is not null)
            throw new ValidationAppException("validation.payroll_run_posted");

        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_advance_settlements WHERE id = @settlementId",
            new { settlementId }, tx, cancellationToken: ct));
        await ApplyInstallmentPaymentAsync(connection, tx, row.InstallmentId, -row.Amount, ct);

        await tx.CommitAsync(ct);
        return new EmployeeAdvanceSettlement
        {
            Id = row.Id, DocNo = row.DocNo, BranchId = row.BranchId,
            EmployeeId = row.EmployeeId, AdvanceId = row.AdvanceId,
            SourceLineId = row.SourceLineId, SettleDate = row.SettleDate,
            Amount = row.Amount, Method = row.Method
        };
    }
}
