using System.Globalization;
using System.Text.RegularExpressions;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed class PayrollFormulaService
{
    private static readonly Regex Identifier = new("[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
        { "IF", "AND", "OR", "NOT", "ROUND", "CEILING", "FLOOR", "ABS", "COALESCE", "NULLIF", "MIN", "MAX" };

    /// <summary>متغيرات المدخلات الأساسية التي يبنيها PayrollInputsBuilder دائماً
    /// (BASE/GROSS/CONTRACT_GROSS + الحضور + التسويات + السلف/الجزاءات + الغياب/الإضافي) —
    /// معروفة لكل صيغة بلا مصدر؛ أكواد البنود وPOLICY_&lt;CODE&gt; ومتغيرات المزودين
    /// النشطين تُضاف إليها عند التحقق وقت الحفظ.</summary>
    public static readonly string[] BaseVariables =
    {
        "BASE", "GROSS", "CONTRACT_GROSS", "WORKED_HOURS", "OVERTIME_HOURS", "ABSENCE_HOURS",
        // (0297) سعر ساعة الموظف نفسه الذي يسعّر به المحرك الغياب/التأخير/الإضافي —
        // متاح لأي معادلة تريد أجراً بالساعات بلا تكرار السعر في نص المعادلة.
        "HOURLY_RATE",
        // (0298) وحدات العدّاد المنفذة للموظف في نافذة المتغيرات.
        "METER_UNITS_TOTAL",
        "ADJUSTMENTS", "DEDUCTIONS", "LOAN_DEDUCTION", "PENALTY_DEDUCTION",
        // (0301) جلسات الموظفين المرحّلة غير المسوّاة حتى نهاية فترة المتغيرات.
        "EMPLOYEE_SESSION_DEDUCTION",
        "ABSENCE_DEDUCTION", "OVERTIME_AMOUNT",
        // إعداد يُحقن لكل موظف من جدول نسب الإدارة — صفر لمن لا سجل له (0291).
        PayrollBranchAdminFee.PercentVariable
    };

    /// <summary>معرّفات الصيغة (متغيرات/دوال مستثناة) — تُستخدم في التحقق وفي ترتيب تقييم البنود.</summary>
    public static IReadOnlyList<string> ReferencedNames(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return Array.Empty<string>();
        return Identifier.Matches(expression).Select(x => x.Value)
            .Where(x => !decimal.TryParse(x, NumberStyles.Any, CultureInfo.InvariantCulture, out _)
                && !Functions.Contains(x) && !string.Equals(x, "true", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(x, "false", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public PayrollFormulaValidationResult Validate(IReadOnlyCollection<PayrollFormula> formulas,
        IReadOnlyCollection<string>? externalVariables = null)
    {
        var errors = new List<string>();
        var byCode = formulas.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        var external = externalVariables is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : externalVariables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var formula in formulas)
        {
            if (string.IsNullOrWhiteSpace(formula.Code) || string.IsNullOrWhiteSpace(formula.Expression))
            {
                errors.Add($"Formula '{formula.Code}' must have a code and expression.");
                continue;
            }

            var names = ReferencedNames(formula.Expression);
            dependencies[formula.Code] = names;
            foreach (var dependency in names)
                if (!byCode.ContainsKey(dependency) && !external.Contains(dependency))
                    errors.Add($"Formula '{formula.Code}' references unknown variable '{dependency}'.");
            // حارس الازدواج: BOOKINGS_TOTAL وBOOKING_LINES_TOTAL وEXECUTION_TOTAL
            // ثلاث قراءات لنفس مال الحجز/التنفيذ — اثنان معاً في صيغة واحدة يضاعفان
            // القيمة. يُرفض وقت الحفظ (محرر المعادلات) ووقت التقييم (المنسق يستدعي
            // Validate نفسه) — لا تغيير في الحساب، تحقق فقط.
            var overlapping = names.Where(n => PayrollProviderCatalog.OverlappingMoneyVariables
                    .Contains(n, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (overlapping.Count >= 2)
                errors.Add($"Formula '{formula.Code}' combines overlapping provider variables " +
                    $"'{string.Join("' and '", overlapping)}' — they read the same booking/execution " +
                    "money; use only one of BOOKINGS_TOTAL, BOOKING_LINES_TOTAL, EXECUTION_TOTAL.");
            if (Regex.IsMatch(formula.Expression, @"/\s*0(?:\.0*)?(?:\D|$)"))
                errors.Add($"Formula '{formula.Code}' contains a constant division by zero.");
        }

        var order = TopologicalOrder(dependencies, errors);
        return new PayrollFormulaValidationResult { Errors = errors, EvaluationOrder = order };
    }

    private static IReadOnlyList<string> TopologicalOrder(
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependencies, List<string> errors)
    {
        var state = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        void Visit(string code)
        {
            if (state.TryGetValue(code, out var current))
            {
                if (current == 1) errors.Add($"Circular formula dependency detected at '{code}'.");
                return;
            }
            state[code] = 1;
            if (dependencies.TryGetValue(code, out var values))
                foreach (var dependency in values)
                    if (dependencies.ContainsKey(dependency)) Visit(dependency);
            state[code] = 2;
            result.Add(code);
        }
        foreach (var code in dependencies.Keys) Visit(code);
        return result;
    }
}
