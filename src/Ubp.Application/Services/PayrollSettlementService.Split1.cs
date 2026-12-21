using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>جزء من PayrollSettlementService — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class PayrollSettlementService
{
    /// <summary>
    /// حفظ التسوية؛ وعند الاعتماد تُنفَّذ كل آثار الاعتماد في نفس معاملة الحفظ:
    /// قيد الاستحقاق + تصفير القائم مع قيد تصفيته + قيد المطالبة عند الحاجة
    /// + إنهاء خدمة الموظف. فصل المهام (البند 5): المعتمِد لا يكون من حسب التسوية
    /// إلا سوبر أدمن — يُفحص مقابل <c>CalculatedBy</c> الذي تثبّته الصفحة عند الحساب.
    /// طفيفة 13: بلا حاسب معلوم لا اعتماد — في مسار الحفظ+الاعتماد المدمج يُثبَّت
    /// المنفِّذ نفسه حاسباً فيُطبَّق عليه فحص الفصل (فلا يعتمد عمله إلا سوبر أدمن).
    /// المشكلة 9: قبل الاعتماد يُعاد التحقق من القائم الحي مقابل المخزّن — أي
    /// انجراف يمنع الاعتماد ويتطلب إعادة حساب (لا تحديث صامت ولا دفع بلا استحقاق).
    /// المشكلة 4: صافي شهر الإنهاء يُشمل في قيد الاستحقاق نفسه إن لم توجد دورة
    /// مرحّلة تغطي شهر الإنهاء (استحقاق كامل)، وإلا يُستثنى لأنه سبق ترحيله في دورته.
    /// </summary>
    public async Task<Guid> SaveAsync(PayrollSettlementComputation computation, ActorContext actor,
        bool approve, string? note = null, CancellationToken ct = default)
    {
        await EnsureNotHiddenAsync(actor, computation.EmployeeId, ct);
        if (approve)
        {
            if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollFinalSettlement,
                    ActionCodes.Approve, ct))
                throw new ForbiddenException();
            if (computation.CalculatedBy is null)
                computation.CalculatedBy = actor.UserId;
            if (computation.CalculatedBy is { } calculatedBy && calculatedBy == actor.UserId
                && !actor.IsSuperAdmin)
                throw new ForbiddenException();
            if (await _settlements.HasApprovedAsync(computation.EmployeeId, ct))
                throw new ValidationAppException("validation.payroll_settlement_already_approved");
            await AssertOutstandingFreshAsync(computation.EmployeeId,
                computation.TotalDeductions, computation.TotalEntitlements,
                computation.NetSettlement, ct);
        }

        var companyId = await _statutory.GetCompanyIdAsync(ct);
        var status = approve ? "approved" : "calculated";
        var settlementDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var lines = computation.Lines.Select(line => new PayrollSettlementLineInput
        {
            LineType = line.Kind switch
            {
                PayrollLineKinds.Deduction => "DEDUCTION",
                PayrollLineKinds.Tax => "TAX",
                PayrollLineKinds.Insurance or PayrollLineKinds.HealthInsurance => "INSURANCE",
                _ => "EARNING"
            },
            Description = line.NameAr, Amount = line.Amount, CalculationBasis = line.Explanation
        }).ToArray();

        Guid branchId = Guid.Empty;
        PostedRunCover? monthCover = null;
        string? prevProfileStatus = null;
        bool prevEmployeeActive = true;
        if (approve)
        {
            var employee = await _employees.GetAsync(computation.EmployeeId, ct)
                ?? throw new ValidationAppException("validation.payroll_result_not_found");
            if (employee.BranchId is not { } branch)
                throw new ValidationAppException("validation.payroll_employee_no_branch",
                    new Dictionary<string, string> { ["employee"] = employee.NameAr });
            branchId = branch;
            // فحص الفترة المغلقة بتاريخ التسوية قبل أي كتابة (البند 3).
            await _runs.AssertPeriodOpenAsync(settlementDate, branchId, ct);
            // المشكلة 4: دورة مرحّلة تغطي شهر الإنهاء؟
            monthCover = await _runs.FindPostedRunForEmployeeMonthAsync(
                computation.EmployeeId, computation.TerminationDate, ct);
            prevProfileStatus = (await _foundation.GetProfileAsync(computation.EmployeeId, ct))?.Status;
            prevEmployeeActive = employee.IsActive;
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // الاعتماد يُحفظ أولاً 'calculated' ثم يقلبه ApplyApprovalAsync إلى
            // 'approved' بشرط الحالة (المشكلة 10) — فيتراجع الاعتماد المكرر كاملاً.
            var id = await _settlements.SaveAsync(connection, tx, companyId,
                new PayrollSettlementSave
                {
                    EmployeeId = computation.EmployeeId,
                    TerminationDate = computation.TerminationDate,
                    SettlementDate = settlementDate,
                    SettlementType = "END_OF_SERVICE",
                    TotalEntitlements = computation.TotalEntitlements,
                    TotalDeductions = computation.TotalDeductions,
                    NetSettlement = computation.NetSettlement,
                    LeavePayment = computation.LeavePayment,
                    GratuityAmount = computation.Gratuity,
                    TaxAmount = computation.Tax,
                    InsuranceAmount = computation.Insurance,
                    NetSalary = computation.NetSalary,
                    Note = note,
                    ApprovedBy = null,
                    CreatedBy = actor.UserId,
                    Lines = lines
                }, "calculated", ct);

            if (approve)
            {
                var monthNet = monthCover is null ? computation.NetSalary : 0m;
                var (accrualEntryId, clearingEntryIds, claimAdvanceId) = await PostApprovalAsync(connection, tx,
                    id, computation.EmployeeId, branchId, settlementDate,
                    computation.TerminationDate, computation.LeavePayment, computation.Gratuity,
                    computation.TotalEntitlements, monthNet, actor.UserId, ct);
                if (!await _settlements.ApplyApprovalAsync(connection, tx, id, accrualEntryId,
                    clearingEntryIds, actor.UserId, note, ct))
                    throw new ConflictException("payroll.settlement.approval_conflict");
                await _settlements.RecordApprovalDetailsAsync(connection, tx, id,
                    claimAdvanceId, monthCover is null, computation.NetSalary,
                    prevProfileStatus, prevEmployeeActive, ct);
            }

            await tx.CommitAsync(ct);

            await _audit.WriteAsync(actor, "payroll_final_settlements", id.ToString(),
                approve ? "APPROVE" : "CALCULATE", null,
                new { employee_id = computation.EmployeeId, net = computation.NetSettlement, status }, ct);
            return id;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// اعتماد تسوية محفوظة محسوبة (المسار الرئيسي لفصل المهام — البند 5، سيناريو 7):
    /// المعتمِد لا يكون منشئ التسوية (<c>created_by</c>) إلا سوبر أدمن؛ ويُمنع
    /// اعتماد تسوية ثانية لنفس الموظف ما دامت توجد تسوية معتمدة قائمة. كل آثار
    /// الاعتماد (قيود + تصفير + مطالبة + إنهاء خدمة) في معاملة واحدة.
    /// </summary>
    public async Task<Guid> ApproveAsync(Guid settlementId, ActorContext actor,
        string? note = null, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollFinalSettlement,
                ActionCodes.Approve, ct))
            throw new ForbiddenException();
        await ResolveSeniorAsync(actor, ct);
        var settlement = await _settlements.GetAsync(settlementId, ct)
            ?? throw new KeyNotFoundException($"Payroll settlement '{settlementId}' was not found.");
        if (settlement.Status != "calculated")
            throw new ValidationAppException("validation.payroll_settlement_approve_invalid");
        // طفيفة 13: بلا منشئ/حاسب معلوم لا اعتماد — لا يُتخطى فحص الفصل بصمت.
        if (settlement.CreatedBy is null)
            throw new ValidationAppException("validation.payroll_settlement_calculator_unknown");
        if (settlement.CreatedBy is { } createdBy && createdBy == actor.UserId
            && !actor.IsSuperAdmin)
            throw new ForbiddenException();
        if (await _settlements.HasApprovedAsync(settlement.EmployeeId, ct))
            throw new ValidationAppException("validation.payroll_settlement_already_approved");
        // المشكلة 9: إعادة التحقق من القائم الحي قبل الاعتماد.
        await AssertOutstandingFreshAsync(settlement.EmployeeId, settlement.TotalDeductions,
            settlement.TotalEntitlements, settlement.NetSettlement, ct);

        var employee = await _employees.GetAsync(settlement.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        // فحص الفترة المغلقة بتاريخ التسوية قبل أي كتابة (البند 3).
        await _runs.AssertPeriodOpenAsync(settlement.SettlementDate, branchId, ct);

        // المشكلة 4: دورة مرحّلة تغطي شهر الإنهاء؟ صافي الشهر يُشمل في الاستحقاق
        // فقط عند غيابها. تسوية محسوبة قبل 0258 بلا صافي شهر مخزّن مع مستحقات
        // تفوق بدل الإجازات+المكافأة لا يُعرف صافي شهرها — تُرفض ويُطلب إعادة حسابها.
        var monthCover = await _runs.FindPostedRunForEmployeeMonthAsync(
            settlement.EmployeeId, settlement.TerminationDate, ct);
        var monthNet = monthCover is null ? settlement.NetSalary : 0m;
        if (monthCover is null && monthNet <= 0
            && settlement.TotalEntitlements > settlement.LeavePayment + settlement.GratuityAmount + 0.005m)
            throw new ValidationAppException("validation.payroll_settlement_recalculate_required");
        var prevProfileStatus = (await _foundation.GetProfileAsync(settlement.EmployeeId, ct))?.Status;
        var prevEmployeeActive = employee.IsActive;

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            var (accrualEntryId, clearingEntryIds, claimAdvanceId) = await PostApprovalAsync(connection, tx,
                settlementId, settlement.EmployeeId, branchId, settlement.SettlementDate,
                settlement.TerminationDate, settlement.LeavePayment, settlement.GratuityAmount,
                settlement.TotalEntitlements, monthNet, actor.UserId, ct);
            if (!await _settlements.ApplyApprovalAsync(connection, tx, settlementId, accrualEntryId,
                clearingEntryIds, actor.UserId, note, ct))
                throw new ConflictException("payroll.settlement.approval_conflict");
            await _settlements.RecordApprovalDetailsAsync(connection, tx, settlementId,
                claimAdvanceId, monthCover is null, settlement.NetSalary,
                prevProfileStatus, prevEmployeeActive, ct);
            await tx.CommitAsync(ct);

            await _audit.WriteAsync(actor, "payroll_final_settlements", settlementId.ToString(),
                "APPROVE", new { status = settlement.Status },
                new { status = "approved", net = settlement.NetSettlement }, ct);
            return settlementId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

}
