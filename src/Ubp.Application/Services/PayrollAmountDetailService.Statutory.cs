using Dapper;
using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>جزء الضريبة/التأمين ورسم الإدارة من تفصيل الرقم.</summary>
public sealed partial class PayrollAmountDetailService
{
    /// <summary>
    /// ضريبة/تأمين بوعائهما وشرائحهما كما خُزن مرجع الحساب عند الحساب
    /// (سياسة/وعاء/إعفاء/مستحق تراكمي/مخصوم سابقاً) وشرائح السياسة
    /// السارية من جداولها. أسطر الوعاء والشرائح معلوماتية، وسطر القيمة
    /// هو الرقم نفسه فيطابق المجموع.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> StatutoryLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var code = context.ItemCode.ToUpperInvariant();
        var reference = context.FormulaReference;
        var lines = new List<PayrollAmountDetailLine>();
        void AddInfo(string ar, string en, decimal amount = 0m) => lines.Add(new()
        {
            TitleAr = ar, TitleEn = en, IsInfo = true, Amount = amount,
            InfoAr = "لا يدخل مجموع التفصيل", InfoEn = "Excluded from the detail total"
        });

        if (code == "INCOME_TAX")
        {
            var taxable = ReferenceValue(reference, "taxable");
            var exempt = ReferenceValue(reference, "exempt");
            var cumulative = ReferenceValue(reference, "cumulative-due");
            var withheld = ReferenceValue(reference, "ytd");
            if (taxable is { } t) AddInfo($"وعاء الفترة الخاضع {N(t)}",
                $"Period taxable base {N(t)}", t);
            if (exempt is { } e) AddInfo($"إعفاءات {N(e)}", $"Exemptions {N(e)}", e);
            if (cumulative is { } c) AddInfo($"المستحق التراكمي {N(c)}",
                $"Cumulative due {N(c)}", c);
            if (withheld is { } w) AddInfo($"مخصوم سابقاً في السنة {N(w)}",
                $"Previously withheld this year {N(w)}", w);
            var policyCode = ReferenceText(reference, "policy");
            if (policyCode is not null)
            {
                var brackets = await connection.QueryAsync<(
                    decimal UpperLimit, decimal Rate, decimal? IncomeBandUpperLimit)>(
                    new CommandDefinition("""
                        SELECT b.upper_limit AS UpperLimit, b.rate AS Rate,
                            b.income_band_upper_limit AS IncomeBandUpperLimit
                        FROM payroll_tax_brackets b
                        JOIN payroll_tax_policies p ON p.id = b.policy_id
                        WHERE p.code = @policyCode AND p.effective_from <= @SalaryTo
                          AND (p.effective_to IS NULL OR p.effective_to >= @SalaryTo)
                        ORDER BY b.bracket_order, b.upper_limit
                        """, new { policyCode, context.SalaryTo }, cancellationToken: ct));
                var lower = 0m;
                foreach (var bracket in brackets)
                {
                    AddInfo(
                        $"شريحة {N(lower)} – {N(bracket.UpperLimit)} بنسبة {N(bracket.Rate * 100)}%"
                        + (bracket.IncomeBandUpperLimit is { } band
                            ? $" (وعاء حتى {N(band)})" : ""),
                        $"Bracket {N(lower)} – {N(bracket.UpperLimit)} at {N(bracket.Rate * 100)}%"
                        + (bracket.IncomeBandUpperLimit is { } bandEn
                            ? $" (income up to {N(bandEn)})" : ""));
                    lower = bracket.UpperLimit;
                }
            }
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = "ضريبة الفترة = المستحق التراكمي − المخصوم سابقاً",
                TitleEn = "Period tax = cumulative due − previously withheld",
                InfoAr = "مرجع الحساب: " + (reference ?? "—"),
                InfoEn = "Calculation reference: " + (reference ?? "—"),
                Amount = context.Amount
            });
            return lines;
        }

        if (code.StartsWith("SOCIAL_INSURANCE", StringComparison.Ordinal)
            || code == "INSURABLE_BASE")
        {
            var basis = ReferenceValue(reference, "basis") ?? context.Amount;
            var policyCode = ReferenceText(reference, "policy");
            AddInfo($"الوعاء التأميني {N(basis)}", $"Insurable base {N(basis)}", basis);
            if (policyCode is not null)
            {
                var policy = await connection.QuerySingleOrDefaultAsync<(
                    decimal EmployeeRate, decimal EmployerRate,
                    decimal? MinimumBasis, decimal? MaximumBasis)>(
                    new CommandDefinition("""
                        SELECT employee_rate AS EmployeeRate, employer_rate AS EmployerRate,
                            minimum_basis AS MinimumBasis, maximum_basis AS MaximumBasis
                        FROM payroll_insurance_policies
                        WHERE code = @policyCode AND effective_from <= @SalaryTo
                          AND (effective_to IS NULL OR effective_to >= @SalaryTo)
                        ORDER BY is_approved DESC, effective_from DESC LIMIT 1
                        """, new { policyCode, context.SalaryTo }, cancellationToken: ct));
                if (policy.EmployeeRate != 0 || policy.EmployerRate != 0)
                    AddInfo(
                        $"نسبة الموظف {N(policy.EmployeeRate * 100)}% · نسبة صاحب العمل {N(policy.EmployerRate * 100)}%"
                        + (policy.MinimumBasis is { } min ? $" · حد أدنى للوعاء {N(min)}" : "")
                        + (policy.MaximumBasis is { } max ? $" · حد أقصى للوعاء {N(max)}" : ""),
                        $"Employee rate {N(policy.EmployeeRate * 100)}% · Employer rate {N(policy.EmployerRate * 100)}%"
                        + (policy.MinimumBasis is { } minEn ? $" · Minimum base {N(minEn)}" : "")
                        + (policy.MaximumBasis is { } maxEn ? $" · Maximum base {N(maxEn)}" : ""));
                var brackets = await connection.QueryAsync<(
                    decimal? LowerLimit, decimal? UpperLimit, decimal? Rate, string Side)>(
                    new CommandDefinition("""
                        SELECT b.lower_limit AS LowerLimit, b.upper_limit AS UpperLimit,
                            b.rate AS Rate, b.side AS Side
                        FROM payroll_insurance_brackets b
                        JOIN payroll_insurance_policies p ON p.id = b.policy_id
                        WHERE p.code = @policyCode AND b.is_active
                          AND p.effective_from <= @SalaryTo
                          AND (p.effective_to IS NULL OR p.effective_to >= @SalaryTo)
                        ORDER BY b.side, b.lower_limit NULLS FIRST
                        """, new { policyCode, context.SalaryTo }, cancellationToken: ct));
                foreach (var bracket in brackets)
                    AddInfo(
                        $"شريحة {(bracket.Side == "EMPLOYER" ? "صاحب عمل" : "موظف")} "
                        + $"{N(bracket.LowerLimit ?? 0)} – "
                        + $"{(bracket.UpperLimit is { } up ? N(up) : "∞")} "
                        + $"بنسبة {N((bracket.Rate ?? 0) * 100)}%",
                        $"{(bracket.Side == "EMPLOYER" ? "Employer" : "Employee")} bracket "
                        + $"{N(bracket.LowerLimit ?? 0)} – "
                        + $"{(bracket.UpperLimit is { } upEn ? N(upEn) : "∞")} "
                        + $"at {N((bracket.Rate ?? 0) * 100)}%");
            }
            lines.Add(AmountLine(context));
            return lines;
        }

        if (code.StartsWith("HEALTH_INSURANCE", StringComparison.Ordinal))
        {
            var basis = ReferenceValue(reference, "basis") ?? context.Amount;
            var ruleCode = ReferenceText(reference, "rule");
            AddInfo($"وعاء التأمين الصحي {N(basis)}",
                $"Health insurance base {N(basis)}", basis);
            if (ruleCode is not null)
            {
                var rule = await connection.QuerySingleOrDefaultAsync<(
                    decimal EmployeeRate, decimal EmployerRate, string? BasisExpression)>(
                    new CommandDefinition("""
                        SELECT employee_rate AS EmployeeRate, employer_rate AS EmployerRate,
                            basis_expression AS BasisExpression
                        FROM payroll_health_insurance_rules
                        WHERE code = @ruleCode AND effective_from <= @SalaryTo
                          AND (effective_to IS NULL OR effective_to >= @SalaryTo)
                        ORDER BY is_approved DESC, effective_from DESC LIMIT 1
                        """, new { ruleCode, context.SalaryTo }, cancellationToken: ct));
                if (rule.EmployeeRate != 0 || rule.EmployerRate != 0)
                    AddInfo(
                        $"نسبة الموظف {N(rule.EmployeeRate * 100)}% · نسبة صاحب العمل {N(rule.EmployerRate * 100)}%"
                        + $" · معادلة الوعاء {rule.BasisExpression}",
                        $"Employee rate {N(rule.EmployeeRate * 100)}% · Employer rate {N(rule.EmployerRate * 100)}%"
                        + $" · Basis formula {rule.BasisExpression}");
            }
            lines.Add(AmountLine(context));
            return lines;
        }

        // تكلفة صاحب عمل/رصيد ضريبي مرحّل: مرجع الحساب المخزّن كما هو.
        lines.Add(Info("مرجع الحساب المخزّن عند الحساب: " + (reference ?? "—"),
            "Calculation reference stored at calculation: " + (reference ?? "—")));
        lines.Add(AmountLine(context));
        return lines;
    }

}
