using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Web.Components.Shared;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Web.Pages.Expenses;

namespace Ubp.Web.Pages.Payroll;

/// <summary>جزء من المكوّن Loans (تقسيم لسقف 300 سطر، لا تغيير سلوك).</summary>
public partial class Loans
{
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

    /// <summary>توزيع متبقي السلفة على فروع أخرى — صلاحية مستقلة (0371).</summary>
    private async Task DistributeAdvanceAsync(EmployeeAdvanceRow row)
    {
        var dialog = await Dialogs.ShowAsync<BranchDistributionDialog>(
            T.T("branch_distribution.title"),
            new DialogParameters
            {
                ["SourceType"] = BranchDistributionSources.Advance, ["SourceId"] = row.Id
            }, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        if (!(await dialog.Result).Canceled) await SearchAsync();
    }

    /// <summary>توزيع متبقي جزاء (سطر قيد التحميل) على فروع أخرى — 0371.</summary>
    private async Task DistributePenaltyAsync(EmployeeAdvancePosting posting)
    {
        var dialog = await Dialogs.ShowAsync<BranchDistributionDialog>(
            T.T("branch_distribution.title"),
            new DialogParameters
            {
                ["SourceType"] = BranchDistributionSources.Penalty,
                ["SourceId"] = posting.LineId
            }, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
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

    /// <summary>فك ربط تسوية «ضمن المرتب» بسطر تسجيل مربوط بلا سلفة (تسوية
    /// عدّاد مثلًا): يعود المبلغ متبقيًا على السطر لتسويته نقدًا أو على حساب،
    /// ويلزم إعادة حساب الدورة حتى يخرج الخصم منها.</summary>
    private async Task CancelPostingPayrollSettlementAsync(EmployeeAdvancePosting posting)
    {
        if (posting.PendingPayrollSettlementId is not { } settlementId) return;
        var confirmed = await Dialogs.ShowMessageBoxAsync(
            T.T("payroll.loans.cancel_payroll_settlement"),
            T.T("payroll.loans.cancel_posting_payroll_settlement_confirm"),
            yesText: T.T("payroll.loans.cancel_payroll_settlement"),
            cancelText: T.T("common.cancel"));
        if (confirmed != true) return;
        await RunAsync(async () =>
        {
            _busy = true;
            try
            {
                await AdvancesService.CancelPayrollSettlementAsync(Actor!, settlementId);
                Snackbar.Add(T.T("payroll.loans.cancel_posting_payroll_settlement_done"),
                    Severity.Success);
                await SearchAsync();
            }
            finally { _busy = false; }
        });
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
            new DialogParameters { ["Advance"] = row, ["CanSettle"] = Can(ActionCodes.Create) },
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
