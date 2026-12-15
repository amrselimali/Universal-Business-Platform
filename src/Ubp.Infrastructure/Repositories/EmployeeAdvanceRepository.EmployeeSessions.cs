using Dapper;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

/// <summary>جزء من EmployeeAdvanceRepository — استهلاك جلسات الموظفين في الدورة (0301).</summary>
public sealed partial class EmployeeAdvanceRepository
{
    /// <summary>
    /// استهلاك جلسات الموظفين المخصومة فعلاً في الدورة: صف تسوية engine لكل
    /// جلسة (upsert بلا حذف) يُرحَّل مع الدورة فيُقفل مديونيتها على حسابها،
    /// ومغطّى بالمبلغ المخصوم فعلاً فلا استهلاك بلا خصم ولا خصم مزدوج.
    /// </summary>
    private async Task<int> ConsumeEmployeeSessionsAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, PayrollEngineConsumptionInput input, Guid? userId,
        decimal budget, CancellationToken ct)
    {
        var sessions = input.EmployeeSessions ?? Array.Empty<DueEmployeeSessionRow>();
        if (sessions.Count == 0 || budget <= 0) return 0;
        var account = input.SessionItemAccountId;
        if (account is null)
        {
            account = await ResolveLiveDeductionAccountAsync(connection, tx, ct);
            if (account is null)
                throw new ValidationAppException("validation.payroll_item_account_missing",
                    new Dictionary<string, string>
                    {
                        ["item"] = "EMPLOYEE_SESSION_DEDUCTION", ["module"] = "payroll"
                    });
            if (input.SessionItemId is { } itemId)
                await HealItemAccountAsync(connection, tx, itemId, account.Value, ct);
        }
        var touched = 0;
        foreach (var session in sessions)
        {
            var take = Math.Min(session.DueAmount, budget);
            if (take <= 0) continue;
            budget -= take;
            touched += await UpsertEngineConsumptionAsync(connection, tx, input, userId,
                advanceId: null, sourceLineId: null,
                installmentId: null, amount: take,
                branchId: session.BranchId, creditAccountId: session.DebitAccountId,
                payrollItemId: input.SessionItemId, offsetAccountId: account.Value,
                ct, employeeSessionId: session.SessionId);
        }
        return touched;
    }
}
