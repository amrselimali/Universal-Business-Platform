using System.Globalization;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// فحص مستحقات الخصم لموظف غير محسوب في الدورة: قسط سلفة أو جلسة
/// موظف أو علاج أو جزاء مستحق، تنبيه لكل مستحق بالاسم والمبلغ وتاريخ
/// الاستحقاق والنوع في ملاحظات الدورة — بلا دخول في الحساب وبلا منع
/// اعتماد، حتى لا يمر مستحق بصمت لأن صاحبه خارج حساب الدورة.
/// </summary>
public sealed partial class PayrollRunCalculationService
{
    private async Task RecordDueDeductionsOfNotCalculatedAsync(PayrollRun run,
        IReadOnlyList<Employee> notCalculated, DateOnly cutoffDate,
        CancellationToken ct)
    {
        foreach (var employee in notCalculated)
        {
            var name = string.IsNullOrWhiteSpace(employee.NameAr)
                ? employee.Code : employee.NameAr;
            var advances = await _operations.ListDueAdvanceInstallmentsAsync(
                employee.Id, run.VariablesFrom, cutoffDate, run.Id, ct);
            foreach (var due in advances.Where(x => x.DueAmount > 0))
                await AddDueDeductionIssueAsync(run.Id, "قسط سلفة",
                    "Advance installment", name, due.DueAmount, due.DueDate, ct);

            var sessions = await _operations.ListDueEmployeeSessionsAsync(
                employee.Id, cutoffDate, run.Id, ct);
            foreach (var due in sessions.Where(x => x.DueAmount > 0))
                await AddDueDeductionIssueAsync(run.Id, "جلسة موظف",
                    "Employee session", name, due.DueAmount, due.SessionDate, ct);

            var penalties = await _operations.ListDuePenaltiesAsync(
                employee.Id, run.VariablesFrom, cutoffDate, run.Id, ct);
            foreach (var due in penalties.Where(x => x.DueAmount > 0))
            {
                var (typeAr, typeEn) = due.Kind switch
                {
                    EmployeePenaltyKinds.Treatment or EmployeeChargeTypes.Treatment
                        => ("علاج", "Treatment"),
                    EmployeeChargeTypes.EmployeeSessions
                        => ("جلسة موظف", "Employee session"),
                    _ => ("جزاء", "Penalty")
                };
                await AddDueDeductionIssueAsync(run.Id, typeAr, typeEn,
                    name, due.DueAmount, due.DueDate, ct);
            }
        }
    }

    private Task AddDueDeductionIssueAsync(Guid runId, string typeAr,
        string typeEn, string employeeName, decimal amount, DateOnly dueDate,
        CancellationToken ct)
    {
        var amountText = amount.ToString("N2", CultureInfo.InvariantCulture);
        var dateText = dueDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        return AddIssueAsync(runId, PayrollIssueSeverities.Warning,
            "PAYROLL_DUE_DEDUCTION_NOT_CALCULATED",
            $"{typeAr} مستحق لموظف غير محسوب في الدورة: {employeeName} — " +
            $"المبلغ {amountText} — تاريخ الاستحقاق {dateText} | " +
            $"{typeEn} due for an employee not calculated in this run: " +
            $"{employeeName} — amount {amountText} — due date {dateText}", ct);
    }
}
