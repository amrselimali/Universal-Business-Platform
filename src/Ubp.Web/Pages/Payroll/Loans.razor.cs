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
    });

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
            ShowSuccess("payroll.loans.policy_saved");
        }
        finally { _busy = false; }
    });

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

    private async Task AddAdvanceAsync()
    {
        // الفرع أصبح داخل نافذة الإضافة (بافتراضي فرع المستخدم) — لا يُشترط اختياره في الفلتر.
        var dialog = await Dialogs.ShowAsync<EmployeeAdvanceDialog>(T.T("payroll.loans.new_advance"),
            new DialogParameters
            {
                ["BranchId"] = _branchId,
                // من شاشة السلف: القيد يُرحَّل فورًا بلا تأجيل على الشفت — 0232.
                ["PostImmediately"] = true,
                // من شاشة السلف: الحفظ بصلاحية شاشة السلف نفسها — 0240.
                ["FromLoans"] = true
            },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    /// <summary>جزاء على موظف يُحمَّل على حساب علاجه المربوط — 0232.</summary>
    private async Task AddPenaltyAsync()
    {
        var dialog = await Dialogs.ShowAsync<EmployeePenaltyDialog>(
            T.T("payroll.loans.new_penalty"),
            new DialogParameters { ["BranchId"] = _branchId },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    private async Task AddShortageAsync()
    {
        var dialog = await Dialogs.ShowAsync<TreasuryShortageDialog>(
            T.T("payroll.loans.new_shortage"),
            new DialogParameters { ["BranchId"] = _branchId },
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

    private async Task PenaltyPlanAsync(EmployeeAdvancePosting posting)
    {
        var dialog = await Dialogs.ShowAsync<PenaltyPlanDialog>(T.T("payroll.loans.penalty_plan"),
            new DialogParameters { ["Posting"] = posting },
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

    /// <summary>صف سلفة مطالبة من تسوية نهائية (المشكلة 11): يُميَّز ببادئة الملاحظة
    /// التي يكتبها <c>CreateSettlementClaimAdvanceAsync</c> (وعمود
    /// <c>is_settlement_claim</c> في قاعدة البيانات — 0258).</summary>
    private static bool IsSettlementClaim(EmployeeAdvanceRow row) =>
        row.Notes?.StartsWith("مطالبة على الموظف من تسوية نهائية",
            StringComparison.Ordinal) == true;

    private static Color StatusColor(string? status) => status switch
    {
        EmployeeAdvanceSettleStatuses.Settled => Color.Success,
        EmployeeAdvanceSettleStatuses.Partial => Color.Warning,
        _ => Color.Error
    };

    /// <summary>المتبقي على السطر = مدين − دائن − المسوَّى (سالب = تخفيض/عكس قيد) — 0230.</summary>
    private static decimal Remaining(EmployeeAdvancePosting posting) =>
        posting.Debit - posting.Credit - posting.SettledAmount;

    /// <summary>اسم مصدر التسجيل (سلفة/تنفيذ جلسة/تسوية عدّاد/تسوية سلفة/قيد يدوي) — 0230.</summary>
    private string SourceLabel(string? sourceType) => sourceType switch
    {
        "employee_advance" => T.T("payroll.loans.source_employee_advance"),
        "employee_advance_settlement" => T.T("payroll.loans.source_employee_advance_settlement"),
        "employee_penalty" => T.T("payroll.loans.source_employee_penalty"),
        "treasury_shortage" => T.T("payroll.loans.source_treasury_shortage"),
        "execution" => T.T("payroll.loans.source_execution"),
        "meter_adjustment" => T.T("payroll.loans.source_meter_adjustment"),
        "manual" or null or "" => T.T("payroll.loans.source_manual"),
        _ => sourceType
    };

    private static string StatusKey(string? status) => status switch
    {
        EmployeeAdvanceSettleStatuses.Settled => "payroll.loans.status_settled",
        EmployeeAdvanceSettleStatuses.Partial => "payroll.loans.status_partial",
        _ => "payroll.loans.status_open"
    };

    /// <summary>لون شارة حالة سير الاعتماد (draft | approved | posted | rejected | cancelled).</summary>
    private static Color FlowStatusColor(string? status) => status switch
    {
        "posted" => Color.Success,
        "approved" => Color.Info,
        "rejected" => Color.Error,
        "cancelled" => Color.Default,
        _ => Color.Warning
    };

    /// <summary>مفتاح ترجمة حالة سير الاعتماد.</summary>
    private static string FlowStatusKey(string? status) => status switch
    {
        "posted" => "payroll.loans.flow_posted",
        "approved" => "payroll.loans.flow_approved",
        "rejected" => "payroll.loans.flow_rejected",
        "cancelled" => "payroll.loans.flow_cancelled",
        _ => "payroll.loans.flow_draft"
    };
}
