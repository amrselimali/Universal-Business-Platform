using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollNetCalculationService
{
    /// <summary>
    /// يحفظ السيناريو كمرجع مع المستخدم والوقت والإعدادات المستخدمة (بند 14.2) —
    /// بلا ترحيل وبلا أي تأثير على النتائج المعتمدة أو الأرصدة.
    /// </summary>
    public async Task<Guid> SaveScenarioAsync(PayrollSimulationRequest request,
        PayrollSimulationResult result, Ubp.Core.Security.ActorContext actor, CancellationToken ct = default)
    {
        await PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, request.EmployeeId, ct);
        var companyId = await _statutory.GetCompanyIdAsync(ct);
        var overrides = new List<PayrollSimulationOverrideInput>();
        if (request.ContractGrossOverride is { } gross)
            overrides.Add(new PayrollSimulationOverrideInput("CONTRACT_GROSS", null,
                gross.ToString("0.00"), "temporary-simulation"));
        if (request.DeductionOverride is { } deduction)
            overrides.Add(new PayrollSimulationOverrideInput("DEDUCTIONS", null,
                deduction.ToString("0.00"), "temporary-simulation"));
        if (request.ItemOverrides is not null)
            foreach (var pair in request.ItemOverrides)
                overrides.Add(new PayrollSimulationOverrideInput(pair.Key, null,
                    pair.Value.ToString("0.00"), "item-override"));

        var breakdown = result.Breakdown;
        var components = new List<PayrollSimulationResultInput>
        {
            new("GROSS", breakdown.GrossAmount), new("DEDUCTIONS", breakdown.DeductionsAmount),
            new("TAX", breakdown.TaxCurrent), new("INSURANCE", breakdown.EmployeeInsurance),
            new("HEALTH_INSURANCE", breakdown.EmployeeHealthInsurance), new("NET", breakdown.NetAmount),
            new("EMPLOYER_COST", breakdown.EmployerCost)
        };

        return await _simulations.SaveAsync(companyId, new PayrollSimulationSave
        {
            EmployeeId = request.EmployeeId,
            RunId = request.RunId,
            SimulationType = request.Mode.ToUpperInvariant() switch
            {
                "HISTORICAL" => "HISTORICAL",
                "TEMPORARY" => "TEMPORARY",
                _ => "CURRENT"
            },
            OriginalNet = result.Original?.NetAmount,
            SimulatedNet = breakdown.NetAmount,
            ChangedBy = actor.UserId,
            Overrides = overrides,
            Results = components
        }, ct);
    }

    public Task<IReadOnlyList<PayrollSimulationSummary>> ListScenariosAsync(Guid? employeeId,
        CancellationToken ct = default) => _simulations.ListAsync(employeeId, ct);
}
