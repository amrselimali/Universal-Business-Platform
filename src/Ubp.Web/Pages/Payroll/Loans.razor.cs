using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Web.Pages.Expenses;

namespace Ubp.Web.Pages.Payroll;

public partial class Loans
{
    [Inject] private EmployeeAdvanceService AdvancesService { get; set; } = default!;
    [Inject] private BranchService Branching { get; set; } = default!;
    [Inject] private MasterDataService MasterData { get; set; } = default!;

    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
    private IReadOnlyList<EmployeeAdvanceRow> _rows = Array.Empty<EmployeeAdvanceRow>();
    private IReadOnlyList<EmployeeAdvancePosting> _postings = Array.Empty<EmployeeAdvancePosting>();
    private Guid? _branchId;
    private Guid? _employeeId;
    private DateTime? _from = new(DateTime.Today.Year, 1, 1);
    private DateTime? _to = DateTime.Today;
    private string _status = EmployeeAdvanceSettleStatuses.All;
    private bool _busy;
    private decimal _totalAmount;
    private decimal _totalPaid;
    private decimal _totalRemaining;

    protected override string ScreenCode => ScreenCodes.PayrollLoans;

    protected override async Task OnLoadAsync()
    {
        _branches = await Branching.OptionsAsync(Actor!);
        _branchId = Actor!.CurrentBranchId ?? _branches.FirstOrDefault()?.Id;
        _employees = await MasterData.EmployeeBranchOptionsAsync(Actor!, _branchId);
        await SearchAsync();
    }

    private async Task SearchAsync() => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            var filter = BuildFilter();
            _rows = await AdvancesService.ListDetailedAsync(Actor!, filter);
            _postings = await AdvancesService.ListLinkedPostingsAsync(Actor!, filter);
            _totalAmount = _rows.Sum(r => r.Amount);
            _totalPaid = _rows.Sum(r => r.PaidAmount);
            _totalRemaining = _rows.Sum(r => r.RemainingAmount);
        }
        finally { _busy = false; }
    });

    private EmployeeAdvanceFilter BuildFilter() => new()
    {
        BranchId = _branchId,
        EmployeeId = _employeeId,
        From = _from,
        To = _to,
        Status = _status,
        Limit = 500
    };

    private async Task AddAdvanceAsync()
    {
        if (_branchId is not { } branchId)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        var dialog = await Dialogs.ShowAsync<EmployeeAdvanceDialog>(T.T("payroll.loans.new_advance"),
            new DialogParameters { ["BranchId"] = branchId },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private async Task SettleAsync(EmployeeAdvanceRow row)
    {
        var dialog = await Dialogs.ShowAsync<AdvanceSettleDialog>(T.T("payroll.loans.settle"),
            new DialogParameters
            {
                ["BranchId"] = row.BranchId, ["Advance"] = row, ["Amount"] = row.RemainingAmount
            }, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private async Task SettlePostingAsync(EmployeeAdvancePosting posting)
    {
        var dialog = await Dialogs.ShowAsync<AdvanceSettleDialog>(T.T("payroll.loans.settle"),
            new DialogParameters
            {
                ["BranchId"] = posting.BranchId, ["Posting"] = posting,
                ["Amount"] = posting.Debit - posting.Credit - posting.SettledAmount
            }, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private async Task PlanAsync(EmployeeAdvanceRow row)
    {
        var dialog = await Dialogs.ShowAsync<AdvancePlanDialog>(T.T("payroll.loans.plan"),
            new DialogParameters { ["Advance"] = row },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private async Task MovementsAsync(EmployeeAdvanceRow row)
    {
        var dialog = await Dialogs.ShowAsync<AdvanceMovementsDialog>(T.T("payroll.loans.movements"),
            new DialogParameters { ["Advance"] = row },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private static Color StatusColor(string? status) => status switch
    {
        EmployeeAdvanceSettleStatuses.Settled => Color.Success,
        EmployeeAdvanceSettleStatuses.Partial => Color.Warning,
        _ => Color.Error
    };

    private static string StatusKey(string? status) => status switch
    {
        EmployeeAdvanceSettleStatuses.Settled => "payroll.loans.status_settled",
        EmployeeAdvanceSettleStatuses.Partial => "payroll.loans.status_partial",
        _ => "payroll.loans.status_open"
    };
}
