using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// حركات مالية من شاشة «سلف وجزاءات الموظفين» (0232): جزاء على موظف، وتسوية عجز خزينة.
/// تُرحَّل القيود فورًا (لا تُؤجَّل على الشفت).
/// </summary>
public sealed partial class EmployeeAdvanceService
{
    /// <summary>جزاء موظف: مدين الافتراضي employee_penalties / دائن إيرادات الجزاءات — مع صف جزاء في نفس المعاملة (البند 7).</summary>
    public async Task<EmployeeChargeResult> CreatePenaltyAsync(ActorContext actor,
        EmployeePenaltyInput input, CancellationToken ct = default)
    {
        await RequireChargePermissionAsync(actor, ct);
        BranchScope.Ensure(actor, input.BranchId);
        var result = await _repo.CreatePenaltyAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "journal_entries", result.JournalEntryId.ToString(),
            "INSERT", null,
            new { result.DocNo, result.Amount, Kind = "employee_penalty" }, ct);
        // صف الجزاء نفسه كان بلا كتابة تدقيق (0256 — الفلتر الموسع كان سيبقى أعمى بدونه).
        if (result.PenaltyId is { } penaltyId)
            await _audit.WriteAsync(actor, "employee_penalties", penaltyId.ToString(),
                "INSERT", null,
                new { result.DocNo, input.EmployeeId, Kind = input.Kind, result.Amount }, ct);
        return result;
    }

    /// <summary>عجوزات شفت مفتوحة لخزينة — لمنتقي مصدر العجز في حوار تسوية العجز (البند 12.3).</summary>
    public async Task<IReadOnlyList<OpenShiftShortageRow>> ListOpenShiftShortagesAsync(
        ActorContext actor, Guid branchId, Guid treasuryId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.View, ct: ct);
        EnsureScope(actor, branchId);
        return await _repo.ListOpenShiftShortagesAsync(branchId, treasuryId, ct);
    }

    /// <summary>تسوية عجز خزينة: مدين الافتراضي employee_penalties / دائن حساب عجز الخزينة — أو إسناد عجز شفت معتمَد لموظف بلا قيد جديد (البند 12.3).</summary>
    public async Task<EmployeeChargeResult> CreateShortageSettlementAsync(ActorContext actor,
        TreasuryShortageInput input, CancellationToken ct = default)
    {
        await RequireChargePermissionAsync(actor, ct);
        BranchScope.Ensure(actor, input.BranchId);
        var result = await _repo.CreateShortageSettlementAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "journal_entries", result.JournalEntryId.ToString(),
            "INSERT", null,
            new { result.DocNo, result.Amount, Kind = "treasury_shortage" }, ct);
        // صف الجزاء نفسه كان بلا كتابة تدقيق (0256 — يشمل مساري العجز: اليدوي وعجز الشفت).
        if (result.PenaltyId is { } penaltyId)
            await _audit.WriteAsync(actor, "employee_penalties", penaltyId.ToString(),
                "INSERT", null,
                new { result.DocNo, input.EmployeeId, Kind = "shortage", result.Amount }, ct);
        return result;
    }

    /// <summary>صلاحية التسجيل: سلف/جزاءات الموظفين أو المصروفات التشغيلية (إنشاء).</summary>
    private async Task RequireChargePermissionAsync(ActorContext actor, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.PayrollLoans, ActionCodes.Create, ct)
            || await _permissions.HasAsync(actor, ScreenCodes.OperatingExpenses,
                ActionCodes.Create, ct))
            return;
        throw new ForbiddenException();
    }
}
