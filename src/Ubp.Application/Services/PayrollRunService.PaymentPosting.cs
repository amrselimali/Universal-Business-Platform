using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>دورة المرتبات — جزء نواة قيد الصرف. الصنف partial: كل جزء يخص مسؤولية واحدة.</summary>
public sealed partial class PayrollRunService
{
    /// <summary>
    /// نواة الصرف المشتركة (جماعي/فردي) — البند 1:
    /// (أ) التحقق من الطريقة لكل موظف على فرعه؛ (ب) فحص رصيد الخزينة النقدية
    /// مانعاً على إجمالي كل خزينة قبل أي كتابة؛ (ج) ثم في معاملة واحدة:
    /// صف الدفعة + قيد الصرف + تثبيت القيد على الدفعة + رابط <c>payment:{employeeId}</c>.
    /// قيد الصرف مدين <c>payroll_payable</c> فقط — حصة صاحب العمل
    /// (<c>payroll_employer_payable</c>) لا تدخل قيد الصرف إطلاقاً.
    /// المشكلة 12: عند تمرير <c>targetFor</c> يُحدَّث status الدورة داخل المعاملة
    /// نفسها (ذري مع الدفعات) — تعارض النسخة يتراجع بالمعاملة كاملة، فلا دورة
    /// مدفوعة عالقة في Posted أبداً.
    /// </summary>
    private async Task<(int Count, decimal Total)> PostPaymentsAsync(PayrollRun run,
        IReadOnlyList<(Guid EmployeeId, decimal Amount, string CurrencyCode, string IdempotencyKey,
            string MethodCode, Guid? MethodId, decimal TransferFee, Guid? PlanLineId)> toPay,
        DateTime entryDate, Guid userId, int expectedVersion,
        Func<decimal, string>? targetFor, CancellationToken ct)
    {
        var payableAccount = await GetPayrollPayableAccountAsync(ct);
        // عمولة تحويل بلا حساب مصروف مضبوط من شاشة الفحوصات والمخرجات
        // تُرفض قبل أي كتابة — لا حساب مفترض أبداً (0288).
        Guid? feeAccount = null;
        if (toPay.Any(x => x.TransferFee > 0))
        {
            feeAccount = _validationRepo is null
                ? null
                : (await _validationRepo.GetOutputSettingsAsync(ct)).TransferFeeAccountId;
            if (feeAccount is null)
                throw new ValidationAppException(
                    "validation.payroll_transfer_fee_account_required");
        }
        var plans = new List<PaymentPlan>();
        foreach (var (employeeId, amount, currencyCode, idempotencyKey,
                     methodCode, methodId, transferFee, planLineId) in toPay)
        {
            var employee = await _employees.GetAsync(employeeId, ct)
                ?? throw new ValidationAppException("validation.payroll_result_not_found");
            if (employee.BranchId is not { } branchId)
                throw new ValidationAppException("validation.payroll_employee_no_branch",
                    new Dictionary<string, string> { ["employee"] = employee.NameAr });
            // المعرّف أولاً (0314): الكود 'DEFAULT' يتكرر بين الخزائن فيصرف من أول
            // خزينة لا من التي اختارها المستخدم. الكود يبقى للمسار القديم.
            var method = methodId is { } id
                ? await _paymentPosting.GetBranchMethodAsync(branchId, id, ct)
                : await _paymentPosting.GetBranchMethodAsync(branchId, methodCode, ct);
            if (method is null)
                throw new ValidationAppException("validation.payroll_payment_method_invalid",
                    new Dictionary<string, string> { ["method"] = methodCode });
            // نقدي: حساب الخزينة نفسها؛ غير نقدي: حساب المقاصة الخاص بالطريقة،
            // وإن لم يُربط حساب مقاصة فحساب الخزينة (نفس قاعدة سطور السندات).
            var creditAccount = method.IsCashTreasury
                ? method.TreasuryAccountId
                : method.ClearingAccountId ?? method.TreasuryAccountId;
            plans.Add(new PaymentPlan(employeeId, amount, currencyCode, idempotencyKey,
                branchId, method, creditAccount, methodCode, transferFee, planLineId));
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // حارس الصافي داخل المعاملة (تقرير الدورة 2026-12-05 — المشكلة 5):
            // صفوف نتائج الدورة تُقفل بـ FOR UPDATE أولاً، ثم يُحسب المتبقي لكل موظف
            // من الدفعات المسجَّلة *داخل* المعاملة نفسها. بهذا لا تتجاوز دفعتان
            // متزامنتان (جزئية بمبالغ مختلفة، أو جزئية مع صرف جماعي) صافي الموظف:
            // الثانية تنتظر القفل ثم ترى دفعة الأولى فتُقصّ عليها.
            var balances = await _repository.LockPaymentBalancesAsync(connection, tx, run.Id, ct);
            var paidInsideTx = await _repository.SumPaymentsForRunAsync(connection, tx, run.Id, ct);
            var capped = new List<PaymentPlan>(plans.Count);
            foreach (var plan in plans)
            {
                var remaining = Math.Round(balances.GetValueOrDefault(plan.EmployeeId)
                    - paidInsideTx.GetValueOrDefault(plan.EmployeeId), 2,
                    MidpointRounding.AwayFromZero);
                if (remaining <= 0) continue;                  // مدفوع بالكامل — لا دفعة ثانية.
                var amount = Math.Min(plan.Amount, remaining);  // لا يتجاوز الصافي أبداً.
                if (amount <= 0) continue;
                capped.Add(amount == plan.Amount ? plan : plan with { Amount = amount });
            }
            plans = capped;
            if (plans.Count == 0)
            {
                await tx.CommitAsync(ct);
                return (0, 0m);
            }

            // فحص الفترة المسبق في مسار الصرف (فجوة البند 1 — الخطة البند 3): لكل فرع
            // مميز، فحص أن تاريخ الصرف داخل فترة مفتوحة قبل أي كتابة — فشل الفحص
            // يرفض الصرف كاملاً برسالة التحقق المسماة.
            foreach (var branchId in plans.Select(p => p.BranchId).Distinct())
                await _repository.AssertPeriodOpenAsync(DateOnly.FromDateTime(entryDate), branchId, ct);

            // فحص الرصيد مانعاً قبل تسجيل أي دفعة: إجمالي كل خزينة نقدية على حدة.
            foreach (var group in plans
                         .Where(p => p.Method.IsCashTreasury)
                         .GroupBy(p => (p.Method.TreasuryId, p.BranchId)))
                await _paymentPosting.EnsureTreasuryCoversAsync(connection, tx,
                    group.Key.TreasuryId, group.Key.BranchId,
                    group.Sum(p => p.Amount + p.TransferFee), ct);

            var count = 0;
            var total = 0m;
            foreach (var plan in plans)
            {
                var paymentId = Guid.CreateVersion7();
                var storedId = await _repository.AddPaymentAsync(connection, tx, new PayrollPayment
                {
                    Id = paymentId, PayrollRunId = run.Id, EmployeeId = plan.EmployeeId,
                    PaymentMethodCode = plan.MethodCode, Amount = plan.Amount,
                    CurrencyCode = plan.CurrencyCode, Status = "paid",
                    TreasuryId = plan.Method.TreasuryId, PaidAt = entryDate,
                    IdempotencyKey = plan.IdempotencyKey,
                    TransferFee = plan.TransferFee, PaymentPlanLineId = plan.PlanLineId
                }, ct);
                if (storedId != paymentId)
                    continue; // دفعة مسجلة من قبل بنفس مفتاح عدم التكرار — لا قيد ثانٍ.
                var entryId = await _paymentPosting.CreatePaymentEntryAsync(connection, tx,
                    new PayrollPaymentEntryInput(paymentId, plan.BranchId, entryDate,
                        $"PAYROLL-PAY-{run.Id:N}",
                        $"Payroll payment {run.SalaryFrom:yyyy-MM-dd} - {run.SalaryTo:yyyy-MM-dd} / {plan.EmployeeId}",
                        payableAccount, plan.CreditAccountId, plan.Amount,
                        plan.Method.TreasuryType, plan.TransferFee, feeAccount),
                    userId, ct);
                await _repository.SetPaymentJournalAsync(connection, tx, paymentId, entryId, ct);
                await _repository.SaveJournalLinkAsync(connection, tx, run.Id, plan.EmployeeId,
                    entryId, "payment", ct);
                count++;
                total += plan.Amount;
            }

            // المشكلة 12: تحديث الحالة ذرياً مع الدفعات في نفس المعاملة.
            if (targetFor is not null)
            {
                var target = targetFor(total);
                if (!await _repository.UpdateStatusAsync(connection, tx, run.Id,
                        expectedVersion, target, ct))
                    throw new ConflictException("payroll.run.version_conflict");
            }

            await tx.CommitAsync(ct);
            return (count, total);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private sealed record PaymentPlan(Guid EmployeeId, decimal Amount, string CurrencyCode,
        string IdempotencyKey, Guid BranchId, PayrollPaymentMethod Method, Guid CreditAccountId,
        string MethodCode, decimal TransferFee, Guid? PlanLineId);

    private async Task<Guid> GetPayrollPayableAccountAsync(CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        if (!defaults.TryGetValue(PostingKeys.PayrollPayable, out var account))
            throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string>
                {
                    ["key"] = PostingKeys.PayrollPayable, ["module"] = "payroll"
                });
        return account;
    }
}
