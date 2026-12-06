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
    [Inject] private LookupService Lookup { get; set; } = default!;

    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
    private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
    private IReadOnlyList<EmployeeAdvanceRow> _rows = Array.Empty<EmployeeAdvanceRow>();
    private IReadOnlyList<EmployeeAdvancePosting> _postings = Array.Empty<EmployeeAdvancePosting>();
    private IReadOnlyList<EmployeeAdvanceLinkedAccount> _linkedAccounts =
        Array.Empty<EmployeeAdvanceLinkedAccount>();
    private Guid? _newAccountId;
    private Guid? _newLinkedEmployeeId;
    private string _newKind = "advance";
    private Guid? _branchId;
    private Guid? _employeeId;
    private DateTime? _from;
    private DateTime? _to;
    private string _status = EmployeeAdvanceSettleStatuses.All;
    private bool _busy;
    private decimal _totalAmount;
    private decimal _totalPaid;
    private decimal _totalRemaining;
    // مطالبات التسوية النهائية (المشكلة 11): رصيد ظاهر من صفوف السلف نفسها.
    private decimal _totalClaimRemaining;
    private int _claimCount;
    // سياسة السلف (البند 8) — قيم الحقول تُحمَّل من الصف الواحد وتُحفظ منه.
    private decimal _setMaxMonths = 3m;
    private decimal? _setMaxAmount;
    private string _setLimitBasis = PayrollLoanLimitBases.Gross;
    private string _setLimitScope = PayrollLoanLimitScopes.TotalOutstanding;
    private bool _setAllowMultiple;
    private int _setDefaultInstallments = 3;
    private int _setDefaultEveryMonths = 1;
    private int _setFirstDueInMonths = 1;
    private string _setApprovalMode = PayrollLoanApprovalModes.Draft;
    // عرض السياسة المسجلة سطرًا واحدًا؛ التعديل يفتح الحقول.
    private bool _editingPolicy;
    private string _policySummary = "";

    protected override string ScreenCode => ScreenCodes.PayrollLoans;

    private bool IsEnglish => T.Language == "en";

    protected override async Task OnLoadAsync()
    {
        _branches = await Branching.OptionsAsync(Actor!);
        // افتراضيًا: كل الفروع وكل الفترات حتى لا تختفي حركات قديمة أو في فرع آخر — 0227.
        _branchId = null;
        _employees = await MasterData.EmployeeBranchOptionsAsync(Actor!, _branchId);
        _accounts = await Lookup.PostableAccountsAsync(Actor!);
        await LoadPolicyAsync();
        await LoadLinkedAccountsAsync();
        await SearchAsync();
    }

    private async Task LoadPolicyAsync() => await RunAsync(async () =>
    {
        var settings = await AdvancesService.GetLoanSettingsAsync(Actor!);
        _setMaxMonths = settings.MaxMonths;
        _setMaxAmount = settings.MaxAmount;
        _setLimitBasis = PayrollLoanLimitBases.Normalize(settings.LimitBasis);
        _setLimitScope = PayrollLoanLimitScopes.Normalize(settings.LimitScope);
        _setAllowMultiple = settings.AllowMultipleOpen;
        _setDefaultInstallments = settings.DefaultInstallments;
        _setDefaultEveryMonths = settings.DefaultEveryMonths;
        _setFirstDueInMonths = settings.FirstDueInMonths;
        _setApprovalMode = PayrollLoanApprovalModes.Normalize(settings.ApprovalMode);
        BuildPolicySummary();
    });

    private void BuildPolicySummary()
    {
        var basis = _setLimitBasis == PayrollLoanLimitBases.Insurable
            ? T.T("payroll.loans.policy_basis_insurable")
            : T.T("payroll.loans.policy_basis_gross");
        var scope = _setLimitScope == PayrollLoanLimitScopes.AdvanceOnly
            ? T.T("payroll.loans.policy_scope_advances")
            : T.T("payroll.loans.policy_scope_total");
        var mode = _setApprovalMode == PayrollLoanApprovalModes.Immediate
            ? T.T("payroll.loans.policy_approval_immediate")
            : T.T("payroll.loans.policy_approval_draft");
        var second = _setAllowMultiple ? T.T("common.yes") : T.T("common.no");
        var cap = _setMaxAmount is { } amount ? amount.ToString("N2") : "—";
        _policySummary = string.Format(T.T("payroll.loans.policy_summary"),
            _setMaxMonths, basis, scope,
            _setDefaultInstallments, _setDefaultEveryMonths, _setFirstDueInMonths,
            mode, second, cap);
    }

    private async Task SavePolicyAsync() => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            var saved = await AdvancesService.SaveLoanSettingsAsync(Actor!,
                new PayrollLoanSettings
                {
                    MaxMonths = _setMaxMonths,
                    MaxAmount = _setMaxAmount,
                    LimitBasis = _setLimitBasis,
                    AllowMultipleOpen = _setAllowMultiple,
                    LimitScope = _setLimitScope,
                    DefaultInstallments = _setDefaultInstallments,
                    DefaultEveryMonths = _setDefaultEveryMonths,
                    FirstDueInMonths = _setFirstDueInMonths,
                    ApprovalMode = _setApprovalMode
                });
            _setMaxMonths = saved.MaxMonths;
            _setMaxAmount = saved.MaxAmount;
            _setLimitBasis = saved.LimitBasis;
            _setLimitScope = saved.LimitScope;
            _setAllowMultiple = saved.AllowMultipleOpen;
            _setDefaultInstallments = saved.DefaultInstallments;
            _setDefaultEveryMonths = saved.DefaultEveryMonths;
            _setFirstDueInMonths = saved.FirstDueInMonths;
            _setApprovalMode = saved.ApprovalMode;
            BuildPolicySummary();
            _editingPolicy = false;
            ShowSuccess("payroll.loans.policy_saved");
        }
        finally { _busy = false; }
    });

    private async Task CancelPolicyEditAsync()
    {
        await LoadPolicyAsync();
        _editingPolicy = false;
    }

    /// <summary>اعتماد طلب سلفة وصرفه (البند 8) — صلاحية Approve.</summary>
    private async Task ApproveAsync(EmployeeAdvanceRow row) => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            var advance = await AdvancesService.ApproveAndDisburseAsync(Actor!, row.Id);
            Snackbar.Add(T.T("payroll.loans.advance_approved", advance.DocNo ?? "",
                advance.Amount.ToString("N2")), Severity.Success);
            await SearchAsync();
        }
        finally { _busy = false; }
    });

    /// <summary>رفض طلب سلفة بسبب إلزامي (البند 8).</summary>
    private async Task RejectAsync(EmployeeAdvanceRow row)
    {
        var dialog = await Dialogs.ShowAsync<AdvanceRejectDialog>(
            T.T("payroll.loans.reject_title"),
            new DialogParameters { ["DocNo"] = row.DocNo },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        var result = await dialog.Result;
        if (result.Canceled || result.Data is not string reason
            || string.IsNullOrWhiteSpace(reason))
            return;
        await RunAsync(async () =>
        {
            _busy = true;
            try
            {
                var advance = await AdvancesService.RejectAsync(Actor!, row.Id, reason);
                Snackbar.Add(T.T("payroll.loans.advance_rejected", advance.DocNo ?? ""),
                    Severity.Success);
                await SearchAsync();
            }
            finally { _busy = false; }
        });
    }

    /// <summary>إلغاء مسودة من منشئها قبل الاعتماد (البند 8).</summary>
    private async Task CancelDraftAsync(EmployeeAdvanceRow row) => await RunAsync(async () =>
    {
        _busy = true;
        try
        {
            var advance = await AdvancesService.CancelDraftAsync(Actor!, row.Id);
            Snackbar.Add(T.T("payroll.loans.advance_cancelled", advance.DocNo ?? ""),
                Severity.Success);
            await SearchAsync();
        }
        finally { _busy = false; }
    });

    private async Task LoadLinkedAccountsAsync() => await RunAsync(async () =>
        _linkedAccounts = await AdvancesService.LinkedAccountsAsync(Actor!));

    private async Task AddLinkedAccountAsync() => await RunAsync(async () =>
    {
        if (_newAccountId is not { } accountId)
        {
            Snackbar.Add(T.T("validation.required_fields"), Severity.Warning);
            return;
        }
        _busy = true;
        try
        {
            await AdvancesService.AddLinkedAccountAsync(Actor!, new EmployeeAdvanceLinkedAccountInput
            {
                AccountId = accountId,
                EmployeeId = _newLinkedEmployeeId,
                Kind = _newKind
            });
            ShowSuccess("payroll.loans.account_linked");
            _newAccountId = null;
            _newLinkedEmployeeId = null;
            _linkedAccounts = await AdvancesService.LinkedAccountsAsync(Actor!);
            await SearchAsync();
        }
        finally { _busy = false; }
    });

    private async Task RemoveLinkedAccountAsync(EmployeeAdvanceLinkedAccount linked) =>
        await RunAsync(async () =>
        {
            _busy = true;
            try
            {
                await AdvancesService.RemoveLinkedAccountAsync(Actor!, linked.Id);
                ShowSuccess("payroll.loans.account_unlinked");
                _linkedAccounts = await AdvancesService.LinkedAccountsAsync(Actor!);
                await SearchAsync();
            }
            finally { _busy = false; }
        });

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
            // المشكلة 11: رصيد المطالبات الظاهر — صفوف سلفة المطالبة من التسوية
            // النهائية (بلا أقساط، لا تُخصم من المرتبات؛ تحصيلها نقداً بزر «تسوية»).
            _totalClaimRemaining = _rows.Where(IsSettlementClaim).Sum(r => r.RemainingAmount);
            _claimCount = _rows.Count(IsSettlementClaim);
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

}
