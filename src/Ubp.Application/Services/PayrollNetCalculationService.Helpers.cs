using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed partial class PayrollNetCalculationService
{
    private async Task<PayrollCalculationBreakdown?> LoadOriginalAsync(Guid runId, Guid employeeId,
        CancellationToken ct, List<string> notes)
    {
        var result = (await _runs.ListResultsAsync(runId, ct)).FirstOrDefault(x => x.EmployeeId == employeeId);
        if (result is null)
        {
            notes.Add("ORIGINAL_RESULT_NOT_FOUND");
            return null;
        }
        var details = await _runs.ListResultDetailsAsync(result.Id, ct);
        return new PayrollCalculationBreakdown
        {
            EmployeeId = employeeId,
            CurrencyCode = result.CurrencyCode,
            GrossAmount = result.GrossAmount,
            DeductionsAmount = result.DeductionsAmount,
            NetAmount = result.NetAmount,
            Lines = details.Select(d => new PayrollCalculationLine
            {
                Code = d.ItemCode, NameAr = d.ItemCode, Amount = d.Amount,
                FormulaCode = d.FormulaReference, Kind = PayrollLineKinds.Informational
            }).ToArray()
        };
    }

    private static IReadOnlyList<PayrollSimulationDifference> BuildDifferences(
        PayrollCalculationBreakdown original, PayrollCalculationBreakdown simulated)
    {
        var originalByCode = original.Lines
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.OrdinalIgnoreCase);
        var simulatedByCode = simulated.Lines
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.OrdinalIgnoreCase);

        var rows = new List<PayrollSimulationDifference>();
        void Add(string code, decimal before, decimal after) =>
            rows.Add(new PayrollSimulationDifference { Code = code, Original = before, Simulated = after });

        Add("GROSS", original.GrossAmount, simulated.GrossAmount);
        Add("DEDUCTIONS", original.DeductionsAmount, simulated.DeductionsAmount);
        Add("NET", original.NetAmount, simulated.NetAmount);

        foreach (var code in originalByCode.Keys.Concat(simulatedByCode.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(c => c is not ("EMPLOYER_COST" or "TAX_CREDIT_CARRIED")))
        {
            Add(code, originalByCode.GetValueOrDefault(code), simulatedByCode.GetValueOrDefault(code));
        }
        return rows.OrderBy(x => x.Code).ToArray();
    }

    /// <summary>
    /// حلّ ضريبة موظف واحد من معاملته (نفس قواعد الدورة): كود معاملة غير موجود أو
    /// سياسة معاملة مفقودة ← رفض صريح باسم الموظف؛ كود فارغ ← سياسة الشركة السارية.
    /// </summary>
    private async Task<(PayrollTaxPolicy? Policy, PayrollTaxTreatment? Treatment,
        Guid? PolicyId, Guid? TreatmentId)> ResolveEmployeeTaxAsync(Employee employee,
        PayrollEmployeeProfile? profile, DateOnly asOf, CancellationToken ct,
        DateOnly? periodEnd = null)
    {
        var code = profile?.TaxTreatmentCode?.Trim();
        if (string.IsNullOrWhiteSpace(code))
            return (await _statutory.GetTaxPolicyAsync(asOf, ct), null, null, null);
        var treatment = await _statutory.GetTaxTreatmentAsync(code, ct)
            ?? throw new InvalidOperationException(
                $"PAYROLL_TAX_TREATMENT_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                $"has unknown tax treatment '{code}'.");
        // المرحلة 1 (كما في الدورة): معاملة معطّلة أو سريانها بعد نهاية فترة
        // المحاكاة لا تسري — سياسة الشركة ورصيدها بدلاً منها.
        if (!treatment.IsActive ||
            (profile?.TaxTreatmentEffectiveFrom is { } effectiveFrom &&
             effectiveFrom > (periodEnd ?? asOf)))
            return (await _statutory.GetTaxPolicyAsync(asOf, ct), null, null, null);
        if (treatment.CalculationMethod == PayrollTaxTreatmentMethods.Brackets)
        {
            var policy = await _statutory.GetTaxPolicyByCodeAsync(
                    treatment.TaxPolicyCode!.Trim(), asOf, ct)
                ?? throw new InvalidOperationException(
                    $"PAYROLL_TAX_POLICY_NOT_FOUND: employee {employee.NameAr} ({employee.Code}) " +
                    $"treatment '{code}' points to missing tax policy '{treatment.TaxPolicyCode}'.");
            // علم التقريب يُثريه المستودع هنا لأن قراءة السياسة بالكود لا تحمله بعد.
            policy.RoundDownTo10 = await _statutory.GetTaxPolicyRoundDownTo10Async(policy.Id, ct);
            return (policy, treatment, policy.Id, treatment.Id);
        }
        return (null, treatment, null, treatment.Id);
    }
}
