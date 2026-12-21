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
    /// آثار الاعتماد المحاسبية والإدارية داخل معاملة الحفظ/الاعتماد (البند 5) —
    /// تُستدعى من <c>SaveAsync(approve: true)</c> ومن <c>ApproveAsync</c>:
    /// (أ) قيد الاستحقاق؛ (ب) تصفير القائم + قيد تصفيته؛ (ج) قيد المطالبة عند
    /// الحاجة؛ (د) إنهاء خدمة الموظف. يعيد معرّف قيد الاستحقاق وقائمة معرّفات
    /// قيود التصفية كلها (قيد لكل فرع — الطفيفة 1: لا يُختزل الأول فقط)
    /// ومعرّف صف سلفة المطالبة إن أُنشئ.
    /// قاعدة شهر الإنهاء (المشكلة 4 — القرار): <c>monthNet</c> هو صافي شهر الإنهاء
    /// المحاكى عند غياب دورة مرحّلة تغطيه، وصفر عند وجودها. عند غياب الدورة يُشمل
    /// الصافي في قيد الاستحقاق نفسه (مدين مصروف الراتب / دائن المستحق) فيصبح
    /// الاستحقاق كاملاً والصرف مغطىً بقيد؛ وعند وجودها لا يُشمل لأنه سبق ترحيله
    /// في قيد استحقاق الدورة — ويمنع <c>PaySettlementAsync</c> دفع المزدوج.
    /// </summary>
    private async Task<(Guid? AccrualEntryId, IReadOnlyList<Guid> ClearingEntryIds, Guid? ClaimAdvanceId)> PostApprovalAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId, Guid employeeId,
        Guid branchId, DateOnly settlementDate, DateOnly terminationDate, decimal leavePayment,
        decimal gratuity, decimal totalEntitlements, decimal monthNet, Guid userId, CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        var payableAccount = Need(defaults, PostingKeys.PayrollPayable);
        var deductionsAccount = Need(defaults, PostingKeys.PayrollDeductionsPayable);
        var salaryExpense = Need(defaults, PostingKeys.PayrollSalaryExpense);
        var leaveExpense = Optional(defaults, PostingKeys.PayrollLeaveExpense) ?? salaryExpense;
        var gratuityExpense = Optional(defaults, PostingKeys.PayrollGratuityExpense) ?? salaryExpense;

        var journal = await _journals.GetByCodeAsync("GEN", ct)
            ?? throw new InvalidOperationException("The general journal is not configured.");

        // (ب) تصفير السلف والجزاءات القائمة أولاً — صفوف التسوية تحدد مبلغ التصفية
        // الفعلي (الجزاء بلا سطر قيد يُترك كما هو ولا يدخل المبلغ).
        var clearedRows = await _operations.CloseOutstandingForFinalSettlementAsync(
            connection, tx, employeeId, settlementDate, userId, ct);
        var loansTotal = clearedRows.Sum(r => r.Amount);

        // (أ) قيد الاستحقاق — قيد واحد بكل السطور (قرار التنفيذ: قيدان منفصلان —
        // استحقاق + تصفية — لوضوح التتبع؛ قيد المطالبة ثالث عند الحاجة):
        // مدين مصروف الإجازات/المكافأة (+ مصروف الراتب بصافي الشهر عند غياب دورة
        // مرحّلة تغطيه — المشكلة 4) + مدين/دائن المستحق بإشارة صافي الاستحقاق
        // (بدل الإجازات + المكافأة + صافي الشهر − السلف/الجزاءات المصفّاة)
        // + دائن خصومات مستحقة بالسلف/الجزاءات (حجزها من مستحقات الموظف —
        // يصفّيه قيد التصفية). الأثر الصافي على المستحق = (بدل الإجازات +
        // المكافأة + صافي الشهر) − المصفّى، فيصبح رصيد المستحق للموظف بعد
        // الاعتماد = الصافي المعتمد، أو سالباً بمقدار المطالبة فيصلحه (ج).
        Guid? accrualEntryId = null;
        var netAccrual = leavePayment + gratuity + monthNet - loansTotal;
        if (leavePayment != 0 || gratuity != 0 || loansTotal != 0 || monthNet != 0)
        {
            var lines = new List<JournalEntryLineInput>();
            void AddSigned(Guid account, decimal amount, string description, bool credit)
            {
                if (amount == 0) return;
                var asCredit = credit ? amount > 0 : amount < 0;
                lines.Add(new JournalEntryLineInput
                {
                    AccountId = account,
                    Debit = asCredit ? 0 : Math.Abs(amount),
                    Credit = asCredit ? Math.Abs(amount) : 0,
                    Description = description
                });
            }

            AddSigned(leaveExpense, leavePayment, "Payroll leave balance payment", credit: false);
            AddSigned(gratuityExpense, gratuity, "Payroll end of service gratuity", credit: false);
            AddSigned(salaryExpense, monthNet,
                "Final settlement month net salary (no posted run covers termination month)",
                credit: false);
            AddSigned(deductionsAccount, loansTotal, "Settlement withholding of outstanding advances/penalties", credit: true);
            AddSigned(payableAccount, netAccrual, "Final settlement net accrual", credit: true);

            accrualEntryId = Guid.CreateVersion7();
            await _entries.CreateDraftAsync(connection, tx, accrualEntryId.Value,
                new JournalEntryInput
                {
                    JournalId = journal.Id,
                    BranchId = branchId,
                    EntryDate = settlementDate.ToDateTime(TimeOnly.MinValue),
                    Reference = $"PAYROLL-STL-{settlementId:N}",
                    Description = $"Final settlement accrual / {employeeId}",
                    Lines = lines
                }, userId, EntrySources.Payroll, settlementId, ct);
            await _posting.PostAsync(connection, tx, accrualEntryId.Value, userId, ct);
        }

        // (ب) قيد التصفية بمحدد التسوية: مدين خصومات مستحقة / دائن حساب السلفة أو الجزاء.
        // الطفيفة 1: القائمة كاملة تُعاد للمستدعي (قيد لكل فرع) فيُتتبَّع كلها —
        // لا الأول فقط.
        var clearingEntryIds = await _advances.PostFinalSettlementClearingAsync(
            connection, tx, settlementId, clearedRows, deductionsAccount, userId, ct);

        // (ج) المطالبة (القرار 2): الفائض فوق المستحقات صف سلفة بقيدها أولاً —
        // مدين حساب السلفة / دائن المستحق — فيدخل دورة السلف ويُخصم تلقائياً من
        // أي مرتب لاحق، ويعيد المستحق إلى الصفر (الصافي مقفول عند الصفر أصلاً).
        var claim = Math.Max(0, loansTotal - totalEntitlements);
        Guid? claimAdvanceId = null;
        if (claim > 0)
        {
            var advancesAccount = Need(defaults, PostingKeys.EmployeeAdvances);
            claimAdvanceId = await _advances.CreateSettlementClaimAdvanceAsync(connection, tx, branchId,
                employeeId, claim, settlementDate, advancesAccount, payableAccount, userId, ct);
        }

        // (د) ربط إنهاء الخدمة (القرار 3 — الاثنان معاً في نفس المعاملة):
        // حالة ملف المرتب Terminated بتاريخ الانتهاء (يفحصها المحرك فيستبعد الموظف
        // من الدورات العادية) + Employees.IsActive = false (الملف العام).
        // التحديث upsert — ينشئ الملف إن لم يكن موجوداً داخل المعاملة نفسها.
        await _foundation.UpdateProfileStatusAsync(connection, tx, employeeId,
            PayrollEmployeeStatuses.Terminated, terminationDate, ct);
        await _employees.SetActiveAsync(connection, tx, employeeId, false, userId, ct);

        return (accrualEntryId, clearingEntryIds, claimAdvanceId);
    }

    /// <summary>
    /// صرف التسوية المعتمدة (إجراء مستقل بعد الاعتماد — القرار 4): يعيد استخدام
    /// روتين الصرف من البند 1 (طريقة فرع حقيقية + فحص رصيد مانع + قيد مدين
    /// <c>payroll_payable</c> / دائن حساب الخزينة أو المقاصة + بوابة الشفت) —
    /// ويُسجَّل الصرف في <c>payroll_payments</c> بمرجع التسوية. لا يُصرف إلا
    /// الصافي المعتمد (<c>net_settlement</c> — مقفول عند الصفر أصلاً).
    /// قاعدة شهر الإنهاء (المشكلة 4 + المرحلة 1): قبل الدفع يُفحص وجود دورة
    /// مرحّلة تغطي شهر الإنهاء — فإن وُجدت ولم يُدفع صافي الشهر فيها بعد
    /// يُمنع الصرف برسالة صريحة (ادفع الدورة أولاً)؛ وإن وُجدت ودُفع صافي
    /// الشهر فيها أصلاً يُصرف متبقي التسوية فقط (الصافي المعتمد مطروحاً منه
    /// مكوّن صافي الشهر المخزّن — بدل الإجازات والمكافأة بعد الحجز) بلا
    /// صرف مزدوج لصافي الشهر، وإن لم يتبقَّ شيء يُمنع برسالة الدفع المسبق؛
    /// وإن لم توجد دورة أصلاً فصافي الشهر مشمول في قيد استحقاق التسوية
    /// نفسه فيُدفع الصافي كاملاً بأمان.
    /// </summary>
    public async Task<Guid> PaySettlementAsync(Guid settlementId, string paymentMethodCode,
        ActorContext? actor = null, DateTime? payDate = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        if (actor is not null && !await _permissions.HasAsync(actor,
                ScreenCodes.PayrollFinalSettlement, ActionCodes.Pay, ct))
            throw new ForbiddenException();
        // بلا فاعل: تنفيذ صرف نظامي لا يُفلتر؛ بفاعل: المحجوب غير موجود.
        if (actor is not null) await ResolveSeniorAsync(actor, ct);
        else _seniorContext?.Resolve(true);
        var settlement = await _settlements.GetAsync(settlementId, ct)
            ?? throw new KeyNotFoundException($"Payroll settlement '{settlementId}' was not found.");
        if (settlement.Status != "approved")
            throw new ValidationAppException("validation.payroll_settlement_not_approved");
        if (settlement.PaidAt is not null)
            throw new ValidationAppException("validation.payroll_settlement_already_paid");
        if (settlement.NetSettlement <= 0)
            throw new ValidationAppException("validation.payment_amount_invalid");

        // المشكلة 4 + المرحلة 1 — حارس الدفع المزدوج لصافي شهر الإنهاء مع
        // فتح مسار صرف المتبقي (بدل الإجازات والمكافأة) بعد صرف الشهر.
        var payAmount = settlement.NetSettlement;
        var monthCover = await _runs.FindPostedRunForEmployeeMonthAsync(
            settlement.EmployeeId, settlement.TerminationDate, ct);
        if (monthCover is { NetAmount: > 0 })
        {
            if (monthCover.PaidTotal + 0.005m < monthCover.NetAmount)
                throw new ValidationAppException("validation.payroll_settlement_month_run_unpaid");
            // صافي الشهر صُرف في دورته: لا يُصرف من التسوية إلا ما فوق مكوّنه
            // المخزّن فيها. تسوية قديمة بلا صافي شهر مخزّن ومستحقاتها تفوق
            // بدل الإجازات+المكافأة لا يُعرف مكوّن شهرها — إعادة حساب أولاً.
            if (settlement.NetSalary <= 0 &&
                settlement.TotalEntitlements > settlement.LeavePayment + settlement.GratuityAmount + 0.005m)
                throw new ValidationAppException("validation.payroll_settlement_recalculate_required");
            payAmount = decimal.Round(
                Math.Max(0, settlement.NetSettlement - settlement.NetSalary), 2);
            if (payAmount <= 0)
                throw new ValidationAppException("validation.payroll_settlement_month_already_paid");
        }

        var employee = await _employees.GetAsync(settlement.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        var method = await _paymentPosting.GetBranchMethodAsync(branchId,
                paymentMethodCode.Trim(), ct)
            ?? throw new ValidationAppException("validation.payroll_payment_method_invalid",
                new Dictionary<string, string> { ["method"] = paymentMethodCode });
        var creditAccount = method.IsCashTreasury
            ? method.TreasuryAccountId
            : method.ClearingAccountId ?? method.TreasuryAccountId;
        var payableAccount = await GetPayrollPayableAccountAsync(ct);
        var entryDate = (payDate ?? DateTime.Today).Date;
        var userId = actor?.UserId ?? settlement.ApprovedBy
            ?? throw new InvalidOperationException("Settlement payment requires a user.");
        // عملة الدفعة من عقد الموظف المعتمد الأحدث (نفس مصدر عملة نتائج الدورات)؛
        // وإن لم يوجد عقد فعملة المخطط الافتراضية 'EGP' (0024 — currency DEFAULT 'EGP').
        var currencyCode = (await _foundation.ListContractsAsync(settlement.EmployeeId, ct))
            .Where(c => c.IsApproved && !string.IsNullOrWhiteSpace(c.CurrencyCode))
            .OrderByDescending(c => c.EffectiveFrom)
            .FirstOrDefault()?.CurrencyCode ?? "EGP";

        // فحص الفترة المسبق بتاريخ الصرف قبل أي كتابة (البند 3).
        await _runs.AssertPeriodOpenAsync(DateOnly.FromDateTime(entryDate), branchId, ct);

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // فحص الرصيد مانعاً للخزينة النقدية قبل تسجيل الدفعة (البند 1).
            if (method.IsCashTreasury)
                await _paymentPosting.EnsureTreasuryCoversAsync(connection, tx,
                    method.TreasuryId, branchId, payAmount, ct);

            var paymentId = Guid.CreateVersion7();
            var storedId = await _runs.AddPaymentAsync(connection, tx, new PayrollPayment
            {
                Id = paymentId,
                EmployeeId = settlement.EmployeeId,
                PaymentMethodCode = paymentMethodCode.Trim(),
                Amount = payAmount,
                CurrencyCode = currencyCode,
                Status = "paid",
                TreasuryId = method.TreasuryId,
                PaidAt = entryDate,
                SettlementId = settlementId,
                IdempotencyKey = $"settlement:{settlementId:N}"
            }, ct);
            if (storedId != paymentId)
                throw new ValidationAppException("validation.payroll_settlement_already_paid");

            var entryId = await _paymentPosting.CreatePaymentEntryAsync(connection, tx,
                new PayrollPaymentEntryInput(paymentId, branchId, entryDate,
                    $"PAYROLL-STL-PAY-{settlementId:N}",
                    $"Final settlement payment / {settlement.EmployeeId}",
                    payableAccount, creditAccount, payAmount,
                    method.TreasuryType),
                userId, ct);
            await _runs.SetPaymentJournalAsync(connection, tx, paymentId, entryId, ct);
            await _settlements.MarkPaidAsync(connection, tx, settlementId, entryDate, entryId, ct);
            await tx.CommitAsync(ct);

            if (actor is not null)
                await _audit.WriteAsync(actor, "payroll_final_settlements",
                    settlementId.ToString(), "PAY", new { status = settlement.Status },
                    new { status = "approved", paid = payAmount, net_settlement = settlement.NetSettlement, method = paymentMethodCode }, ct);
            return paymentId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

}
