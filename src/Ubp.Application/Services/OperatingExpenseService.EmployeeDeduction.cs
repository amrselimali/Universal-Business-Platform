using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// زر «يخصم من موظف» (0368): مصروف علاجي خارجي مربوط بسلفة بنفس المبلغ
/// على الموظف مصدرها حساب المصروف نفسه، فتظهر في السلف والقروض وتخصم
/// من مرتبه، ويظهر المصروف في مصروفات الشفت مرة واحدة بسطره (السلفة
/// بلا خزينة فلا سطر ثانٍ لها في الشفت). بخزينة مختارة يُصرف منها
/// فوراً وقت التسجيل كباقي المصروفات المسددة: حارس النقدية يرفض ما فوق
/// متاحها ومسودته تحجز وترحيله دائن الخزينة، وبلا خزينة يبقى آجلاً على
/// المورد بلا أثر في أرصدة الخزائن. عند فشل إنشاء السلفة تُحذف مسودة
/// المصروف فلا يبقى مصروف بلا تحميل.
/// </summary>
public sealed partial class OperatingExpenseService
{
    public async Task<OperatingExpense> CreateEmployeeDeductionAsync(
        ActorContext actor, EmployeeDeductionExpenseInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.Create, ct: ct);
        if (_builtin is not null)
        {
            await _builtin.EnsureShownAsync(actor,
                BuiltinExpenseButtons.EmployeeDeduction, ct);
            // خلايا الزر غير المعلّمة في الإعدادات تعمل بقيمها الافتراضية
            // لمن بلا صلاحية إظهار الافتراضيات، كباقي الأزرار.
            var key = BuiltinExpenseButtons.EmployeeDeduction;
            input.BranchId = await _builtin.ResolveGuidAsync(actor, key,
                "branch", input.BranchId, ct) ?? input.BranchId;
            input.SupplierId = await _builtin.ResolveGuidAsync(actor, key,
                "supplier", input.SupplierId, ct) ?? input.SupplierId;
            input.EmployeeId = await _builtin.ResolveGuidAsync(actor, key,
                "employee", input.EmployeeId, ct) ?? input.EmployeeId;
            input.Amount = await _builtin.ResolveDecimalAsync(actor, key,
                "amount", input.Amount, ct);
            // الخزينة اختيارية: مخفية بلا افتراضي = آجل على المورد،
            // ومخفية بافتراضي = صرف منه، ولا يُقبل مرسَل مكانها.
            var (treasuryHidden, treasuryDefault) =
                await _builtin.HiddenDefaultAsync(actor, key, "treasury", ct);
            if (treasuryHidden)
                input.TreasuryId =
                    Guid.TryParse(treasuryDefault, out var treasuryId)
                        ? treasuryId : null;
        }
        BranchScope.Ensure(actor, input.BranchId);
        if (_advances is null)
            throw new ValidationAppException("validation.required_fields");
        // شرح المصروف إجباري، والحساب من ربط حسابات الترحيل في
        // الإعدادات (0369) لا اختيارًا حرًا في السطر.
        input.Notes = input.Notes?.Trim();
        if (input.SupplierId == Guid.Empty || input.EmployeeId == Guid.Empty
            || input.Amount <= 0 || string.IsNullOrWhiteSpace(input.Notes))
            throw new ValidationAppException("validation.required_fields");
        var defaults = _postingDefaults is null
            ? Array.Empty<PostingDefault>()
            : await _postingDefaults.ListDefaultsAsync(ct);
        input.AccountId = defaults.FirstOrDefault(d => string.Equals(
            d.SettingKey, PostingKeys.EmployeeDeductionExpense,
            StringComparison.OrdinalIgnoreCase))?.AccountId ?? Guid.Empty;
        if (input.AccountId == Guid.Empty)
            throw new ValidationAppException(
                "validation.employee_deduction_account_missing");

        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        var expenseInput = new OperatingExpenseInput
        {
            BranchId = input.BranchId,
            DocDate = DateTime.Today,
            SupplierId = input.SupplierId,
            TreasuryId = input.TreasuryId == Guid.Empty
                ? null : input.TreasuryId,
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
