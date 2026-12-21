using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// صرف مصروف موظف (أجر جلسة وغيره — 0287) من شاشة السلف والجزاءات: نوع
/// الصرف يُعرَّف من شاشة العمولات بحسابه، والصرف قيد مصروف/خزينة فوري بلا
/// خصم من المرتب (ليس سلفة ولا جزاء). اخترنا شاشة السلف والجزاءات لأنها
/// شاشة حركات أموال الموظفين القائمة (سلف/جزاءات/عجز خزينة)، بينما
/// المصروفات التشغيلية مربوطة بمورد فلا تناسب صرفاً لموظف.
/// </summary>
public sealed class PayrollEmployeeExpenseService
{
    private readonly IPayrollCommissionRepository _repo;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext? _seniorContext;

    public PayrollEmployeeExpenseService(IPayrollCommissionRepository repo,
        PermissionService permissions, PayrollAuditWriter audit,
        SeniorVisibilityGuard? seniorGuard = null, IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _repo = repo; _permissions = permissions; _audit = audit;
        _seniorGuard = seniorGuard; _employees = employees; _seniorContext = seniorContext;
    }

    public async Task<PayrollEmployeeExpense> CreateAsync(ActorContext actor,
        PayrollEmployeeExpenseInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans,
            ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, input.EmployeeId, ct);
        // المبلغ إما مدخل مباشرة أو عدد جلسات × أجر الجلسة — كلاهما من الشاشة.
        if (input.Amount <= 0 && input.SessionsCount is > 0 && input.UnitAmount is > 0)
            input.Amount = decimal.Round(input.SessionsCount.Value * input.UnitAmount.Value, 2);
        if (input.EmployeeId == Guid.Empty || input.ExpenseTypeId == Guid.Empty
            || input.TreasuryId == Guid.Empty || input.Amount <= 0)
            throw new ValidationAppException("validation.required_fields");
        var expense = await _repo.CreateEmployeeExpenseAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_employee_expenses", expense.Id.ToString(),
            "CREATE", null, new
            {
                doc_no = expense.DocNo, employee_id = expense.EmployeeId,
                type_id = expense.ExpenseTypeId, amount = expense.Amount,
                session_fee = expense.IsSessionFee
            }, ct);
        return expense;
    }

    public async Task<IReadOnlyList<PayrollEmployeeExpense>> ListAsync(
        ActorContext actor, Guid? branchId, Guid? employeeId,
        DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans,
            ActionCodes.View, ct: ct);
        if (branchId is { } branch) BranchScope.Ensure(actor, branch);
        await PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);
        return await _repo.ListEmployeeExpensesAsync(branchId, employeeId, from, to,
            200, ct);
    }

    public Task<IReadOnlyList<PayrollEmployeeExpenseType>> ListTypesAsync(
        CancellationToken ct = default) => _repo.ListExpenseTypesAsync(true, ct);
}
