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

    public PayrollPaymentPlanService(IPayrollValidationRepository repo,
        IPayrollRunRepository runs, PermissionService permissions,
        PayrollAuditWriter audit, IPayrollFoundationRepository? foundation = null)
    {
        _repo = repo; _runs = runs; _permissions = permissions; _audit = audit;
        _foundation = foundation;
    }

    public Task<IReadOnlyList<PayrollPaymentPlanLine>> ListAsync(Guid runId,
        CancellationToken ct = default) => _repo.ListPlanLinesAsync(runId, ct);

    public async Task<Guid> SaveAsync(PayrollPaymentPlanLine line, ActorContext actor,
        CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Edit, ct)
            && !await _permissions.HasAsync(actor, ScreenCodes.PayrollRuns,
                ActionCodes.Pay, ct))
            throw new ForbiddenException();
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
                .Select(setting => (setting.PaymentMethodCode.Trim(), setting.TreasuryMethodId,
                    Amount: Math.Round(
                    setting.Amount ?? net * (setting.Percentage ?? 0) / 100m, 2,
                    MidpointRounding.AwayFromZero)))
                .Where(line => line.Amount > 0)
                .ToList();
            var total = lines.Sum(line => line.Amount);
            if (Math.Abs(total - net) > 0.005m)
            {
                outcome.Mismatches.Add(new PayrollPaymentPlanFillMismatch(
                    result.EmployeeCode ?? "", result.EmployeeName ?? "", net, total));
                continue;
            }

            foreach (var line in lines)
            {
                await _repo.SavePlanLineAsync(new PayrollPaymentPlanLine
                {
                    PayrollRunId = runId, EmployeeId = result.EmployeeId,
                    MethodCode = line.Item1, TreasuryMethodId = line.TreasuryMethodId,
                    Amount = line.Amount, TransferFee = 0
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
