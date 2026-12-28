using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Web.Components.Shared;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Expenses;

public partial class OperatingExpenses
{
    [Inject] private BranchService BranchApi { get; set; } = default!;
    [Inject] private PurchaseReturnService PurchaseReturns { get; set; } = default!;

    private MudTable<DisplayRow>? _table;
    private IReadOnlyList<(Guid Id, string Name)> _rowCustomButtons =
        Array.Empty<(Guid, string)>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid? _branchId;
    /// <summary>فروع فلتر الجدول: اختيار متعدد من المصرح بها، افتراضياً كلها.</summary>
    private HashSet<Guid> _filterBranchIds = new();
    private DateTime? _from;
    private DateTime? _to;
    private string? _typeFilter;
    private decimal? _dueMin;
    private decimal? _dueMax;
    private string? _notesSearch;
    private bool _busy;

    protected override string ScreenCode => ScreenCodes.OperatingExpenses;

    protected override async Task OnLoadAsync()
    {
        _branches = await BranchApi.OptionsAsync(Actor!);
        _branchId = ChooseBranchId(_branches, Actor!.CurrentBranchId);
        _filterBranchIds = DefaultFilterBranchIds(_branches);
        await LoadScreenSettingsAsync();
        await LoadCustomButtonsAsync();
        await LoadRowsAsync();
    }

    /// <summary>فرع الشاشة من فروع المستخدم المصرح بها فقط: فرعه الحالي إن
    /// كان منها وإلا أول فرع مصرح، فلا ينهار التحميل لغير المدير الذي فرعه
    /// الحالي خارج نطاقه.</summary>
    public static Guid? ChooseBranchId(IReadOnlyList<Branch> branches,
        Guid? currentBranchId) =>
        branches.Any(b => b.Id == currentBranchId)
            ? currentBranchId : branches.FirstOrDefault()?.Id;

    /// <summary>افتراضي فلتر الفروع: كل الفروع المصرح بها محددة (0342).</summary>
    public static HashSet<Guid> DefaultFilterBranchIds(
        IReadOnlyList<Branch> authorized) =>
        authorized.Select(b => b.Id).ToHashSet();

    /// <summary>المحدد من فلتر الفروع مقصوراً على المصرح بها وبترتيبها،
    /// فلا يصل فرع غير مصرح إلى الخدمة التي ترفضه بدورها.</summary>
    public static IReadOnlyList<Guid> SelectedFilterBranches(
        IEnumerable<Guid> selected, IReadOnlyList<Branch> authorized)
    {
        var chosen = selected.ToHashSet();
        return authorized.Where(b => chosen.Contains(b.Id))
            .Select(b => b.Id).ToList();
    }

    /// <summary>صفحة الجدول من الخادم (0347) بنفس المجموعة والفلاتر
    /// والترتيب؛ لا تصل الشاشة إلا صفوف الصفحة المعروضة.</summary>
    private async Task<TableData<DisplayRow>> LoadServerData(
        TableState state, CancellationToken ct)
    {
        var result = await Expenses.ListPageAsync(Actor!,
            SelectedFilterBranches(_filterBranchIds, _branches), _from, _to,
            _typeFilter, _dueMin, _dueMax, _notesSearch,
            state.Page + 1, state.PageSize, ct);
        return new TableData<DisplayRow>
        {
            Items = result.Items
                .Select(r => new DisplayRow(r.Expense, r.Return)).ToList(),
            TotalItems = result.Total
        };
    }

    private async Task LoadRowsAsync()
    {
        _rowCustomButtons = await Expenses.ListRowCustomButtonsAsync(Actor!,
            SelectedFilterBranches(_filterBranchIds, _branches), _from, _to);
        if (_table is not null) await _table.ReloadServerData();
    }

    private async Task ReloadAsync() => await RunAsync(LoadRowsAsync);

    private async Task ReloadTableAsync()
    {
        if (_table is not null) await _table.ReloadServerData();
    }

    /// <summary>صف عرض واحد للمصروف أو مرتجع المشتريات في جدول الشاشة الموحّد.</summary>
    public sealed record DisplayRow(OperatingExpense? Expense, PurchaseReturn? Return)
    {
        public bool IsReturn => Return is not null;
        public Guid Id => Expense?.Id ?? Return!.Id;
        public string? DocNo => Expense?.DocNo ?? Return!.DocNo;
        public DateTime DocDate => Expense?.DocDate ?? Return!.DocDate;
        public string SupplierName => Expense?.SupplierName ?? Return!.SupplierName;
        public decimal TotalAmount => Expense?.TotalAmount ?? Return!.TotalAmount;
        public bool IsDraft => Expense?.IsDraft ?? Return!.IsDraft;
        public Guid? JournalEntryId => Expense?.JournalEntryId ?? Return!.JournalEntryId;
        public DateTimeOffset CreatedAt => Expense?.CreatedAt ?? Return!.CreatedAt;
        /// <summary>نوع الصف للفلتر: مصروف أو مرتجع أو زر مخصص باسمه.</summary>
        public string TypeKey => IsReturn ? BuiltinExpenseButtons.PurchaseReturn
            : Expense!.EmployeeAdvanceId is not null
                ? BuiltinExpenseButtons.EmployeeDeduction
            : Expense.CustomButtonId is { } id ? $"custom:{id}"
            : BuiltinExpenseButtons.Expense;

        /// <summary>مطابقة نوع فلتر من أزرار الصفحة (0342): سداد مصروف آجل
        /// مستنداته المصروفات الآجلة التي سُدد منها شيء، وأزرار التسليم
        /// والسلفة وتحويل الصنف مستنداتها ليست في هذا الجدول فلا صفوف لها.</summary>
        public bool MatchesType(string? type) => type switch
        {
            null or "" => true,
            BuiltinExpenseButtons.DeferredPayment =>
                Expense is { PaidAmount: > 0 },
            BuiltinExpenseButtons.CashHandover
                or BuiltinExpenseButtons.EmployeeAdvance
                or BuiltinExpenseButtons.ItemTransfer
                or BuiltinExpenseButtons.TreasuryTransfer => false,
            _ => TypeKey == type
        };
        /// <summary>المسدد: مرتجع أو مصروف بخزينة (نقدي أو وسيط) مسدد
        /// بقيمته مسودةً كان أو مرحّلاً، والآجل مسدده سداداته اللاحقة فقط
        /// فمستحقه الباقي — 0342.</summary>
        public decimal PaidAmount => IsReturn || Expense!.IsPaid
            ? TotalAmount : Expense.PaidAmount;
        public decimal DueAmount => Math.Max(0, TotalAmount - PaidAmount);
        /// <summary>عمود الملاحظات: البيان ثم الملاحظات جنب بعض،
        /// بلا تكرار إن تطابقا أو فرغ أحدهما.</summary>
        public string? Notes
        {
            get
            {
                var description = Expense?.Description
                    ?? (Expense is { Lines.Count: > 0 }
                        ? string.Join(" — ", Expense.Lines
                            .Select(l => l.Description)
                            .Where(d => !string.IsNullOrWhiteSpace(d)))
                        : null);
                var notes = Expense?.Notes ?? Return?.Notes;
                var parts = new[] { description, notes }
                    .Select(x => x?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return parts.Length == 0 ? null : string.Join(" — ", parts);
            }
        }
    }

    /// <summary>فلتر الجدول الديناميكي: النوع ونطاق القيمة المستحقة
    /// (حد أدنى/أقصى شاملان، وفارغ يعني بلا حد) — 0342.</summary>
    public static IReadOnlyList<DisplayRow> FilterRows(
        IEnumerable<DisplayRow> rows, string? type,
        decimal? dueMin = null, decimal? dueMax = null,
        string? notesSearch = null) =>
        rows.Where(r => r.MatchesType(type)
                        && (dueMin is null || r.DueAmount >= dueMin.Value)
                        && (dueMax is null || r.DueAmount <= dueMax.Value)
                        && (string.IsNullOrWhiteSpace(notesSearch)
                            || (r.Notes?.Contains(notesSearch.Trim(),
                                StringComparison.OrdinalIgnoreCase) ?? false)))
            .ToList();


    /// <summary>مفاتيح أنواع الفلتر من أزرار الصفحة نفسها (0342): كل زر
    /// حالي ظاهر في الشاشة وكل زر مخصص نشط، بترتيب ظهورها في الصفحة،
    /// فأي زر يضاف جديداً يظهر في الفلتر تلقائياً دون تعديل كود.
    /// التسمية: اسم الزر المخصص، وللحالي اسمه المخصص إن وُجد وإلا null
    /// ليترجم في الشاشة.</summary>
    public static IReadOnlyList<(string Key, string? Label)> TypeOptionEntries(
        IReadOnlyList<BuiltinButtonDefinition> builtinDefs,
        IReadOnlyList<ExpenseButtonDefinition> customButtons)
    {
        BuiltinButtonDefinition? DefOf(string key) =>
            builtinDefs.FirstOrDefault(d => d.ButtonKey == key);
        var entries = BuiltinExpenseButtons.Keys
            .Select((key, i) => (Key: key, Label: DefOf(key)?.CustomName,
                Show: DefOf(key)?.ShowInScreen ?? true,
                Sort: DefOf(key)?.SortOrder
                      ?? BuiltinExpenseButtons.DefaultSortOrder(key),
                Sequence: i))
            .Where(e => e.Show)
            .Select(e => (e.Key, e.Label, e.Sort, e.Sequence))
            .Concat(customButtons.Select((b, i) =>
                (Key: $"custom:{b.Id}", Label: (string?)b.Name,
                 Sort: b.SortOrder, Sequence: 100 + i)));
        return entries.OrderBy(e => e.Sort).ThenBy(e => e.Sequence)
            .Select(e => (e.Key, e.Label)).ToList();
    }

    /// <summary>أنواع الفلتر بتسمياتها: أزرار الصفحة كلها، ثم نوع صف
    /// لزر مخصص لم يعد نشطاً حتى لا يختفي مستنده من الفلتر.</summary>
    private IReadOnlyList<(string Key, string Label)> TypeOptions()
    {
        var options = TypeOptionEntries(_builtinDefs, _customButtons)
            .Select(e => (e.Key, Label: string.IsNullOrWhiteSpace(e.Label)
                ? ButtonTitle(e.Key) : e.Label!))
            .ToList();
        foreach (var button in _rowCustomButtons.Where(b =>
                     options.All(o => o.Key != $"custom:{b.Id}")))
            options.Add(($"custom:{button.Id}", button.Name));
        return options;
    }

    public static IReadOnlyList<DisplayRow> MergeRows(
        IEnumerable<OperatingExpense> expenses, IEnumerable<PurchaseReturn> returns) =>
        expenses.Select(e => new DisplayRow(e, null))
            .Concat(returns.Select(r => new DisplayRow(null, r)))
            .OrderByDescending(r => r.DocDate)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();

    private async Task OnFilterBranchesChanged(IEnumerable<Guid> branchIds)
    {
        _filterBranchIds = branchIds.ToHashSet();
        await ReloadAsync();
        // قائمة سداد الآجل على الفروع المختارة فقط وتتحدث ديناميكياً.
        if (_inlineKind == InlineKind.Deferred)
        {
            await LoadDeferredOptionsAsync();
            if (_dpExpense is not null
                && _dpOptions.All(o => o.Id != _dpExpense.Id))
                await OnDeferredChanged(null);
        }
    }

    private string BranchName(Guid id) =>
        _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    private string BranchLabel(Guid? id) =>
        id is null ? "—" : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    private async Task OnTypeChanged(string? type)
    {
        _typeFilter = type;
        await ReloadTableAsync();
    }

    private async Task OnDueMinChanged(decimal? dueMin)
    {
        _dueMin = dueMin;
        await ReloadTableAsync();
    }

    private async Task OnDueMaxChanged(decimal? dueMax)
    {
        _dueMax = dueMax;
        await ReloadTableAsync();
    }

    private async Task OnNotesSearchChanged(string? notesSearch)
    {
        _notesSearch = notesSearch;
        await ReloadTableAsync();
    }

    private async Task OnFromChanged(DateTime? from)
    {
        _from = from;
        await ReloadAsync();
    }

    private async Task OnToChanged(DateTime? to)
    {
        _to = to;
        await ReloadAsync();
    }

    private async Task PostAsync(OperatingExpense expense) => await RunAsync(async () =>
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await Expenses.PostAsync(Actor!, expense.Id);
            await ReloadAsync();
            ShowSuccess("expenses.posted");
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    });

    /// <summary>توزيع مصروف مرحّل مدفوع على فروع أخرى — صلاحية مستقلة (0371).</summary>
    private async Task DistributeAsync(OperatingExpense expense)
    {
        var dialog = await Dialogs.ShowAsync<BranchDistributionDialog>(
            T.T("branch_distribution.title"),
            new DialogParameters
            {
                ["SourceType"] = BranchDistributionSources.Expense,
                ["SourceId"] = expense.Id
            }, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if (!(await dialog.Result).Canceled) await ReloadAsync();
    }

    private async Task DeleteAsync(OperatingExpense expense) => await RunAsync(async () =>
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var confirmed = await Dialogs.ShowMessageBoxAsync(T.T("common.confirm_delete"),
                $"{expense.DocNo ?? expense.DocDate.ToString("yyyy-MM-dd")} — {expense.TotalAmount:N2}",
                yesText: T.T("common.delete"), cancelText: T.T("common.cancel"));
            if (confirmed != true) return;

            await Expenses.DeleteAsync(Actor!, expense.Id);
            await ReloadAsync();
            ShowSuccess("common.deleted");
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    });

    /// <summary>
    /// فتح حوار تعديل المصروف للمسودة فقط
    /// </summary>
    /// <param name="expenseId">معرف المصروف</param>
    private async Task EditAsync(Guid expenseId) => await RunAsync(async () =>
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var expense = await Expenses.GetAsync(Actor!, expenseId);

            // TODO: هنا يمكنك إضافة فحص إن كان الشفت مفتوح من عدمه باستخدام ShiftService
            // مثال: var isShiftOpen = await _shiftService.IsShiftOpenAsync(expense.BranchId);

            var dialog = await Dialogs.ShowAsync<OperatingExpenseDialog>("تعديل مصروف تشغيلي",
                new DialogParameters { ["BranchId"] = expense.BranchId, ["ExpenseId"] = expenseId },
                new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true });

            if ((await dialog.Result) is { Canceled: false })
            {
                await ReloadAsync();
                ShowSuccess("expenses.saved");
            }
        }
        finally
        {
            _busy = false;
            await InvokeAsync(StateHasChanged);
        }
    });
}