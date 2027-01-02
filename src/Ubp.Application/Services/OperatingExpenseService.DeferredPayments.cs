using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// سداد المصروفات الآجلة (0340): زر في شاشة مصروفات تشغيلية بتعريف في
/// الإعدادات كسائر الأزرار الحالية. غير المعلّمة خلاياه تعمل بقيم
/// التعريف لمن بلا صلاحية إظهار الافتراضيات، والمطفي مرفوض بطلب مباشر.
/// </summary>
public sealed partial class OperatingExpenseService
{
    /// <summary>قائمة غير المسددة من الفروع المختارة في فلتر الشاشة فقط
    /// (افتراضياً كل المصرح بها)، ولا يقبل فرعاً غير مصرح — 0342.</summary>
    public async Task<IReadOnlyList<DeferredExpenseOption>> ListDeferredAsync(
        ActorContext actor, string? search, int limit = 50,
        CancellationToken ct = default,
        IReadOnlyCollection<Guid>? selectedBranchIds = null)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        Guid[] branchIds;
        if (selectedBranchIds is null)
        {
            branchIds = actor.IsSuperAdmin
                ? Array.Empty<Guid>()
                : actor.AllowedBranchIds.Distinct().ToArray();
        }
        else
        {
            branchIds = actor.IsSuperAdmin
                ? selectedBranchIds.Distinct().ToArray()
                : selectedBranchIds.Intersect(actor.AllowedBranchIds)
                    .Distinct().ToArray();
            if (branchIds.Length == 0)
                return Array.Empty<DeferredExpenseOption>();
        }
        try { return await _expenses.ListDeferredAsync(branchIds, search, limit, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }

    public async Task<DeferredExpenseOption> GetDeferredAsync(ActorContext actor,
        Guid id, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        var option = await _expenses.GetDeferredAsync(id, ct)
                     ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, option.BranchId);
        return option;
    }

    public async Task<OperatingExpensePayment> PayDeferredAsync(ActorContext actor,
        OperatingExpensePaymentInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.Create, ct: ct);
        if (input.MissedShiftId is not null)
        {
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Approve, ct: ct);
            if (string.IsNullOrWhiteSpace(input.MissedReason))
                throw new ValidationAppException("validation.missed_reason_required");
        }
        if (_builtin is not null && input.MissedShiftId is null)
        {
            await _builtin.EnsureShownAsync(actor,
                BuiltinExpenseButtons.DeferredPayment, ct);
            var b = _builtin;
            var key = BuiltinExpenseButtons.DeferredPayment;
            // خلية اختيار غير معلّمة: المصروف الافتراضي من التعريف يفرضه
            // السيرفر قبل قراءة المصروف، فلا يحتاج المستخدم اختياره.
            input.ExpenseId = await b.ResolveGuidAsync(actor, key, "expense",
                input.ExpenseId, ct) ?? input.ExpenseId;
        }
        var option = await _expenses.GetDeferredAsync(input.ExpenseId, ct)
                     ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, option.BranchId);

        if (_builtin is not null && input.MissedShiftId is null)
        {
            var b = _builtin;
            var key = BuiltinExpenseButtons.DeferredPayment;
            // مبلغ غير معلّم: بقيمة افتراضية مضبوطة يعمل بها، وبلا قيمة
            // يعني المستحق كله كما في سطر السداد.
            var (amountHidden, amountDefault) =
                await b.HiddenDefaultAsync(actor, key, "amount", ct);
            input.Amount = amountHidden
                ? decimal.TryParse(amountDefault,
                      System.Globalization.NumberStyles.Any,
                      System.Globalization.CultureInfo.InvariantCulture, out var fixedAmount)
                    ? fixedAmount : option.DueAmount
                : input.Amount;
            input.TreasuryId = await b.ResolveGuidAsync(actor, key, "treasury",
                input.TreasuryId, ct) ?? input.TreasuryId;
            input.DocDate = await b.ResolveDateAsync(actor, key, "date",
                input.DocDate, ct);
            input.Notes = await b.ResolveTextAsync(actor, key, "notes",
                input.Notes, ct);
        }

        OperatingExpensePayment payment;
        try { payment = await _expenses.PayDeferredAsync(input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "operating_expense_payments",
            payment.Id.ToString(), "INSERT", null,
            input.MissedShiftId is null ? payment
                : new { payment, missedShiftId = input.MissedShiftId,
                        missedReason = input.MissedReason!.Trim() }, ct);
        if (input.MissedShiftId is { } missedShiftId && _treasury is not null)
            await _treasury.RefreshReviewEditSnapshotAsync(missedShiftId,
                $"إضافة عملية فائتة: {input.MissedReason!.Trim()}", actor.UserId, ct);
        return payment;
    }
}
