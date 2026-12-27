using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// زر «يخصم من موظف» (0368): مصروف علاجي خارجي آجل على المورد بلا خزينة
/// — فلا أثر في أرصدة الخزائن — مربوط بسلفة بنفس المبلغ على الموظف
/// مصدرها حساب المصروف نفسه، فتظهر في السلف والقروض وتخصم من مرتبه،
/// ويظهر المصروف في مصروفات الشفت مرة واحدة بسطره (السلفة بلا خزينة فلا
/// سطر ثانٍ لها في الشفت). عند فشل إنشاء السلفة تُحذف مسودة المصروف
/// فلا يبقى مصروف بلا تحميل.
/// </summary>
public sealed partial class OperatingExpenseService
{
    public async Task<OperatingExpense> CreateEmployeeDeductionAsync(
        ActorContext actor, EmployeeDeductionExpenseInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.Create, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (_builtin is not null)
            await _builtin.EnsureShownAsync(actor,
                BuiltinExpenseButtons.EmployeeDeduction, ct);
        if (_advances is null)
            throw new ValidationAppException("validation.required_fields");
        if (input.SupplierId == Guid.Empty || input.EmployeeId == Guid.Empty
            || input.AccountId == Guid.Empty || input.Amount <= 0)
            throw new ValidationAppException("validation.required_fields");

        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        var expenseInput = new OperatingExpenseInput
        {
            BranchId = input.BranchId,
            DocDate = DateTime.Today,
            SupplierId = input.SupplierId,
            TreasuryId = null,
            EmployeeId = input.EmployeeId,
            Notes = input.Notes,
            Lines =
            {
                new OperatingExpenseLineInput
                {
                    AccountId = input.AccountId,
                    Description = input.Notes,
                    Quantity = 1,
                    UnitPrice = amount
                }
            }
        };
        var id = Guid.CreateVersion7();
        try { await _expenses.CreateAsync(id, expenseInput, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        try
        {
            var advance = await _advances.CreateForEmployeeDeductionAsync(actor,
                new EmployeeAdvanceInput
                {
                    BranchId = input.BranchId,
                    EmployeeId = input.EmployeeId,
                    CreditAccountId = input.AccountId,
                    Amount = amount,
                    Notes = input.Notes
                }, ct);
            await _expenses.LinkEmployeeAdvanceAsync(id, advance.Id, ct);
        }
        catch
        {
            await _expenses.DeleteAsync(id, ct);
            throw;
        }

        var expense = await _expenses.GetAsync(id, ct)
                      ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "operating_expenses", id.ToString(),
            "INSERT", null, expense, ct);
        return expense;
    }
}
