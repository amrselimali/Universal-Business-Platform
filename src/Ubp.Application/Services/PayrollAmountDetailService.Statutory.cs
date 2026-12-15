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

    /// <summary>
    /// رسم إدارة على تحصيل الفرع: مكونات التحصيل الخمسة بنفس شروط مزوّد
    /// branch_collection (إيصالات شفتات مقفلة في فترة المتغيرات + صافي
    /// تسويات عملاء − تسويات دكتور خارجي + جلسات موظفين + تحميلات) سطوراً
    /// معلوماتية بعددها وقيمتها، والنسبة المطبقة، وسطر الرسم هو الرقم.
    /// </summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> AdminFeeLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var lines = new List<PayrollAmountDetailLine>();
        if (context.BranchId is not { } branchId)
        {
            lines.Add(Info("لا فرع للموظف/الدورة فتعذّر تفصيل تحصيل الفرع.",
                "No employee/run branch, so branch collection cannot be detailed."));
            lines.Add(AmountLine(context));
            return lines;
        }
        var components = await connection.QueryAsync<(
            string Component, int Count, decimal Amount)>(
            new CommandDefinition("""
                WITH closed_shifts AS (
                    SELECT s.id, s.opened_at, s.closed_at FROM cashier_shifts s
                    WHERE s.branch_id = @branchId AND s.closed_at IS NOT NULL
                      AND s.closed_at::date BETWEEN @VariablesFrom AND @VariablesTo
                ), parts AS (
                    SELECT 'receipts' AS component, v.total_amount AS amount
                    FROM vouchers v JOIN closed_shifts cs ON cs.id = v.shift_id
                    WHERE v.voucher_type = 'receipt' AND v.status <> 'cancelled'
                      AND NOT EXISTS (SELECT 1 FROM customer_account_settlements bs
                                      WHERE bs.voucher_id = v.id)
                    UNION ALL
                    SELECT 'settlements',
                        CASE WHEN cl.direction = 'collect' THEN cl.amount
                             WHEN cl.direction = 'refund' THEN -cl.amount
                             WHEN v.id IS NOT NULL THEN -v.total_amount ELSE 0 END
                    FROM customer_account_settlements s
                    LEFT JOIN customer_account_settlement_cash_lines cl
                           ON cl.settlement_id = s.id
                    LEFT JOIN vouchers v ON v.id = s.voucher_id
                    WHERE s.branch_id = @branchId
                      AND s.created_at::date BETWEEN @VariablesFrom AND @VariablesTo
                    UNION ALL
                    SELECT 'doctor', -v.total_amount FROM vouchers v
                    WHERE v.branch_id = @branchId AND v.voucher_type = 'payment'
                      AND v.is_shift_settlement AND v.status <> 'cancelled'
                      AND v.created_at::date BETWEEN @VariablesFrom AND @VariablesTo
                    UNION ALL
                    SELECT 'sessions', es.total_amount FROM employee_sessions es
                    WHERE es.branch_id = @branchId AND es.status <> 'cancelled'
                      AND (EXISTS (SELECT 1 FROM closed_shifts cs WHERE cs.id = es.shift_id)
                           OR (es.shift_id IS NULL AND EXISTS (
                               SELECT 1 FROM closed_shifts cs
                               WHERE es.created_at >= cs.opened_at
                                 AND es.created_at <= cs.closed_at)))
                    UNION ALL
                    SELECT 'charges', bc.amount FROM booking_charges bc
                    JOIN closed_shifts cs ON cs.id = bc.shift_id
                    WHERE bc.branch_id = @branchId AND bc.status <> 'cancelled'
                )
                SELECT component AS Component, count(*)::int AS Count,
                    COALESCE(SUM(amount), 0) AS Amount
                FROM parts GROUP BY component
                """, new { branchId, context.VariablesFrom, context.VariablesTo },
                cancellationToken: ct));
        var labels = new Dictionary<string, (string Ar, string En)>
        {
            ["receipts"] = ("إيصالات قبض شفتات مقفلة", "Closed-shift receipts"),
            ["settlements"] = ("صافي تسويات العملاء", "Net customer settlements"),
            ["doctor"] = ("تسويات دكتور خارجي (خصم)", "External doctor settlements (deducted)"),
            ["sessions"] = ("جلسات موظفين", "Employee sessions"),
            ["charges"] = ("تحميلات على موظف/حساب", "Employee/account charges")
        };
        var collection = 0m;
        foreach (var component in components)
        {
            collection += component.Amount;
            var label = labels.GetValueOrDefault(component.Component,
                (component.Component, component.Component));
            lines.Add(new PayrollAmountDetailLine
            {
                IsInfo = true, TitleAr = label.Item1, TitleEn = label.Item2,
                InfoAr = $"{component.Count} عملية · مكوّن تحصيل لا يدخل مجموع الرسم",
                InfoEn = $"{component.Count} operations · Collection component, excluded from fee total",
                Amount = component.Amount
            });
        }
        var percent = ReferenceValue(context.FormulaReference,
                          PayrollBranchAdminFee.PercentVariable)
                      ?? await connection.ExecuteScalarAsync<decimal>(
                          new CommandDefinition("""
                              SELECT COALESCE((SELECT r.percent
                                               FROM payroll_branch_admin_rates r
                                               WHERE r.employee_id = @EmployeeId
                                                 AND r.branch_id = @branchId AND r.is_active
                                                 AND (r.effective_from IS NULL
                                                      OR r.effective_from <= @VariablesTo)
                                               ORDER BY r.effective_from DESC NULLS LAST
                                               LIMIT 1), 0)
                              """, new { context.EmployeeId, branchId, context.VariablesTo },
                              cancellationToken: ct));
        var storedCollection = ReferenceValue(context.FormulaReference,
            PayrollBranchAdminFee.CollectionVariable);
        lines.Add(new PayrollAmountDetailLine
        {
            IsInfo = true,
            TitleAr = $"تحصيل الفرع {N(storedCollection ?? collection)} × نسبة إدارة {N(percent)}%",
            TitleEn = $"Branch collection {N(storedCollection ?? collection)} × admin percent {N(percent)}%",
            InfoAr = storedCollection is null
                ? "التحصيل محسوب الآن من مكوناته أعلاه لفترة المتغيرات"
                : "التحصيل كما خُزن عند الحساب؛ المكونات أعلاه قراءة حالية لفترة المتغيرات",
            InfoEn = storedCollection is null
                ? "Collection computed now from its components above for the variables period"
                : "Collection as stored at calculation; components above are a current read of the variables period",
            Amount = storedCollection ?? collection
        });
        lines.Add(new PayrollAmountDetailLine
        {
            TitleAr = "رسم الإدارة", TitleEn = "Admin fee",
            InfoAr = "مرجع الحساب: " + (context.FormulaReference ?? "—"),
            InfoEn = "Calculation reference: " + (context.FormulaReference ?? "—"),
            Amount = context.Amount
        });
        return lines;
    }
}
