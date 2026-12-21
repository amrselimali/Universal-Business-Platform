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
    /// إلغاء تسوية نهائية (المشكلة 2 + المرحلة 4) بصلاحية إلغاء مستقلة
    /// (<see cref="ActionCodes.CancelEntry"/> على شاشة التسوية النهائية) — لا
    /// بصلاحية الاعتماد، فالإلغاء يعكس قيوداً مرحّلة ويستعيد الموظف:
    /// (أ) الحالات المسموحة: 'calculated' (لم تُعتمد بعد — لا قيود ولا إنهاء
    /// خدمة، فيكفي قلب الحالة بلا لمس الموظف أو القائم) و'approved' غير
    /// المصروفة؛ المصروفة ممنوعة (نقد خرج فعلاً — يلزم مسار استرداد) والملغاة
    /// أصلاً ممنوعة، فإعادة المحاولة لا تُحدث أثراً ثانياً؛
    /// (ب) للمعتمدة تُعكس قيود الاعتماد الثلاثة عبر <c>fn_gl_reverse_entry</c>
    /// بتاريخ اليوم: قيد الاستحقاق + كل قيود التصفية + قيد المطالبة (قيد
    /// مرحّل غير معكوس فقط)؛
    /// (ج) صفوف تصفية القائم تُفصل عن سلفها/جزاءاتها (بلا حذف) فيعود القائم حياً،
    /// وتُستعاد أقساط الجزاءات؛ وصف سلفة المطالبة يُلغى (ممنوع إن حُصِّل منه جزء)؛
    /// (د) الموظف يعود إلى حالته قبل الإنهاء (حالة الملف المخزّنة وقت الاعتماد
    /// + نشاطه السابق، مع مسح تاريخ انتهاء الخدمة)؛ (هـ) حالة التسوية 'cancelled'
    /// مع من ألغى ومتى والسبب — بلا حذف فعلي، تبقى ظاهرة في السجل.
    /// كل ذلك في معاملة واحدة + تدقيق CANCEL. بعد الإلغاء يجوز إعادة فتح دورة
    /// الموظف (حارس إعادة الفتح يرى المعتمدة فقط) واعتماد تسوية جديدة له.
    /// </summary>
    public async Task<Guid> CancelSettlementAsync(Guid settlementId, ActorContext actor,
        string? reason = null, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollFinalSettlement,
                ActionCodes.CancelEntry, ct))
            throw new ForbiddenException();
        await ResolveSeniorAsync(actor, ct);
        var settlement = await _settlements.GetAsync(settlementId, ct)
            ?? throw new KeyNotFoundException($"Payroll settlement '{settlementId}' was not found.");
        if (settlement.PaidAt is not null)
            throw new ValidationAppException("validation.payroll_settlement_already_paid");
        if (settlement.Status is not ("calculated" or "approved"))
            throw new ValidationAppException("validation.payroll_settlement_cancel_invalid");
        var wasApproved = settlement.Status == "approved";

        var reversalDate = DateTime.Today;
        if (wasApproved)
        {
            var employee = await _employees.GetAsync(settlement.EmployeeId, ct)
                ?? throw new ValidationAppException("validation.payroll_result_not_found");
            if (employee.BranchId is not { } branchId)
                throw new ValidationAppException("validation.payroll_employee_no_branch",
                    new Dictionary<string, string> { ["employee"] = employee.NameAr });
            await _runs.AssertPeriodOpenAsync(DateOnly.FromDateTime(reversalDate), branchId, ct);
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            if (!wasApproved)
            {
                // محسوبة فقط: لا قيود ولا تصفية ولا إنهاء خدمة وقع أصلاً —
                // قلب الحالة وحده، بحارس الحالة نفسه ضد الازدواج.
                if (!await _settlements.CancelSettlementAsync(connection, tx, settlementId,
                        actor.UserId, reason, ct))
                    throw new ConflictException("payroll.settlement.cancel_conflict");
                await tx.CommitAsync(ct);
                await WriteCancelAuditAsync(actor, settlementId, settlement.Status, reason, ct);
                return settlementId;
            }

            // (ج) المطالبة أولاً: حُصِّل منها جزء يمنع الإلغاء كله (بلا مسار إرجاع).
            if (settlement.ClaimAdvanceId is { } claimAdvanceId)
            {
                if (await _settlements.GetClaimAdvanceCollectedAsync(connection, tx,
                        claimAdvanceId, ct) > 0.005m)
                    throw new ValidationAppException("validation.payroll_settlement_claim_partly_collected");
                var claim = await _settlements.GetClaimAdvanceAsync(connection, tx,
                    claimAdvanceId, ct);
                if (claim?.JournalEntryId is { } claimEntryId)
                    await ReverseEntryIfPostedAsync(connection, tx, claimEntryId,
                        actor.UserId, reversalDate, ct);
                if (!await _settlements.CancelClaimAdvanceAsync(connection, tx,
                        claimAdvanceId, ct))
                    throw new ValidationAppException("validation.payroll_settlement_claim_cancel_failed");
            }

            // (ب) عكس قيود التصفية ثم قيد الاستحقاق (قيد مرحّل غير معكوس فقط).
            var clearing = await _settlements.ListSettlementJournalEntriesAsync(
                connection, tx, settlementId, ct);
            foreach (var entry in clearing)
                await ReverseEntryIfPostedAsync(connection, tx, entry.EntryId,
                    actor.UserId, reversalDate, ct);
            if (settlement.JournalEntryId is { } accrualEntryId)
                await ReverseEntryIfPostedAsync(connection, tx, accrualEntryId,
                    actor.UserId, reversalDate, ct);

            // (ج) فصل صفوف التصفية واستعادة أقساط الجزاءات.
            var penaltyLines = await _settlements.DetachFinalSettlementClearingRowsAsync(
                connection, tx, clearing.Select(e => e.EntryId).ToList(), ct);
            await _settlements.RestorePenaltyInstallmentsAsync(connection, tx, penaltyLines, ct);

            // (د) إعادة الموظف إلى حالته قبل الإنهاء.
            await _settlements.RestoreEmployeeProfileAsync(connection, tx,
                settlement.EmployeeId,
                settlement.PrevProfileStatus ?? PayrollEmployeeStatuses.Approved, ct);
            await _employees.SetActiveAsync(connection, tx, settlement.EmployeeId,
                settlement.PrevEmployeeActive ?? true, actor.UserId, ct);

            // (هـ) حالة التسوية — بحارس المعتمدة غير المصروفة.
            if (!await _settlements.CancelSettlementAsync(connection, tx, settlementId,
                    actor.UserId, reason, ct))
                throw new ConflictException("payroll.settlement.cancel_conflict");
            await tx.CommitAsync(ct);

            await WriteCancelAuditAsync(actor, settlementId, settlement.Status, reason, ct);
            return settlementId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>تدقيق الإلغاء: من ألغى (المنفِّذ في سجل التدقيق) والحالة قبل/بعد والسبب.</summary>
    private Task WriteCancelAuditAsync(ActorContext actor, Guid settlementId,
        string previousStatus, string? reason, CancellationToken ct) =>
        _audit.WriteAsync(actor, "payroll_final_settlements", settlementId.ToString(),
            "CANCEL", new { status = previousStatus },
            new { status = "cancelled", reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim() }, ct);

    /// <summary>عكس قيد مرحّل غير معكوس؛ قيد مسودة أو سبق عكسه يُتخطَّى بصمت.</summary>
    private async Task ReverseEntryIfPostedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid entryId, Guid userId, DateTime reversalDate, CancellationToken ct)
    {
        var state = await _settlements.GetJournalEntryStateAsync(connection, tx, entryId, ct);
        if (state is null) return;
        if (state.EntryStatus == EntryStatuses.Posted && !state.IsReversed)
            await _posting.ReverseAsync(connection, tx, entryId, userId, reversalDate, ct);
    }

    /// <summary>
    /// إعادة التحقق من القائم وقت الاعتماد (المشكلة 9 — القرار الآمن: المنع لا
    /// التحديث الصامت): القائم الحي (سلف + جزاءات) يُقارن بالمخزّن وقت الحساب،
    /// ويُعاد اشتقاق الصافي من المستحقات المخزّنة؛ أي انجراف فوق نصف قرش يمنع
    /// الاعتماد برسالة صريحة ويتطلب إعادة حساب التسوية من جديد — فلا اعتماد على
    /// أرقام قديمة ولا صرف يخالف القائم الحي.
    /// </summary>
    private async Task AssertOutstandingFreshAsync(Guid employeeId, decimal storedDeductions,
        decimal totalEntitlements, decimal storedNet, CancellationToken ct)
    {
        var live = (await _operations.ListOutstandingAdvancesAsync(employeeId, ct))
                .Sum(x => x.RemainingAmount)
            + (await _operations.ListOutstandingPenaltiesAsync(employeeId, ct))
                .Sum(x => x.RemainingAmount);
        var liveNet = Math.Max(0, totalEntitlements - live);
        if (Math.Abs(live - storedDeductions) > 0.005m
            || Math.Abs(liveNet - storedNet) > 0.005m)
            throw new ValidationAppException("validation.payroll_settlement_stale_outstanding");
    }

    public Task<PayrollSettlementDetail?> GetAsync(Guid settlementId,
        CancellationToken ct = default) => _settlements.GetAsync(settlementId, ct);

    /// <summary>طرق الدفع الحقيقية لصرف التسوية: طرق خزائن فرع الموظف (نفس مصدر أزرار نقطة البيع).</summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListPaymentMethodsAsync(Guid employeeId,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        if (actor is not null) await EnsureNotHiddenAsync(actor, employeeId, ct);
        var employee = await _employees.GetAsync(employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        return await _treasuries.ListBranchMethodsAsync(branchId, ct);
    }

    private async Task<Guid> GetPayrollPayableAccountAsync(CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        return Need(defaults, PostingKeys.PayrollPayable);
    }

    private static Guid Need(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id)
            ? id
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "payroll" });

    private static Guid? Optional(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id) ? id : null;

    public Task<IReadOnlyList<PayrollSettlementSummary>> ListAsync(Guid? employeeId,
        CancellationToken ct = default) => _settlements.ListAsync(employeeId, ct);
}
