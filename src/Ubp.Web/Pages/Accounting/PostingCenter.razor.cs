using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Accounting;

/// <summary>كود مكوّن PostingCenter — مفصول عن الوسم (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class PostingCenter
{
    private IReadOnlyList<ReconciliationCheck> _checks = Array.Empty<ReconciliationCheck>();
    private IReadOnlyList<UnpostedDocument> _unposted = Array.Empty<UnpostedDocument>();
    private IReadOnlyList<DocumentAccountRow> _accounts = Array.Empty<DocumentAccountRow>();
    private IReadOnlyList<ShiftGlReconciliationRow> _treasuryRecon =
        Array.Empty<ShiftGlReconciliationRow>();
    private IReadOnlyList<DifferenceAcknowledgement> _acks =
        Array.Empty<DifferenceAcknowledgement>();
    private IReadOnlyList<AssetMeterMonitorRow> _meters = Array.Empty<AssetMeterMonitorRow>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private Guid? _branchId;
    private DateTime? _from;
    private DateTime? _to;

    // قيم محايدة للفترة الفارغة — تطابق ما يُخزَّن في اعتماد الفروق.
    private static readonly DateTime AckMin = new(1, 1, 1);
    private static readonly DateTime AckMax = new(9999, 12, 31);

    protected override string ScreenCode => ScreenCodes.PostingCenter;

    protected override async Task OnLoadAsync()
    {
        // الفترة الافتراضية: من أول الشهر الحالي حتى اليوم (قابلة للتغيير).
        _from ??= new DateTime(Fmt.Today.Year, Fmt.Today.Month, 1);
        _to ??= Fmt.Today;
        _branches = await Branches.OptionsAsync(Actor!);
        await ReloadAsync();
    }

    private DateTime FromDate => _from ?? new DateTime(2000, 1, 1);
    private DateTime ToDate => _to ?? Fmt.Today;

    private async Task ReloadAsync()
    {
        _checks = await Finance.ReconcileAsync(Actor!, _branchId, _from, _to);
        _unposted = await Finance.ListUnpostedAsync(Actor!, _branchId, _from, _to);
        _accounts = await Finance.DocumentAccountsAsync(Actor!, _branchId, FromDate, ToDate);
        _treasuryRecon = await Treasury.ListShiftGlReconciliationAsync(Actor!, _branchId, _from, _to);
        _acks = await Finance.ListDifferenceAcknowledgementsAsync(Actor!, _branchId);
        _meters = await Treasury.ListAssetMetersAsync(Actor!, _branchId, FromDate, ToDate);
    }

    private Task OnFromChanged(DateTime? value) { _from = value; return RunAsync(ReloadAsync); }
    private Task OnToChanged(DateTime? value) { _to = value; return RunAsync(ReloadAsync); }

    /// <summary>الاعتماد المخزَّن لنفس البُعد (بغض النظر عن الفترة) — 0229.</summary>
    private DifferenceAcknowledgement? AckFor(string kind, string key) =>
        _acks.FirstOrDefault(a => a.ScopeKind == kind && a.ScopeKey == key);

    private bool IsAcked(string kind, string key, decimal difference) =>
        AckFor(kind, key) is { } ack && ack.Difference == difference;

    /// <summary>فتح تحليل فرق الخزينة: المكوّنات + المستندات المسبِّبة (0228).</summary>
    private async Task AnalyzeAsync(ShiftGlReconciliationRow row)
    {
        var key = row.TreasuryId.ToString();
        var dialog = await Dialogs.ShowAsync<TreasuryReconciliationDialog>(T.T("posting.rec_title"),
            new DialogParameters
            {
                ["Row"] = row, ["BranchId"] = _branchId, ["From"] = _from, ["To"] = _to,
                ["Ack"] = AckFor("treasury", key)
            });
        if ((await dialog.Result) is { Canceled: false }) await RunAsync(ReloadAsync);
    }

    /// <summary>تفاصيل فرق مطابقة (مخزون/عملاء/موردون).</summary>
    private async Task AnalyzeCheckAsync(ReconciliationCheck check)
    {
        var dialog = await Dialogs.ShowAsync<ReconciliationDetailDialog>(T.T("posting.rec_title"),
            new DialogParameters
            {
                ["Kind"] = "check", ["Key"] = check.Key,
                ["Title"] = T.T("posting.check_" + check.Key),
                ["BranchId"] = _branchId, ["From"] = _from, ["To"] = _to,
                ["Ack"] = AckFor("check", check.Key)
            });
        if ((await dialog.Result) is { Canceled: false }) await RunAsync(ReloadAsync);
    }

    /// <summary>تحليل فرق عدّاد جهاز بالأيام.</summary>
    private async Task AnalyzeMeterAsync(AssetMeterMonitorRow row) =>
        await Dialogs.ShowAsync<AssetMeterAnalysisDialog>(T.T("posting.meter_analysis"),
            new DialogParameters
            {
                ["Row"] = row, ["BranchId"] = _branchId, ["From"] = _from, ["To"] = _to
            });

    /// <summary>تفاصيل فرق حساب (قيود المستندات مقابل الأستاذ خلال الفترة).</summary>
    private async Task AnalyzeAccountAsync(DocumentAccountRow row)
    {
        var key = row.AccountId.ToString();
        var dialog = await Dialogs.ShowAsync<ReconciliationDetailDialog>(T.T("posting.rec_title"),
            new DialogParameters
            {
                ["Kind"] = "account", ["AccountId"] = row.AccountId,
                ["Title"] = row.Code + " " + row.NameAr,
                ["BranchId"] = _branchId, ["From"] = _from, ["To"] = _to,
                ["Ack"] = AckFor("account", key)
            });
        if ((await dialog.Result) is { Canceled: false }) await RunAsync(ReloadAsync);
    }

    private Task OnBranchChanged(Guid? value) { _branchId = value; return RunAsync(ReloadAsync); }

    private string BranchLabel(Guid? id) =>
        id is null ? "—" : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";
}
