using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// تحويل سياسات payroll_policies المعتمدة والسارية إلى متغيرات معادلات (البند ج):
/// لكل كود سياسة تُحلّ السياسة الأعلى أولوية في سياق الموظف (موظف &gt; مجموعة &gt; وظيفة &gt;
/// قسم &gt; فرع &gt; شركة &gt; افتراضي) وتُقيَّم ValueExpression في سياق مدخلات البنود نفسها
/// (فيجوز أن تشير إلى BASE ونحوها)، وتُتاح كمتغير POLICY_&lt;CODE&gt;.
/// بلا صفوف سياسات لا متغيرات ولا أثر؛ وقيمة غير قابلة للتقييم تُتجاهل بلا إسقاط للحساب.
/// </summary>
public static class PayrollPolicyInputs
{
    public static IReadOnlyDictionary<string, decimal> Resolve(
        PayrollPolicyResolver resolver, IReadOnlyList<PayrollPolicy> policies,
        PayrollPolicyResolutionContext context, DateOnly date,
        IReadOnlyDictionary<string, decimal> inputs)
    {
        var resolved = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (policies.Count == 0) return resolved;
        var evaluator = new PayrollExpressionEvaluator();
        foreach (var code in policies.Select(x => x.Code).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var policy = resolver.Resolve(code, date, context, policies);
            if (policy?.ValueExpression is null || string.IsNullOrWhiteSpace(policy.ValueExpression)) continue;
            try
            {
                var merged = new Dictionary<string, decimal>(inputs, StringComparer.OrdinalIgnoreCase);
                foreach (var pair in resolved) merged[pair.Key] = pair.Value;
                resolved["POLICY_" + code.ToUpperInvariant()] = evaluator.Evaluate(policy.ValueExpression, merged);
            }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException
                or DivideByZeroException or ArgumentException)
            {
                // قيمة غير قابلة للتقييم تُتجاهل بلا متغير وبلا أثر — لا تُسقط حساب الموظف.
            }
        }
        return resolved;
    }
}
