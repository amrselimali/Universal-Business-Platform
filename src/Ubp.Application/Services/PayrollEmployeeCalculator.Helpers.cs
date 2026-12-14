using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء من PayrollEmployeeCalculator — الدوال المساعدة النقية (تقسيم لسقف 300 سطر).</summary>
public sealed partial class PayrollEmployeeCalculator
{
    /// <summary>حصة الشركة من بند متحمَّل وفق قاعدته (كلي/نسبة/مبلغ) وبحد أقصى اختياري.</summary>
    private static decimal ApplyShoulder(decimal amount, Guid itemId, PayrollEmployeeCalculationInput input)
    {
        if (input.GrossUpRules is null || !input.GrossUpRules.TryGetValue(itemId, out var rule))
            return amount;
        var share = rule.ShoulderType.ToUpperInvariant() switch
        {
            PayrollGrossUpShoulders.Percent => amount * (rule.ShoulderValue ?? 0m),
            PayrollGrossUpShoulders.Amount => Math.Min(amount, rule.ShoulderValue ?? amount),
            _ => amount
        };
        if (rule.MaxAmount is { } max) share = Math.Min(share, max);
        return Math.Max(0, decimal.Round(share, 2, MidpointRounding.AwayFromZero));
    }

    private static Dictionary<string, decimal> BuildItemInputs(PayrollEmployeeCalculationInput input)
    {
        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in input.Inputs) values[pair.Key] = pair.Value;
        values["BASE"] = values.TryGetValue("BASE", out var baseValue) ? baseValue : input.ContractGross;
        values["GROSS"] = values.TryGetValue("GROSS", out var grossValue) ? grossValue : input.ContractGross;
        values["CONTRACT_GROSS"] = input.ContractGross;
        // أساس «الراتب التأميني» لبنود النسبة/المعادلات = مجموع البنود الثابتة
        // المفعّلة الخاضعة للتأمين عند توفره (المرحلة 1 — كان يقع على كامل
        // إجمالي العقد لأن ContractInsurable فارغ في مسار البنود اليدوية).
        values["INSURABLE"] = input.InsurableFixedAmount
            ?? input.ContractInsurable ?? input.ContractGross;
        values["DEPENDENTS"] = Math.Max(0, input.Dependents);
        values["NON_WORKING_WIVES"] = Math.Max(0, input.NonWorkingWives);
        values["MEMBER_COUNT"] = Math.Max(0, input.Dependents) + Math.Max(0, input.NonWorkingWives);
        return values;
    }

    private static Dictionary<string, decimal> BuildConditionVariables(PayrollEmployeeCalculationInput input,
        decimal gross, decimal taxable, decimal insurable)
    {
        var values = BuildItemInputs(input);
        values["GROSS"] = gross;
        values["BASIC"] = input.ContractGross;
        values["TAXABLE"] = taxable;
        values["INSURABLE"] = insurable;
        values["TAXABLE_INCOME"] = taxable;
        values["NATIONALITY_EG"] =
            string.Equals(input.NationalityCode, "EG", StringComparison.OrdinalIgnoreCase) ? 1m : 0m;
        return values;
    }
}
