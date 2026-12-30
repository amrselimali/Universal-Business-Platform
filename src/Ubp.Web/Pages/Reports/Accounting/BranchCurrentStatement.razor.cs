using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Reports.Accounting;

/// <summary>
/// كشف حساب الجاري بين فرعين: اختيار الفرع والفرع المقابل والفترة،
/// فيظهر رصيد أول المدة وحركات التحويل بمستندها والعميلة ومدين ودائن
/// ورصيد جارٍ وإجمالي له وعليه من منظور الفرع المختار.
/// </summary>
public partial class BranchCurrentStatement
{
    [Inject] private AccountingReportService Reports { get; set; } = default!;
    [Inject] private BranchService BranchService { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private BranchCurrentStatementReport? _report;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid? _branchId;
    private Guid? _counterBranchId;
    private DateTime? _from = new(DateTime.Today.Year, 1, 1);
    private DateTime? _to = DateTime.Today;
    private bool _busy;

    protected override string ScreenCode =>
        ScreenCodes.BranchCurrentStatementReport;

    protected override async Task OnLoadAsync()
    {
        _branches = await BranchService.EntitledOptionsAsync(Actor!);
        _branchId = Actor!.CurrentBranchId is { } current &&
                    _branches.Any(b => b.Id == current)
            ? current
            : _branches.FirstOrDefault()?.Id;
        _counterBranchId = _branches.FirstOrDefault(b => b.Id != _branchId)?.Id;
    }

    private async Task SearchAsync() => await RunAsync(async () =>
    {
        if (_branchId is null || _counterBranchId is null ||
            _branchId == _counterBranchId) return;
        _busy = true;
        try
        {
            _report = await Reports.BranchCurrentStatementAsync(Actor!,
                _branchId.Value, _counterBranchId.Value,
                _from ?? new DateTime(DateTime.Today.Year, 1, 1),
                _to ?? DateTime.Today);
        }
        finally { _busy = false; }
    });

    private async Task PrintAsync() => await JS.InvokeVoidAsync("print");
}
