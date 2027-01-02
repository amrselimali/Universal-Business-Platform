using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// مصروفات تشغيلية (غير مرتبطة بدورة الحجز): مستند حر السطور — مدين أي حساب من الشجرة،
/// بنود مخزنية اختيارية، وسداد فوري من خزينة/طريقة دفع أو آجل على حساب المورد.
/// </summary>
public sealed partial class OperatingExpenseService
{
    private readonly IOperatingExpenseRepository _expenses;
    private readonly ISettingsService _settings;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly BuiltinExpenseButtonService? _builtin;
    private readonly EmployeeAdvanceService? _advances;
    private readonly IAccountingSettingsRepository? _postingDefaults;
    private readonly ITreasuryRepository? _treasury;

    public OperatingExpenseService(IOperatingExpenseRepository expenses, ISettingsService settings,
        PermissionService permissions, AuditService audit,
        BuiltinExpenseButtonService? builtin = null,
        EmployeeAdvanceService? advances = null,
        IAccountingSettingsRepository? postingDefaults = null,
        ITreasuryRepository? treasury = null)
    {
        _builtin = builtin;
        _advances = advances;
        _postingDefaults = postingDefaults;
        _treasury = treasury;
        _expenses = expenses;
        _settings = settings;
        _permissions = permissions;
        _audit = audit;
    }

    public async Task<IReadOnlyList<OperatingExpense>> ListAsync(ActorContext actor,
        Guid? branchId, Guid? supplierId, DateTime? from, DateTime? to, string? status,
        int limit = 200, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.View,
            ct: ct);
        if (branchId is { } id) BranchScope.Ensure(actor, id);

        // المدير العام يرى الكل، وغيره يرى فروعه فقط (القص في الخدمة لا في الواجهة).
        var branchIds = actor.IsSuperAdmin
            ? Array.Empty<Guid>()
            : actor.AllowedBranchIds.Distinct().ToArray();
        IReadOnlyList<OperatingExpense> rows;
        try
        {
            rows = await _expenses.ListAsync(branchId, branchIds, supplierId, from, to, status,
                limit, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        // عمودا الحالة والإجراءات بصلاحيتين مستقلتين (0342): من بلا صلاحية
        // العمود لا تصله بياناته. رابط القيد من بيانات الإجراءات فيُحجب
        // بلا صلاحيتها، والحالة تُحجب إن غابت صلاحيتاها معاً (صلاحية
        // الإجراءات وحدها تحتاج معرفة المسودة لعرض تعديل/ترحيل/حذف،
        // وعمود الحالة نفسه لا يُرسم بلا صلاحيته).
        var showStatus = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseStatusColumn, ct);
        var showActions = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseActionsColumn, ct);
        // صاحب صلاحية التوزيع يحتاج معرفة المسودة لإخفاء زر التوزيع عنها،
        // بلا كشف رابط القيد له (0371).
        var canDistribute = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.BranchDistribution, ct);
        foreach (var row in rows)
        {
            if (!showActions) row.JournalEntryId = null;
            if (!showStatus && !showActions && !canDistribute) row.Status = "";
        }
        return rows;
    }

    /// <summary>صفحة الجدول الموحّد من الخادم بنفس مجموعة الشاشة وفلاترها
    /// وتقنيع عمودي الحالة والإجراءات (0342/0347).</summary>
    public async Task<PagedResult<OperatingExpenseListRow>> ListPageAsync(
        ActorContext actor, IReadOnlyCollection<Guid> branchIds, DateTime? from,
        DateTime? to, string? type, decimal? dueMin, decimal? dueMax,
        string? notesSearch, int page, int pageSize, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        foreach (var branchId in branchIds) BranchScope.Ensure(actor, branchId);
        PagedResult<OperatingExpenseListRow> result;
        try
        {
            result = await _expenses.ListPageAsync(branchIds, from, to, type,
                dueMin, dueMax, notesSearch, page, pageSize, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        var showStatus = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseStatusColumn, ct);
        var showActions = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.ShowExpenseActionsColumn, ct);
        // صاحب صلاحية التوزيع يحتاج معرفة المسودة لإخفاء زر التوزيع عنها،
        // بلا كشف رابط القيد له (0371).
        var canDistribute = await _permissions.HasAsync(actor,
            ScreenCodes.OperatingExpenses, ActionCodes.BranchDistribution, ct);
        foreach (var row in result.Items)
        {
            if (row.Expense is { } expense)
            {
                if (!showActions) expense.JournalEntryId = null;
                if (!showStatus && !showActions && !canDistribute) expense.Status = "";
            }
            if (row.Return is { } purchaseReturn)
            {
                if (!showActions) purchaseReturn.JournalEntryId = null;
                if (!showStatus && !showActions) purchaseReturn.Status = "";
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<(Guid Id, string Name)>>
        ListRowCustomButtonsAsync(ActorContext actor,
            IReadOnlyCollection<Guid> branchIds, DateTime? from, DateTime? to,
            CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses,
            ActionCodes.View, ct: ct);
        foreach (var branchId in branchIds) BranchScope.Ensure(actor, branchId);
        return await _expenses.ListRowCustomButtonsAsync(branchIds, from, to, ct);
    }

    public async Task<OperatingExpense> GetAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.View,
            ct: ct);
        var expense = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, expense.BranchId);
        return expense;
    }

    public async Task<OperatingExpense> CreateAsync(ActorContext actor, OperatingExpenseInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (input.MissedShiftId is not null)
        {
            // عملية فائتة (0380): اعتماد المراجعة زائد إنشاء النوع، وسبب إلزامي.
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Approve, ct: ct);
            if (string.IsNullOrWhiteSpace(input.MissedReason))
                throw new ValidationAppException("validation.missed_reason_required");
        }
        // زر «مصروف» مطفي من الإعدادات: إنشاء مصروف عادي بطلب مباشر مرفوض
        // بلا صلاحية إعدادات. مصروف زر مخصص له تعريفه المستقل.
        if (input.CustomButtonId is null && input.MissedShiftId is null && _builtin is not null)
        {
            await _builtin.EnsureShownAsync(actor, BuiltinExpenseButtons.Expense, ct);
            await ApplyBuiltinExpenseCellsAsync(actor, input, ct);
        }

        var id = Guid.CreateVersion7();
        try { await _expenses.CreateAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var expense = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "operating_expenses", id.ToString(), "INSERT", null,
            input.MissedShiftId is null ? expense
                : new { expense, missedShiftId = input.MissedShiftId,
                        missedReason = input.MissedReason!.Trim() }, ct);
        if (input.MissedShiftId is { } missedShiftId && _treasury is not null)
            await _treasury.RefreshReviewEditSnapshotAsync(missedShiftId,
                $"إضافة عملية فائتة: {input.MissedReason!.Trim()}", actor.UserId, ct);
        return expense;
    }


    /// <summary>خلايا زر «مصروف» غير المعلّمة تعمل بقيم التعريف الافتراضية
    /// لمن بلا صلاحية إظهار الافتراضيات.</summary>
    private async Task ApplyBuiltinExpenseCellsAsync(ActorContext actor,
        OperatingExpenseInput input, CancellationToken ct)
    {
        var b = _builtin!;
        input.BranchId = await b.ResolveGuidAsync(actor, BuiltinExpenseButtons.Expense,
            "branch", input.BranchId, ct) ?? input.BranchId;
        input.DocDate = await b.ResolveDateAsync(actor, BuiltinExpenseButtons.Expense,
            "date", input.DocDate, ct);
        input.SupplierId = await b.ResolveGuidAsync(actor, BuiltinExpenseButtons.Expense,
            "supplier", input.SupplierId, ct) ?? input.SupplierId;
        var onCredit = await b.ResolveBoolAsync(actor, BuiltinExpenseButtons.Expense,
            "on_credit", input.TreasuryId is null, ct);
        input.TreasuryId = onCredit ? null
            : await b.ResolveGuidAsync(actor, BuiltinExpenseButtons.Expense,
                "treasury", input.TreasuryId, ct);
        foreach (var line in input.Lines)
        {
            line.Description = await b.ResolveTextAsync(actor,
                BuiltinExpenseButtons.Expense, "description", line.Description, ct);
            line.ItemId = await b.ResolveGuidAsync(actor, BuiltinExpenseButtons.Expense,
                "item", line.ItemId, ct);
            line.WarehouseId = await b.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.Expense, "warehouse", line.WarehouseId, ct);
            line.Quantity = await b.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.Expense, "quantity", line.Quantity, ct);
            line.UnitPrice = await b.ResolveDecimalAsync(actor,
                BuiltinExpenseButtons.Expense, "unit_price", line.UnitPrice, ct);
            line.CostCenterId = await b.ResolveGuidAsync(actor,
                BuiltinExpenseButtons.Expense, "cost_center", line.CostCenterId, ct);
        }
    }

    public async Task<OperatingExpense> UpdateAsync(ActorContext actor, Guid id,
        OperatingExpenseInput input, CancellationToken ct = default)
    {
        var existing = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Create,
            ct: ct);
        BranchScope.Ensure(actor, existing.BranchId);
        BranchScope.Ensure(actor, input.BranchId);

        if (!existing.IsDraft)
            throw new ValidationAppException("validation.expense_not_draft");
        if (existing.ShiftId is not null)
            throw new ValidationAppException("validation.missed_operation_locked");
        if (existing.EmployeeAdvanceId is not null)
            throw new ValidationAppException("validation.employee_deduction_linked");
        // مسودة سُدد منها آجلاً مقفولة عن التعديل: تغيير خزينة أو إجمالي
        // أو مورد أو فرع بعد سداد جزئي يولّد سداداً مزدوجاً عند ترحيلها.
        if (existing.PaidAmount > 0)
            throw new ValidationAppException("validation.deferred_draft_paid_locked");

        // مسودة زر مصروف مخصص تُعدَّل من حوار إضافة مصروف الذي لا يرسل
        // حساب الزر ولا الملاحظات: يبقيان كما هما، ولا يعود الحساب إلى
        // الافتراضي العام ولا تُمسح الملاحظات. ربط الزر والموظف لا يمسهما
        // التحديث أصلاً. مصروف عادي بلا زر كما هو.
        if (existing.CustomButtonId is not null)
        {
            input.CustomButtonId = existing.CustomButtonId;
            input.EmployeeId = existing.EmployeeId;
            input.Notes ??= existing.Notes;
            for (var i = 0; i < input.Lines.Count; i++)
            {
                var line = input.Lines[i];
                if (line.AccountId != Guid.Empty || line.ItemId is not null) continue;
                var stored = i < existing.Lines.Count
                    ? existing.Lines[i]
                    : existing.Lines.FirstOrDefault(l => l.ItemId is null);
                if (stored is not null) line.AccountId = stored.AccountId;
            }
        }

        try
        {
            await _expenses.UpdateAsync(id, input, actor.UserId, ct);
        }
        catch (PostgresException ex)
        {
            throw DbErrorMapper.Map(ex);
        }

        var updated = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "operating_expenses", id.ToString(), "UPDATE",
            existing, updated, ct);
        return updated;
    }

    /// <summary>ترحيل ذري: قيد المصروف على الشجرة + استلام البنود المخزنية + سند السداد إن وُجد.</summary>
    public async Task<OperatingExpense> PostAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        var existing = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Post,
            ct: ct);
        BranchScope.Ensure(actor, existing.BranchId);
        if (!existing.IsDraft)
            throw new ValidationAppException("validation.expense_not_draft");
        if (existing.ShiftId is not null)
            throw new ValidationAppException("validation.missed_operation_locked");

        var settings = await _settings.GetAsync(ct);
        try { await _expenses.PostAsync(id, actor.UserId, settings.AllowNegativeStock, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var posted = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "operating_expenses", id.ToString(), "UPDATE",
            new { status = existing.Status }, new { status = posted.Status, posted.DocNo }, ct);
        return posted;
    }

    public async Task<MutationOutcome> DeleteAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        var existing = await _expenses.GetAsync(id, ct) ?? throw new NotFoundAppException();
        await _permissions.RequireAsync(actor, ScreenCodes.OperatingExpenses, ActionCodes.Delete,
            ct: ct);
        BranchScope.Ensure(actor, existing.BranchId);
        if (!existing.IsDraft)
            throw new ValidationAppException("validation.expense_not_draft");
        if (existing.ShiftId is not null)
            throw new ValidationAppException("validation.missed_operation_locked");
        if (existing.EmployeeAdvanceId is not null)
            throw new ValidationAppException("validation.employee_deduction_linked");
        if (existing.PaidAmount > 0)
            throw new ValidationAppException("validation.deferred_draft_paid_locked");

        if (!await _expenses.DeleteAsync(id, ct)) throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "operating_expenses", id.ToString(), "DELETE", existing,
            null, ct);
        return new MutationOutcome(true, false, "common.deleted");
    }
}