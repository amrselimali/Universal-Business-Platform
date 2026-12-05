using System.Text.Json;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

public sealed class PayrollConfigurationValidationService
{
    public IReadOnlyList<string> ValidateFieldSettings(IReadOnlyCollection<PayrollEmployeeFieldSetting> settings)
    {
        var errors = new List<string>();
        foreach (var setting in settings)
        {
            if (string.IsNullOrWhiteSpace(setting.FieldCode))
                errors.Add("Employee field code is required.");
            if (!setting.IsVisible && setting.IsRequired)
                errors.Add($"Field '{setting.FieldCode}' cannot be hidden and required.");
            if (setting.EffectiveTo is not null && setting.EffectiveTo < setting.EffectiveFrom)
                errors.Add($"Field '{setting.FieldCode}' has an invalid effective range.");
        }
        errors.AddRange(FindOverlaps(settings, x => x.FieldCode, "Employee field"));
        return errors;
    }

    public IReadOnlyList<string> ValidateContracts(IReadOnlyCollection<PayrollEmployeeContract> contracts)
    {
        var errors = new List<string>();
        foreach (var contract in contracts)
        {
            if (string.IsNullOrWhiteSpace(contract.CurrencyCode))
                errors.Add($"Contract '{contract.Id}' requires a currency.");
            if (contract.GrossSalary < 0 || contract.InsurableSalary < 0)
                errors.Add($"Contract '{contract.Id}' contains a negative salary.");
            if (contract.EffectiveTo is not null && contract.EffectiveTo < contract.EffectiveFrom)
                errors.Add($"Contract '{contract.Id}' has an invalid effective range.");
        }
        errors.AddRange(FindOverlaps(contracts, x => x.EmployeeId, "Employee contract"));
        return errors;
    }

    public IReadOnlyList<string> ValidateCostCenterAllocations(
        IReadOnlyCollection<PayrollCostCenterAllocation> allocations)
    {
        var errors = new List<string>();
        foreach (var group in allocations.GroupBy(x => new { x.EmployeeId, x.EffectiveFrom }))
        {
            var total = group.Sum(x => x.AllocationPercent);
            if (total != 100m)
                errors.Add($"Cost-center allocation for employee '{group.Key.EmployeeId}' at {group.Key.EffectiveFrom} must equal 100%; actual {total}%." );
        }
        return errors;
    }

    public IReadOnlyList<string> ValidateDistributionRule(PayrollDistributionRule rule)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rule.Code))
            errors.Add("Distribution rule code is required.");
        if (string.IsNullOrWhiteSpace(rule.NameAr))
            errors.Add("Distribution rule Arabic name is required.");
        if (!PayrollDistributionMethods.IsValid(rule.Method))
        {
            errors.Add($"Distribution rule method '{rule.Method}' is not one of: " +
                string.Join(", ", PayrollDistributionMethods.All) + ".");
            return errors;
        }

        JsonElement paramsJson;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rule.Params) ? "{}" : rule.Params);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("Distribution rule params must be a JSON object.");
                return errors;
            }
            paramsJson = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            errors.Add("Distribution rule params must be valid JSON.");
            return errors;
        }

        switch (rule.Method)
        {
            case PayrollDistributionMethods.Percentage:
                if (!TryGetDecimal(paramsJson, "percent", out var percent))
                    errors.Add("Percentage rule requires a numeric 'percent' parameter.");
                else if (percent < 0m || percent > 100m)
                    errors.Add($"Percentage rule 'percent' must be between 0 and 100; actual {percent}.");
                break;
            case PayrollDistributionMethods.Fixed:
                if (!TryGetDecimal(paramsJson, "amount", out var amount))
                    errors.Add("Fixed rule requires a numeric 'amount' parameter.");
                else if (amount <= 0m)
                    errors.Add($"Fixed rule 'amount' must be positive; actual {amount}.");
                break;
            case PayrollDistributionMethods.Formula:
                if (!paramsJson.TryGetProperty("expression", out var expressionElement) ||
                    expressionElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(expressionElement.GetString()))
                {
                    errors.Add("Formula rule requires a non-empty 'expression' parameter.");
                }
                else
                {
                    errors.AddRange(ValidateDistributionFormula(expressionElement.GetString()!));
                }
                break;
            default:
                // direct / equal / ignore: لا بارامترات مطلوبة.
                break;
        }
        return errors;
    }

    /// <summary>تحقق معادلة قاعدة توزيع بالمدقق القائم: المتغير المعروف الوحيد
    /// SOURCE_VALUE (قيمة الحركة الأصلية) + إثبات قابلية تحليل النص بالمقيّم.</summary>
    private static IReadOnlyList<string> ValidateDistributionFormula(string expression)
    {
        var errors = new List<string>();
        var formulaService = new PayrollFormulaService();
        var result = formulaService.Validate(
            new[] { new PayrollFormula { Code = "DISTRIBUTION_RULE", Expression = expression } },
            new[] { "SOURCE_VALUE" });
        errors.AddRange(result.Errors);
        if (errors.Count > 0)
            return errors;

        // إثبات التحليل النحوي فقط: قيم استكشافية مختلفة؛ قسمة على صفر مع قيمة
        // استكشافية لا تعني خطأ نحوياً (قد تكون صحيحة لقيم تشغيل أخرى) فتُقبل.
        var evaluator = new PayrollExpressionEvaluator();
        var parsed = false;
        foreach (var probe in new[] { 1m, 100m, 0.5m })
        {
            try
            {
                evaluator.Evaluate(expression,
                    new Dictionary<string, decimal> { ["SOURCE_VALUE"] = probe });
                parsed = true;
                break;
            }
            catch (DivideByZeroException) { parsed = true; break; }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or ArgumentException)
            {
                // جرّب القيمة الاستكشافية التالية قبل الحكم.
            }
        }
        if (!parsed)
            errors.Add("Formula rule 'expression' cannot be parsed.");
        return errors;
    }

    private static bool TryGetDecimal(JsonElement obj, string property, out decimal value)
    {
        value = 0m;
        return obj.TryGetProperty(property, out var element) &&
            element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value);
    }

    public IReadOnlyList<string> ValidatePaymentSettings(
        IReadOnlyCollection<PayrollPaymentSetting> settings)
    {
        var errors = new List<string>();
        foreach (var group in settings.GroupBy(x => new { x.EmployeeId, x.EffectiveFrom }))
        {
            var hasAmounts = group.Any(x => x.Amount is not null);
            var hasPercentages = group.Any(x => x.Percentage is not null);
            if (hasAmounts && hasPercentages)
                errors.Add($"Payment settings for employee '{group.Key.EmployeeId}' cannot mix amounts and percentages.");
            if (hasPercentages && group.Sum(x => x.Percentage ?? 0) != 100m)
                errors.Add($"Payment percentages for employee '{group.Key.EmployeeId}' must equal 100%.");
            if (group.Any(x => x.Amount < 0 || x.Percentage is < 0 or > 100))
                errors.Add($"Payment settings for employee '{group.Key.EmployeeId}' contain an invalid value.");
        }
        return errors;
    }

    private static IReadOnlyList<string> FindOverlaps<T>(IEnumerable<T> values,
        Func<T, object> keySelector, string description) where T : class
    {
        var errors = new List<string>();
        var items = values.ToList();
        foreach (var group in items.GroupBy(keySelector))
        {
            for (var i = 0; i < group.Count(); i++)
            for (var j = i + 1; j < group.Count(); j++)
            {
                var left = group.ElementAt(i);
                var right = group.ElementAt(j);
                var leftFrom = (DateOnly)left.GetType().GetProperty("EffectiveFrom")!.GetValue(left)!;
                var leftTo = (DateOnly?)left.GetType().GetProperty("EffectiveTo")!.GetValue(left) ?? DateOnly.MaxValue;
                var rightFrom = (DateOnly)right.GetType().GetProperty("EffectiveFrom")!.GetValue(right)!;
                var rightTo = (DateOnly?)right.GetType().GetProperty("EffectiveTo")!.GetValue(right) ?? DateOnly.MaxValue;
                if (leftFrom <= rightTo && rightFrom <= leftTo)
                    errors.Add($"{description} entries for '{group.Key}' have overlapping effective ranges.");
            }
        }
        return errors;
    }
}
