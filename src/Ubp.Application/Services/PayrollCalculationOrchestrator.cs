using Ubp.Core.Models;

namespace Ubp.Application.Services;

public sealed class PayrollCalculationRequest
{
    public Guid EmployeeId { get; set; }
    public string CurrencyCode { get; set; } = "";
    public IReadOnlyCollection<PayrollItem> Items { get; init; } = Array.Empty<PayrollItem>();
    public IReadOnlyCollection<PayrollItemVersion> Versions { get; init; } = Array.Empty<PayrollItemVersion>();
    public IReadOnlyCollection<PayrollFormula> Formulas { get; init; } = Array.Empty<PayrollFormula>();
    public IReadOnlyDictionary<string, decimal> Inputs { get; init; } = new Dictionary<string, decimal>();
    /// <summary>مجموع التسويات اليدوية المعتمدة لكل بند بإشارتها (بكود البند).</summary>
    public IReadOnlyDictionary<string, decimal> ItemAdjustments { get; init; } =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    public DateOnly AsOfDate { get; set; }
    public string CalculationVersion { get; set; } = "";
}

public sealed class PayrollCalculatedLine
{
    public string ItemCode { get; init; } = "";
    public decimal Amount { get; init; }
    /// <summary>ما دخل مبلغ البند فعلاً من تسوياته اليدوية بعد الحدود والتقريب:
    /// مبلغ البند بها ناقص مبلغه بدونها — صفر يعني ابتلعتها الحدود فلم تدخل.</summary>
    public decimal AdjustmentApplied { get; init; }
    public string? FormulaCode { get; init; }
    /// <summary>تفاصيل حساب القيمة بمدخلاتها الفعلية للعرض عند الضغط على الرقم.</summary>
    public string? Explanation { get; init; }
}

public sealed class PayrollCalculationResult
{
    public Guid EmployeeId { get; init; }
    public string CurrencyCode { get; init; } = "";
    public decimal GrossAmount { get; init; }
    public decimal DeductionsAmount { get; init; }
    public decimal NetAmount { get; init; }
    public IReadOnlyList<PayrollCalculatedLine> Lines { get; init; } = Array.Empty<PayrollCalculatedLine>();
}

public sealed class PayrollCalculationOrchestrator
{
    private readonly PayrollExpressionEvaluator _evaluator;
    private readonly PayrollFormulaService _formulaService;

    public PayrollCalculationOrchestrator(PayrollExpressionEvaluator evaluator, PayrollFormulaService formulaService)
    {
        _evaluator = evaluator;
        _formulaService = formulaService;
    }

    public PayrollCalculationResult Calculate(PayrollCalculationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CurrencyCode))
            throw new ArgumentException("Payroll currency is required.", nameof(request));
        // تُفحص فقط الصيغ التي يستخدمها بند فعّال في الفترة (مباشرة أو عبر صيغة
        // أخرى مستخدمة): صيغة قديمة لا بند فعّال يستخدمها تُتخطى ولا تُسقط الحساب
        // حتى لو تشير إلى متغير بلا مصدر — قرار موثق (فخ 3/ب)؛ والتحقق وقت الحفظ
        // في محرر المعادلات هو الحارس الأول، وهنا التخطي لا التحذير لأن المنسق
        // بلا قناة ملاحظات غير مانعة. أما صيغة مستخدمة بمتغير مجهول فتُسقط
        // حساب هذا الموظف كالمعتاد برسالة تسمي المتغير.
        var effectivePreview = request.Items.Select(item => (Item: item, Version: request.Versions
                .Where(x => x.PayrollItemId == item.Id &&
                    x.EffectiveFrom <= request.AsOfDate && (x.EffectiveTo is null || x.EffectiveTo >= request.AsOfDate))
                .OrderByDescending(x => x.EffectiveFrom).FirstOrDefault()))
            .Where(x => x.Version is not null)
            .Select(x => (x.Item, Version: x.Version!))
            .ToList();
        var usedFormulas = UsedFormulaCodes(effectivePreview, request.Formulas);
        var formulasToValidate = request.Formulas.Where(x => usedFormulas.Contains(x.Code)).ToArray();
        // أكواد البنود متغيرات خارجية معروفة (تُحسب أثناء التقييم) فيجوز لصيغة أن تشير إلى بند لاحق؛
        // والدوري بين المعادلات يرفضه Validate، والدوري بين البنود يكشفه ترتيب التقييم أدناه.
        var validation = _formulaService.Validate(formulasToValidate,
            request.Inputs.Keys.Concat(request.Items.Select(x => x.Code)).ToArray());
        if (!validation.IsValid)
            throw new InvalidOperationException(string.Join(" ", validation.Errors));

        var values = request.Inputs.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var formulas = request.Formulas.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        var orderIndex = validation.EvaluationOrder
            .Select((code, index) => (code, index))
            .ToDictionary(x => x.code, x => x.index, StringComparer.OrdinalIgnoreCase);

        var effective = effectivePreview;

        var amounts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var adjustmentApplied = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var explanations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, version) in OrderForEvaluation(effective, formulas, orderIndex))
        {
            var amount = values.TryGetValue(item.Code, out var input) ? input : 0m;
            var explanation = $"input:{amount:0.00}";
            if (version.CalculationType.Equals("percentage", StringComparison.OrdinalIgnoreCase))
            {
                // نسبة مئوية من أساس عددي (إجمالي العقد/الراتب التأميني — من سياسة
                // البند 0270): الأساس متغير عددي معروف قبل التقييم، فيُحسب هنا مباشرة.
                if (version.Percentage is not { } percent)
                    throw new InvalidOperationException(
                        $"No percentage is configured for payroll item '{item.Code}'.");
                var baseKey = string.Equals(version.PercentageBase, PayrollItemPolicyBases.Insurable,
                        StringComparison.OrdinalIgnoreCase)
                    ? "INSURABLE"
                    : "CONTRACT_GROSS";
                if (!values.TryGetValue(baseKey, out var baseValue))
                    throw new InvalidOperationException(
                        $"Percentage base '{baseKey}' is not available for payroll item '{item.Code}'.");
                amount = decimal.Round(percent / 100m * baseValue, 2);
                explanation = $"percent:{percent:0.##}%;base:{baseKey}={baseValue:0.00}";
            }
            else if (version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(version.FormulaCode) || !formulas.TryGetValue(version.FormulaCode, out var formula))
                    throw new InvalidOperationException($"No formula is configured for payroll item '{item.Code}'.");
                amount = _evaluator.Evaluate(formula.Expression, values);
                explanation = $"formula:{formula.Expression};vars:" + string.Join(",",
                    System.Text.RegularExpressions.Regex.Matches(formula.Expression, @"[A-Za-z_][A-Za-z0-9_]*")
                        .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(v => values.ContainsKey(v))
                        .Select(v => $"{v}={values[v]:0.00}"));
            }
            // التسوية اليدوية المعتمدة تؤثر في البند المحمّلة عليه أياً كان نوع
            // حسابه: البند اليدوي قيمته مدخله وفيه التسوية أصلاً، وبند
            // المعادلة/النسبة تُجمع تسويته فوق نتيجة حسابه. استثناء الازدواج:
            // معادلة تشير إلى كود بندها أو كودها نفسه تقرأ التسوية من المدخل
            // أصلاً، ومعادلة الإضافي تقرأ OVERTIME_AMOUNT الذي غلبته القيمة
            // اليدوية (تسويته) على المحسوب — فلا تُجمع مرة ثانية في الحالتين.
            var itemAdjustment = request.ItemAdjustments.GetValueOrDefault(item.Code);
            // مبلغ البند بدون تسويته (لقياس ما دخل فعلاً): اليدوي مدخله فيه
            // التسوية فيُطرح منه، والمعادلة/النسبة نتيجتهما قبل جمعها، ومعادلة
            // تقرأ التسوية من مدخلها تُعاد بمدخل منقوص منها.
            var amountWithoutAdjustment = amount;
            if (itemAdjustment != 0m)
            {
                if (version.CalculationType.Equals("percentage", StringComparison.OrdinalIgnoreCase)
                    || version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase))
                {
                    if (!AdjustmentAlreadyInFormula(item, version, formulas))
                    {
                        amount += itemAdjustment;
                        explanation += $";adjustment:{itemAdjustment:0.00}";
                    }
                    else
                        amountWithoutAdjustment = FormulaAmountWithoutAdjustment(
                            item, version, formulas, values, itemAdjustment, _evaluator);
                }
                else
                    amountWithoutAdjustment = amount - itemAdjustment;
            }
            amount = ClampAndRound(amount, item, version);
            adjustmentApplied[item.Code] = itemAdjustment == 0m ? 0m
                : amount - ClampAndRound(amountWithoutAdjustment, item, version);
            values[item.Code] = amount;
            // تُنشر النتيجة باسم كود المعادلة أيضاً فتُحلّ إشارات أكواد المعادلات في صيغ لاحقة.
            if (version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(version.FormulaCode))
                values[version.FormulaCode] = amount;
            if (version.MinimumValue is not null) explanation += $";min:{version.MinimumValue.Value:0.00}";
            if (version.MaximumValue is not null) explanation += $";max:{version.MaximumValue.Value:0.00}";
            explanations[item.Code] = explanation;
            amounts[item.Code] = amount;
        }

        // السطور بترتيب البنود الأصلي (بالكود) كما قبل — ترتيب التقييم الجديد لا يغيّر العرض.
        var lines = effective.Select(x => new PayrollCalculatedLine
        {
            ItemCode = x.Item.Code, Amount = amounts[x.Item.Code], FormulaCode = x.Version.FormulaCode,
            AdjustmentApplied = adjustmentApplied.GetValueOrDefault(x.Item.Code),
            Explanation = explanations.GetValueOrDefault(x.Item.Code)
        }).ToList();

        var gross = lines.Where(x => request.Items.First(i => i.Code == x.ItemCode).AffectsNetSalary &&
                request.Items.First(i => i.Code == x.ItemCode).CategoryCode.Equals("earning", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Amount);
        var deductions = lines.Where(x => request.Items.First(i => i.Code == x.ItemCode).AffectsNetSalary &&
                !request.Items.First(i => i.Code == x.ItemCode).CategoryCode.Equals("earning", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Amount);
        return new PayrollCalculationResult
        {
            EmployeeId = request.EmployeeId, CurrencyCode = request.CurrencyCode,
            GrossAmount = gross, DeductionsAmount = deductions, NetAmount = gross - deductions, Lines = lines
        };
    }

    private static decimal ClampAndRound(decimal amount, PayrollItem item, PayrollItemVersion version)
    {
        if (!item.AllowNegative && amount < 0) amount = 0;
        if (version.MinimumValue is not null) amount = Math.Max(amount, version.MinimumValue.Value);
        if (version.MaximumValue is not null) amount = Math.Min(amount, version.MaximumValue.Value);
        return ApplyRounding(amount, version.RoundingMode);
    }

    /// <summary>نتيجة معادلة تقرأ تسوية بندها من مدخلها، بعد إنقاص التسوية من
    /// ذلك المدخل (كود البند وكود المعادلة وقيمة الإضافي) — أساس قياس الدخول.</summary>
    private static decimal FormulaAmountWithoutAdjustment(PayrollItem item,
        PayrollItemVersion version, IReadOnlyDictionary<string, PayrollFormula> formulas,
        Dictionary<string, decimal> values, decimal itemAdjustment,
        PayrollExpressionEvaluator evaluator)
    {
        if (string.IsNullOrWhiteSpace(version.FormulaCode)
            || !formulas.TryGetValue(version.FormulaCode, out var formula))
            return 0m;
        var reduced = new Dictionary<string, decimal>(values, StringComparer.OrdinalIgnoreCase);
        var names = PayrollFormulaService.ReferencedNames(formula.Expression);
        foreach (var key in new[] { item.Code, version.FormulaCode, "OVERTIME_AMOUNT" }
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            if (names.Contains(key, StringComparer.OrdinalIgnoreCase)
                && reduced.ContainsKey(key))
                reduced[key] -= itemAdjustment;
        return evaluator.Evaluate(formula.Expression, reduced);
    }

    /// <summary>هل تسوية البند داخل نتيجة معادلته أصلاً فلا تُجمع فوقها؟
    /// معادلة تشير إلى كود بندها (مدخله فيه التسوية) أو إلى كودها نفسه،
    /// أو بند الإضافي بمعادلة تقرأ OVERTIME_AMOUNT الذي غلبته تسويته.</summary>
    private static bool AdjustmentAlreadyInFormula(PayrollItem item, PayrollItemVersion version,
        IReadOnlyDictionary<string, PayrollFormula> formulas)
    {
        if (!version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(version.FormulaCode)
            || !formulas.TryGetValue(version.FormulaCode, out var formula))
            return false;
        var names = PayrollFormulaService.ReferencedNames(formula.Expression);
        return names.Contains(item.Code, StringComparer.OrdinalIgnoreCase)
            || names.Contains(version.FormulaCode, StringComparer.OrdinalIgnoreCase)
            || (string.Equals(item.Code, PayrollInputsBuilder.OvertimeItemCode,
                    StringComparison.OrdinalIgnoreCase)
                && names.Contains("OVERTIME_AMOUNT", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ترتيب تقييم البنود: غير المعادلات أولاً بالكود (قيمها مدخلات لا تعتمد على بند)،
    /// ثم بنود المعادلات بترتيب طوبولوجي على تبعياتها (أكواد بنود أو أكواد معادلات)،
    /// وكاسر التعادل هو موضع المعادلة في EvaluationOrder الطوبولوجي من Validate ثم الكود.
    /// دوري بين البنود (لا يكشفه Validate لأن أكواد البنود خارجية) يُرفض هنا صراحةً.
    /// </summary>
    private static IReadOnlyList<(PayrollItem Item, PayrollItemVersion Version)> OrderForEvaluation(
        IReadOnlyList<(PayrollItem Item, PayrollItemVersion Version)> effective,
        IReadOnlyDictionary<string, PayrollFormula> formulas,
        IReadOnlyDictionary<string, int> orderIndex)
    {
        var byCode = effective.ToDictionary(x => x.Item.Code, StringComparer.OrdinalIgnoreCase);
        // كود معادلة واحد قد تشترك فيه بنود عدة — الأول يفوز في خريطة التبعيات،
        // وقيمة كود المعادلة المنشورة هي مبلغ آخر بند يُقيَّم بها.
        var formulaToItem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in effective.Where(x =>
                     x.Version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrWhiteSpace(x.Version.FormulaCode)))
            formulaToItem.TryAdd(x.Version.FormulaCode!, x.Item.Code);
        var dependencies = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, version) in effective)
        {
            var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(version.FormulaCode)
                && formulas.TryGetValue(version.FormulaCode, out var formula))
            {
                foreach (var name in PayrollFormulaService.ReferencedNames(formula.Expression))
                {
                    if (byCode.TryGetValue(name, out var dep) &&
                        !string.Equals(dep.Item.Code, item.Code, StringComparison.OrdinalIgnoreCase))
                        deps.Add(dep.Item.Code);
                    else if (formulaToItem.TryGetValue(name, out var depCode) &&
                        !string.Equals(depCode, item.Code, StringComparison.OrdinalIgnoreCase))
                        deps.Add(depCode);
                }
            }
            dependencies[item.Code] = deps;
        }

        var ordered = effective
            .Where(x => !x.Version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Item.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var done = new HashSet<string>(ordered.Select(x => x.Item.Code), StringComparer.OrdinalIgnoreCase);
        var remaining = effective
            .Where(x => x.Version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(x => x.Item.Code, StringComparer.OrdinalIgnoreCase);
        int OrderKey((PayrollItem Item, PayrollItemVersion Version) x) =>
            x.Version.FormulaCode is not null && orderIndex.TryGetValue(x.Version.FormulaCode, out var i)
                ? i : int.MaxValue;
        while (remaining.Count > 0)
        {
            var ready = remaining.Values
                .Where(x => dependencies[x.Item.Code].All(d => done.Contains(d)))
                .OrderBy(OrderKey).ThenBy(x => x.Item.Code, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ready.Count == 0)
            {
                var cycle = string.Join(", ", remaining.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                throw new InvalidOperationException(
                    $"Circular payroll item dependency detected among: {cycle}.");
            }
            foreach (var next in ready)
            {
                ordered.Add(next);
                done.Add(next.Item.Code);
                remaining.Remove(next.Item.Code);
            }
        }
        return ordered;
    }

    /// <summary>أكواد الصيغ المستخدمة: صيغ إصدارات البنود الفعالة في الفترة،
    /// مغلقة انتقالياً عبر إشارات الصيغ إلى صيغ أخرى (صيغة مستخدمة تشير إلى
    /// صيغة ثانية تجعل الثانية مستخدمة أيضاً).</summary>
    private static HashSet<string> UsedFormulaCodes(
        IReadOnlyList<(PayrollItem Item, PayrollItemVersion Version)> effective,
        IReadOnlyCollection<PayrollFormula> formulas)
    {
        var byCode = formulas.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (var (_, version) in effective)
            if (version.CalculationType.Equals("formula", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(version.FormulaCode)
                && used.Add(version.FormulaCode))
                queue.Enqueue(version.FormulaCode);
        while (queue.Count > 0)
        {
            var code = queue.Dequeue();
            if (!byCode.TryGetValue(code, out var formula)) continue;
            foreach (var name in PayrollFormulaService.ReferencedNames(formula.Expression))
                if (byCode.ContainsKey(name) && used.Add(name))
                    queue.Enqueue(name);
        }
        return used;
    }

    private static decimal ApplyRounding(decimal value, string mode) => mode.ToLowerInvariant() switch
    {
        "up" or "ceiling" => decimal.Ceiling(value),
        "down" or "floor" => decimal.Floor(value),
        "nearest" or "round" => decimal.Round(value, 2, MidpointRounding.AwayFromZero),
        // وضع غير معروف: قرّب لقرشين بدل إرجاع القيمة كما هي — سطور التفاصيل
        // كانت تحمل أكثر من منزلتين عشريتين بينما Gross/Net مقرّبان (طفيفة 7).
        _ => decimal.Round(value, 2, MidpointRounding.AwayFromZero)
    };
}
