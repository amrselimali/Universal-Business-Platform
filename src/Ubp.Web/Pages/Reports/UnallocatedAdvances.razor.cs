using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Reports;

/// <summary>
/// حصر «الدفعات المقدمة غير المخصصة» — 0362: سطر لكل سند إيداع
/// بفلاتر فرع وعميلة وفترة وحالة وإجماليات، وكشف حركات العميلة
/// والفرع أسفل الجدول. بصلاحية مركز التقارير الحالية.
/// </summary>
public partial class UnallocatedAdvances
{
    private IReadOnlyList<UnallocatedAdvanceReportRow> _rows =
        Array.Empty<UnallocatedAdvanceReportRow>();
    private IReadOnlyList<UnallocatedAdvanceMovementRow> _movements =
        Array.Empty<UnallocatedAdvanceMovementRow>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<Guid> _branchIds = Array.Empty<Guid>();
    private UnallocatedAdvanceReportRow? _selected;
    private DateTime? _from = new(DateTime.Today.Year, 1, 1);
    private DateTime? _to = DateTime.Today;
    private string _customerSearch = string.Empty;
    private string _status = string.Empty;
    private bool _busy;

    protected override string ScreenCode => ScreenCodes.ReportsCenter;

    protected override async Task OnLoadAsync()
    {
        _branches = await Branches.OptionsAsync(Actor!);
        await LoadAsync();
    }

    private async Task LoadAsync() => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            _rows = await ReportsSvc.ListAsync(Actor!,
                new UnallocatedAdvanceReportFilter(
                    DateOnly.FromDateTime(_from ?? new DateTime(DateTime.Today.Year, 1, 1)),
                    DateOnly.FromDateTime(_to ?? DateTime.Today),
                    _branchIds, _customerSearch, _status));
            _selected = null;
            _movements = Array.Empty<UnallocatedAdvanceMovementRow>();
        }
        catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        finally { _busy = false; }
    });

    private async Task OnBranchScope(IReadOnlyList<Guid> branchIds)
    {
        _branchIds = branchIds;
        await LoadAsync();
    }

    private async Task OnStatusChanged(string status)
    {
        _status = status;
        await LoadAsync();
    }

    private async Task ShowMovementsAsync(UnallocatedAdvanceReportRow row) =>
        await RunAsync(async () =>
        {
            try
            {
                _selected = row;
                _movements = await ReportsSvc.MovementsAsync(Actor!,
                    row.BranchId, row.CustomerId);
            }
            catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
        });

    private string StatusLabel(string status) => status switch
    {
        "draft" => T.T("accounting.status_draft"),
        "posted" => T.T("accounting.status_posted"),
        _ => T.T("accounting.reversed")
    };

    private string MovementLabel(string type) => type switch
    {
        "deposit" => T.T("report.unallocated_deposit"),
        "allocation" => T.T("report.unallocated_allocation"),
        "refund" => T.T("report.unallocated_refund"),
        _ => T.T("report.unallocated_reversal")
    };

    private string MovementStatusLabel(string status) =>
        status == "active"
            ? T.T("report.unallocated_active")
            : T.T("report.unallocated_reversed");

    private static string ServiceLabel(UnallocatedAdvanceMovementRow movement) =>
        movement.ServiceName is { Length: > 0 } service
            ? movement.BookingNo is { Length: > 0 } booking
                ? $"{service} ({booking})" : service
            : movement.BookingNo ?? movement.DocumentNo ?? "—";
}
