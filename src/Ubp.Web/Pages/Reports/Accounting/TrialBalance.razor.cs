using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Reports.Accounting;

public partial class TrialBalance
{
    [Inject] private AccountingReportService Reports { get; set; } = default!;
    [Inject] private BranchService BranchService { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private TrialBalanceReport? _report;
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private DateTime? _from = new(DateTime.Today.Year, 1, 1);
    private DateTime? _to = DateTime.Today;
    private IReadOnlyList<Guid> _branchIds = Array.Empty<Guid>();
    private bool _busy;
    private bool IsEnglish => T.Language == "en";
    private string DraftMessage => string.Format(T.T("accounting.draft_pending"),
        _report?.DraftEntries ?? 0, (_report?.DraftDebit ?? 0).ToString("N2"));
    private string GlMismatchMessage => string.Format(T.T("accounting.gl_mismatch"),
        _report?.GlMismatchCount ?? 0);

    /// <summary>أسماء الفروع المختارة للطباعة — أو «الكل» لما مفيش فلتر محدد (نفس عرض الفلتر: NameAr).</summary>
    private string BranchNamesForPrint
    {
        get
        {
            if (_branchIds.Count == 0) return T.T("common.all");
            var names = _branches
                .Where(b => _branchIds.Contains(b.Id))
                .Select(b => b.NameAr)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray();
            return names.Length == 0 ? T.T("common.all") : string.Join("، ", names);
        }
    }

    protected override string ScreenCode => ScreenCodes.TrialBalanceReport;

    protected override async Task OnLoadAsync()
    {
        _branches = await BranchService.OptionsAsync(Actor!);
        await SearchAsync();
    }

    /// <summary>نطاق الفروع: لا اختيار = كل فروع المستخدم (يقصّها السيرفر).</summary>
    private async Task OnBranchScope(IReadOnlyList<Guid> branchIds)
    {
        _branchIds = branchIds;
        await SearchAsync();
    }

    private async Task SearchAsync() => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            _report = await Reports.TrialBalanceForBranchesAsync(Actor!,
                _from ?? new DateTime(DateTime.Today.Year, 1, 1), _to ?? DateTime.Today, _branchIds);
        }
        finally { _busy = false; }
    });

    private async Task PrintAsync() => await JS.InvokeVoidAsync("print");

    /// <summary>
    /// فتح «حساب الأستاذ» لنفس الحساب بنفس فلاتر الميزان المعروضة (الفترة + الفروع) — 0221.
    /// </summary>
    private void OpenLedger(TrialBalanceRow row)
    {
        var from = (_from ?? new DateTime(DateTime.Today.Year, 1, 1)).ToString("yyyy-MM-dd");
        var to = (_to ?? DateTime.Today).ToString("yyyy-MM-dd");
        var url = $"/reports/accounting/ledger?account={row.AccountId}&from={from}&to={to}" +
                  "&children=false";
        if (_branchIds.Count > 0)
            url += "&branches=" + string.Join(",", _branchIds);
        Navigation.NavigateTo(url);
    }
}
