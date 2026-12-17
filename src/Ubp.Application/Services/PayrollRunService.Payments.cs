using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>دورة المرتبات — جزء الصرف. الصنف partial: كل جزء يخص مسؤولية واحدة.</summary>
public sealed partial class PayrollRunService
{
    /// <summary>
    /// طرق الدفع الحقيقية لصرف الدورة: اتحاد طرق خزائن فروع موظفي الدورة
    /// (نفس مصدر أزرار نقطة البيع — خزينة + طريقة). الدورة ذات فرع (البند 7)
    /// تُصرف من طرق فرعها وحده؛ والدورة القديمة بلا فرع تُستنتج فروعها من
    /// موظفيها كما قبل؛ والتحقق الخدمي يتم لكل موظف على فرعه عند الصرف.
    /// </summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListRunPaymentMethodsAsync(Guid runId,
        CancellationToken ct = default)
    {
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.BranchId is { } runBranch)
            return await _treasuries.ListBranchMethodsAsync(runBranch, ct);
        var branchIds = (await _repository.ListRunEmployeesAsync(runId, ct))
            .Select(x => x.BranchId)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToList();
        if (branchIds.Count == 0)
        {
            foreach (var result in await _repository.ListResultsAsync(runId, ct))
            {
                var branchId = (await _employees.GetAsync(result.EmployeeId, ct))?.BranchId;
                if (branchId is { } branch && !branchIds.Contains(branch))
                    branchIds.Add(branch);
            }
        }

        var methods = new List<TreasuryMethod>();
        foreach (var branchId in branchIds)
            methods.AddRange(await _treasuries.ListBranchMethodsAsync(branchId, ct));
        return methods;
    }

    /// <summary>صرف الدورة بعد الترحيل، بصلاحية صرف مستقلة وIdempotency لكل موظف (لا تكرار للصرف الجزئي).
    /// المشكلة 3: هدف الإتمام = مجموع الصوافي الموجبة فقط (max(net,0)) — الصافي
    /// السالب مستثنًى من هدف الدفع (لا يُدفع ولا يُحسب مدفوعاً) ويُسجَّل بملاحظة
    /// ظاهرة على الدورة؛ وبدونه كان دفع موظف واحد يقلب الدورة Paid قبل دفع الباقين.
    /// المشكلة 12: تحديث الحالة إلى Paid/PartiallyPaid داخل معاملة الدفعات نفسها
    /// (ذري)، وإصلاح idempotent عند الاستدعاء: دورة مدفوعة بالكامل عالقة في Posted
    /// تُصلَّح حالتها أولاً بدل إرجاع 0 بصمت.</summary>
    public async Task<int> PayRunAsync(Guid runId, string paymentMethodCode, ActorContext? actor = null,
        DateTime? payDate = null, CancellationToken ct = default, Guid? methodId = null)
    {
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        // خطة تقسيم السداد (0288): إن وُجدت سطور خطة للدورة يُصرف بها
        // حصراً (طريقة وعمولة كل سطر كما أُدخلت) ولا تُطلب طريقة جماعية؛
        // وبلا خطة يبقى الصرف الجماعي بطريقة واحدة كما كان.
        var planLines = _validationRepo is null
            ? Array.Empty<PayrollPaymentPlanLine>()
            : await _validationRepo.ListPlanLinesAsync(runId, ct);
        if (planLines.Count == 0 && string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        if (actor is not null)
            await EnsureActionAsync(actor, ActionCodes.Pay, ct);
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.payroll_run_not_posted");

        var results = await _repository.ListResultsAsync(runId, ct);
        var existing = await _repository.ListPaymentsAsync(runId, ct);
        var paidByEmployee = existing
            .GroupBy(x => x.EmployeeId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        // هدف الدفع: الصوافي الموجبة فقط (المشكلة 3).
        var positiveTarget = results.Where(x => x.NetAmount > 0).Sum(x => x.NetAmount);
        var paidTotal = existing.Sum(x => x.Amount);
        var currencyByEmployee = results.ToDictionary(x => x.EmployeeId, x => x.CurrencyCode);
        var paidByPlanLine = existing
            .Where(x => x.PaymentPlanLineId.HasValue)
            .GroupBy(x => x.PaymentPlanLineId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));
        var toPay = planLines.Count > 0
            ? planLines
                .Select(line => (EmployeeId: line.EmployeeId,
                    Amount: line.Amount - paidByPlanLine.GetValueOrDefault(line.Id),
                    CurrencyCode: currencyByEmployee.GetValueOrDefault(line.EmployeeId, ""),
                    IdempotencyKey: $"payroll:{runId:N}:plan:{line.Id:N}",
                    MethodCode: line.MethodCode,
                    MethodId: line.TreasuryMethodId,
                    // العمولة تُحمَّل مرة واحدة مع أول تنفيذ للسطر.
                    TransferFee: paidByPlanLine.GetValueOrDefault(line.Id) > 0
                        ? 0m : line.TransferFee,
                    PlanLineId: (Guid?)line.Id))
                .Where(x => x.Amount > 0 && x.CurrencyCode != "")
                .ToList()
            : results
                .Where(x => x.NetAmount > 0)
                .Select(x => (EmployeeId: x.EmployeeId,
                    Amount: x.NetAmount - paidByEmployee.GetValueOrDefault(x.EmployeeId),
                    CurrencyCode: x.CurrencyCode,
                    IdempotencyKey: $"payroll:{runId:N}:{x.EmployeeId:N}",
                    MethodCode: paymentMethodCode.Trim(), MethodId: methodId,
                    TransferFee: 0m,
                    PlanLineId: (Guid?)null))
                .Where(x => x.Amount > 0)
                .ToList();
        if (toPay.Count == 0)
        {
            // إصلاح idempotent (المشكلة 12): دورة مدفوعة بالكامل عالقة في Posted/
            // PartiallyPaid (فشل تحديث حالة سابق) تُصلَّح حالتها هنا بدل إرجاع 0.
            if (results.Count > 0 && paidTotal + 0.005m >= positiveTarget
                && run.Status != PayrollRunStatuses.Paid)
            {
                var current = await _repository.GetAsync(runId, ct) ?? run;
                if (!await _repository.UpdateStatusAsync(runId, current.Version,
                        PayrollRunStatuses.Paid, ct))
                    throw new ConflictException("payroll.run.version_conflict");
                if (actor is not null)
                    await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "PAY",
                        new { status = run.Status },
                        new { status = PayrollRunStatuses.Paid, amount = paidTotal, count = 0,
                            repair = "stuck-posted-to-paid" }, ct);
            }
            return 0;
        }

        await EnsureNegativeNetIssueAsync(runId, results, ct);

        var userId = actor?.UserId ?? run.CreatedBy
            ?? throw new InvalidOperationException("Payroll payment requires a user (actor or run creator).");
        var entryDate = (payDate ?? DateTime.Today).Date;
        var (count, paidNow) = await PostPaymentsAsync(run, toPay,
            entryDate, userId, run.Version,
            now => paidTotal + now + 0.005m >= positiveTarget
                ? PayrollRunStatuses.Paid
                : PayrollRunStatuses.PartiallyPaid, ct);

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_runs", runId.ToString(), "PAY",
                new { status = run.Status },
                new { status = paidTotal + paidNow + 0.005m >= positiveTarget
                        ? PayrollRunStatuses.Paid : PayrollRunStatuses.PartiallyPaid,
                    amount = paidTotal + paidNow, count }, ct);
        return count;
    }

    /// <summary>ملاحظة ظاهرة (المشكلة 3): موظفون بصافٍ سالب/صفر مستثنون من هدف
    /// الدفع — ملاحظة تحذير واحدة على الدورة (بلا تكرار) بعدد المشمولين ومجموع صوافيهم.</summary>
    private async Task EnsureNegativeNetIssueAsync(Guid runId, IReadOnlyList<PayrollResult> results,
        CancellationToken ct)
    {
        var excluded = results.Where(x => x.NetAmount <= 0).ToList();
        if (excluded.Count == 0) return;
        var issues = await _repository.ListIssuesAsync(runId, ct);
        if (issues.Any(x => x.Code == "PAYROLL_NEGATIVE_NET_EXCLUDED")) return;
        await _repository.AddIssueAsync(new PayrollRunIssue
        {
            PayrollRunId = runId,
            Severity = PayrollIssueSeverities.Warning,
            Code = "PAYROLL_NEGATIVE_NET_EXCLUDED",
            Message = $"يوجد {excluded.Count} موظف صافيه صفر أو سالب " +
                $"(مجموع صوافيهم {excluded.Sum(x => x.NetAmount):0.00})، " +
                "فهم مستثنون من هدف الدفع: لا يُصرف لهم ولا يُحسبون مدفوعين. " +
                "راجع خصوماتهم قبل إغلاق الدورة.",
            MessageEn = $"There are {excluded.Count} employee(s) with zero " +
                $"or negative net pay (total {excluded.Sum(x => x.NetAmount):0.00}), " +
                "so they are excluded from the payment target: they are not " +
                "paid and do not count as paid. Review their deductions " +
                "before closing the run."
        }, ct);
    }


    /// <summary>صرف جزئي لموظف واحد مع Idempotency (PAY-039): لا يتكرر الطلب نفسه ولا يتجاوز المتبقي.
    /// المشكلة 3: هدف الإتمام = مجموع الصوافي الموجبة فقط؛ والصافي غير الموجب لا
    /// يُدفع أصلاً (رسالة صريحة) ولا يُحسب مدفوعاً. طفيفة 11: تُعاد القيمة
    /// المدفوعة فعلاً (paidNow) لا المطلوبة — دفعة مكررة متخطاة تعيد 0 وتُسجَّل 0.
    /// المشكلة 12: تحديث الحالة داخل معاملة الدفعات نفسها، ونتيجته لا تُتجاهل أبداً
    /// (تعارض النسخة يتراجع بالمعاملة كاملة بدل ترك حالة قديمة بصمت).</summary>
    public async Task<decimal> PayEmployeeAsync(Guid runId, Guid employeeId, string paymentMethodCode,
        decimal amount, ActorContext? actor = null, DateTime? payDate = null,
        CancellationToken ct = default, Guid? methodId = null)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        var run = await _repository.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (actor is not null) await EnsureActionAsync(actor, ActionCodes.Pay, ct);
        if (run.Status is not (PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid))
            throw new ValidationAppException("validation.payroll_run_not_posted");

        var result = await _repository.GetResultAsync(runId, employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        // الصافي غير الموجب لا يُدفع ولا يُحسب مدفوعاً (المشكلة 3).
        if (result.NetAmount <= 0)
            throw new ValidationAppException("validation.payroll_net_not_payable");
        var payments = await _repository.ListPaymentsAsync(runId, ct);
        var alreadyPaid = payments.Where(x => x.EmployeeId == employeeId).Sum(x => x.Amount);
        var remaining = result.NetAmount - alreadyPaid;
        if (remaining <= 0) throw new ValidationAppException("validation.payroll_already_paid");

        var toPay = amount <= 0 ? remaining : Math.Min(amount, remaining);
        if (toPay <= 0) throw new ValidationAppException("validation.payment_amount_invalid");

        var userId = actor?.UserId ?? run.CreatedBy
            ?? throw new InvalidOperationException("Payroll payment requires a user (actor or run creator).");
        var entryDate = (payDate ?? DateTime.Today).Date;
        var methodCode = paymentMethodCode.Trim();
        var positiveTarget = (await _repository.ListResultsAsync(runId, ct))
            .Where(x => x.NetAmount > 0).Sum(x => x.NetAmount);
        var priorPaid = payments.Sum(x => x.Amount);
        var (_, paidNow) = await PostPaymentsAsync(run,
            new[] { (EmployeeId: employeeId, Amount: toPay, CurrencyCode: result.CurrencyCode,
                IdempotencyKey: $"payroll:{runId:N}:{employeeId:N}:{methodCode}:{toPay:0.##}",
                MethodCode: methodCode, MethodId: methodId, TransferFee: 0m,
                PlanLineId: (Guid?)null) },
            entryDate, userId, run.Version,
            now => priorPaid + now + 0.005m >= positiveTarget
                ? PayrollRunStatuses.Paid
                : PayrollRunStatuses.PartiallyPaid, ct);

        if (actor is not null)
            await _audit.WriteAsync(actor, "payroll_payments", employeeId.ToString(), "PAY",
                null, new { run_id = runId, employee_id = employeeId, amount = paidNow,
                    requested = toPay, method = paymentMethodCode,
                    status = priorPaid + paidNow + 0.005m >= positiveTarget
                        ? PayrollRunStatuses.Paid : PayrollRunStatuses.PartiallyPaid }, ct);
        return paidNow;
    }
}
