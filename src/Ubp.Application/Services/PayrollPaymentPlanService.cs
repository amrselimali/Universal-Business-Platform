using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// المرحلة 3 (0288) — خطة تقسيم طرق سداد الدورة لكل موظف: سطور بمبلغ
/// وطريقة محددة صراحة (لا تُفترض طريقة أبداً) وعمولة تحويل مدخلة من
/// الشاشة تدخل الصرف والقيد عند تنفيذ الصرف الجماعي. مجموع سطور
/// الموظف لا يتجاوز صافيه في الدورة.
/// </summary>
public sealed class PayrollPaymentPlanService
{
    private readonly IPayrollValidationRepository _repo;
    private readonly IPayrollRunRepository _runs;
    private readonly PermissionService _permissions;
    private readonly PayrollAuditWriter _audit;
    // إعدادات سداد الموظفين — اختياري حتى لا تنكسر المنشئات القائمة.
    private readonly IPayrollFoundationRepository? _foundation;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly IEmployeeRepository? _employees;
    private readonly SeniorVisibilityContext _seniorContext;

    public PayrollPaymentPlanService(IPayrollValidationRepository repo,
        IPayrollRunRepository runs, PermissionService permissions,
        PayrollAuditWriter audit, IPayrollFoundationRepository? foundation = null,
        SeniorVisibilityGuard? seniorGuard = null, IEmployeeRepository? employees = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _repo = repo; _runs = runs; _permissions = permissions; _audit = audit;
        _foundation = foundation;
        _seniorGuard = seniorGuard; _employees = employees;
        _seniorContext = seniorContext ?? new SeniorVisibilityContext();
    }

    /// <summary>
    /// سطور الخطة للعرض: اسم/كود المحجوب مقنّعان ومبالغه باقية حتى
    /// يطابق مجموع الخطة الصرف الفعلي (0326).
    /// </summary>
    public async Task<IReadOnlyList<PayrollPaymentPlanLine>> ListAsync(Guid runId,
        CancellationToken ct = default)
    {
        var lines = await _repo.ListPlanLinesAsync(runId, ct);
        var hidden = await PayrollSeniorVisibility.HiddenIdsAsync(_employees,
            _seniorContext.CanViewSeniorManagement, ct);
        if (hidden.Count == 0) return lines;
        foreach (var line in lines.Where(l => hidden.Contains(l.EmployeeId)))
        {
            line.EmployeeNameAr = SeniorVisibilityGuard.MaskedNameAr;
            line.EmployeeCode = SeniorVisibilityGuard.MaskedNameAr;
            line.AccountReference = null;
        }
        return lines;
    }

    public async Task<Guid> SaveAsync(PayrollPaymentPlanLine line, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Pay, ct))
            throw new ForbiddenException();
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, line.EmployeeId, ct);
        if (string.IsNullOrWhiteSpace(line.MethodCode) || line.Amount <= 0
            || line.TransferFee < 0)
            throw new ValidationAppException("validation.payroll_payment_plan_line");
        var run = await _runs.GetAsync(line.PayrollRunId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Status is PayrollRunStatuses.Paid or PayrollRunStatuses.Closed
            or PayrollRunStatuses.Cancelled)
            throw new ValidationAppException("validation.payroll_payment_plan_locked");
        var result = await _runs.GetResultAsync(line.PayrollRunId, line.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        var others = (await _repo.ListPlanLinesAsync(line.PayrollRunId, ct))
            .Where(x => x.EmployeeId == line.EmployeeId && x.Id != line.Id)
            .Sum(x => x.Amount);
        if (others + line.Amount > Math.Max(result.NetAmount, 0) + 0.005m)
            throw new ValidationAppException("validation.payroll_payment_plan_exceeds_net",
                new Dictionary<string, string>
                {
                    ["net"] = result.NetAmount.ToString("0.00"),
                    ["planned"] = (others + line.Amount).ToString("0.00")
                });
        line.MethodCode = line.MethodCode.Trim();
        line.AccountReference = string.IsNullOrWhiteSpace(line.AccountReference) ? null : line.AccountReference.Trim();
        var id = await _repo.SavePlanLineAsync(line, actor.UserId, ct);
        await _audit.WriteAsync(actor, "payroll_payment_plan_lines", id.ToString(),
            "SAVE", null, new { line.PayrollRunId, line.EmployeeId, line.MethodCode,
                line.Amount, line.TransferFee }, ct);
        return id;
    }

    public async Task DeleteAsync(Guid id, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Pay, ct))
            throw new ForbiddenException();
        await _repo.DeletePlanLineAsync(id, ct);
        await _audit.WriteAsync(actor, "payroll_payment_plan_lines", id.ToString(),
            "DELETE", null, null, ct);
    }

    /// <summary>
    /// «تعبئة من إعدادات السداد» (0309): يقرأ إعدادات السداد السارية لكل موظف في الدورة
    /// على تاريخ نهاية فترة المرتب ويولّد سطور الخطة (طريقة، مبلغ، عمولة صفر).
    /// الموظف الذي مجموع إعداداته لا يساوي صافي الموجب لا يُعبَّأ ويُعرض فرقه،
    /// والموظف الذي له سطور خطة بالفعل لا تُمسّ سطوره.
    /// </summary>
    public async Task<PayrollPaymentPlanFillResult> AutoFillAsync(ActorContext actor,
        Guid runId, CancellationToken ct = default)
    {
        if (_foundation is null)
            throw new ValidationAppException("validation.payroll_payment_settings_unavailable");
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns, ActionCodes.Pay, ct))
            throw new ForbiddenException();
        var run = await _runs.GetAsync(runId, ct)
            ?? throw new KeyNotFoundException("Payroll run was not found.");
        if (run.Status is PayrollRunStatuses.Paid or PayrollRunStatuses.Closed
            or PayrollRunStatuses.Cancelled)
            throw new ValidationAppException("validation.payroll_payment_plan_locked");

        var results = await _runs.ListResultsAsync(runId, ct);
        var planned = (await _repo.ListPlanLinesAsync(runId, ct))
            .GroupBy(line => line.EmployeeId)
            .ToDictionary(group => group.Key, group => group.Sum(line => line.Amount));
        var settings = (await _foundation.ListPaymentSettingsForEmployeesAsync(
                results.Select(result => result.EmployeeId).ToList(), run.SalaryTo, ct))
            .GroupBy(setting => setting.EmployeeId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var outcome = new PayrollPaymentPlanFillResult();
        foreach (var result in results)
        {
            var net = Math.Max(result.NetAmount, 0);
            if (net <= 0) continue;
            if (planned.ContainsKey(result.EmployeeId)) { outcome.SkippedAlreadyPlanned++; continue; }
            if (!settings.TryGetValue(result.EmployeeId, out var employeeSettings)
                || employeeSettings.Count == 0) { outcome.SkippedNoSettings++; continue; }

            var lines = employeeSettings
                .Select(setting => (setting.PaymentMethodCode.Trim(), setting.TreasuryMethodId, setting.AccountReference,
                    Amount: Math.Round(
                    setting.Amount ?? net * (setting.Percentage ?? 0) / 100m, 2,
                    MidpointRounding.AwayFromZero)))
                .Where(line => line.Amount > 0)
                .ToList();
            var total = lines.Sum(line => line.Amount);
            if (Math.Abs(total - net) > 0.005m)
            {
                // فرق محجوب: الاسم/الكود مقنّعان بلا صلاحية (0326).
                var hidden = await PayrollSeniorVisibility.HiddenIdsAsync(_employees,
                    _seniorContext.CanViewSeniorManagement, ct);
                var masked = hidden.Contains(result.EmployeeId);
                outcome.Mismatches.Add(new PayrollPaymentPlanFillMismatch(
                    masked ? SeniorVisibilityGuard.MaskedNameAr : result.EmployeeCode ?? "",
                    masked ? SeniorVisibilityGuard.MaskedNameAr : result.EmployeeName ?? "",
                    net, total));
                continue;
            }

            foreach (var line in lines)
            {
                await _repo.SavePlanLineAsync(new PayrollPaymentPlanLine
                {
                    PayrollRunId = runId, EmployeeId = result.EmployeeId,
                    MethodCode = line.Item1, TreasuryMethodId = line.TreasuryMethodId,
                    Amount = line.Amount, TransferFee = 0, AccountReference = line.AccountReference
                }, actor.UserId, ct);
                outcome.LinesAdded++;
            }
            outcome.FilledEmployees++;
        }

        await _audit.WriteAsync(actor, "payroll_payment_plan_lines", runId.ToString(), "AUTOFILL",
            null, new
            {
                outcome.FilledEmployees, outcome.LinesAdded, outcome.SkippedNoSettings,
                outcome.SkippedAlreadyPlanned, Mismatches = outcome.Mismatches.Count
            }, ct);
        return outcome;
    }
}
