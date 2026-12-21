using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Expenses;

public partial class OperatingExpenses
{
    [Inject] private BranchService BranchApi { get; set; } = default!;
    [Inject] private PurchaseReturnService PurchaseReturns { get; set; } = default!;

    private IReadOnlyList<DisplayRow> _allRows = Array.Empty<DisplayRow>();
    private IReadOnlyList<DisplayRow> _rows = Array.Empty<DisplayRow>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid? _branchId;
    private DateTime? _from;
    private DateTime? _to;
    private string? _typeFilter;
    private bool _busy;

    protected override string ScreenCode => ScreenCodes.OperatingExpenses;

    protected override async Task OnLoadAsync()
    {
        _branches = await BranchApi.OptionsAsync(Actor!);
        _branchId = ChooseBranchId(_branches, Actor!.CurrentBranchId);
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

    private async Task LoadRowsAsync()
    {
        var expenses = await Expenses.ListAsync(Actor!, _branchId, null, _from, _to, null);
        var returns = await PurchaseReturns.ListAsync(
            Actor!, _branchId, null, null, _from, _to);
        _allRows = MergeRows(expenses, returns);
        _rows = FilterRows(_allRows, _typeFilter);
    }

    private async Task ReloadAsync() => await RunAsync(LoadRowsAsync);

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
        public string TypeKey => IsReturn ? "purchase_return"
            : Expense!.CustomButtonId is { } id ? $"custom:{id}" : "expense";
        public decimal PaidAmount => IsReturn ? TotalAmount
            : Expense!.IsPaid && !Expense.IsDraft ? TotalAmount
            : Expense.PaidAmount;
        public decimal DueAmount => Math.Max(0, TotalAmount - PaidAmount);
        public string? Notes => Expense?.Notes ?? Return?.Notes
            ?? (Expense is { Lines.Count: > 0 }
                ? string.Join(" — ", Expense.Lines
                    .Select(l => l.Description)
                    .Where(d => !string.IsNullOrWhiteSpace(d)))
                : null);
    }

    public static IReadOnlyList<DisplayRow> FilterRows(
        IEnumerable<DisplayRow> rows, string? type) =>
        string.IsNullOrWhiteSpace(type) ? rows.ToList()
        : rows.Where(r => r.TypeKey == type).ToList();

    /// <summary>أنواع الفلتر: كل الأنواع الظاهرة في الجدول وأزراره المخصصة.</summary>
    private IReadOnlyList<(string Key, string Label)> TypeOptions()
    {
        var options = new List<(string, string)>
        {
            ("expense", T.T("expenses.type_expense")),
            ("purchase_return", T.T("expenses.type_purchase_return"))
        };
        options.AddRange(_customButtons.Select(b => ($"custom:{b.Id}", b.Name)));
        foreach (var row in _allRows.Where(r =>
                     r.TypeKey.StartsWith("custom:")
                     && options.All(o => o.Item1 != r.TypeKey)))
            options.Add((row.TypeKey, row.Expense!.CustomButtonName ?? row.TypeKey));
        return options;
    }

    public static IReadOnlyList<DisplayRow> MergeRows(
        IEnumerable<OperatingExpense> expenses, IEnumerable<PurchaseReturn> returns) =>
        expenses.Select(e => new DisplayRow(e, null))
            .Concat(returns.Select(r => new DisplayRow(null, r)))
            .OrderByDescending(r => r.DocDate)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();

    private async Task OnBranchChanged(Guid? branchId)
    {
        _branchId = branchId;
        CloseCustomButton();
        CloseInline();
        await ReloadAsync();
    }

    private string BranchLabel(Guid? id) =>
        id is null ? "—" : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    private void OnTypeChanged(string? type)
    {
        _typeFilter = type;
        _rows = FilterRows(_allRows, _typeFilter);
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