namespace Ubp.Core.Models;

/// <summary>نطاق القاعدة التي حسمت سطر التنفيذ (0290): صنف أو تصنيف كامل.</summary>
public static class PayrollCommissionScopes
{
    public const string Item = "item";
    public const string Category = "category";
    public static IReadOnlyList<string> All { get; } = new[] { Item, Category };
    public static bool IsValid(string? value) => value is not null && All.Contains(value);
}

/// <summary>
/// قاعدة عمولة على تصنيف كامل (0290): نطاق أوسع من قاعدة الصنف، بنفس طريقة
/// الحساب، وبنتيجة ربح واحدة على مستوى التصنيف، وبتاريخ سريان إلزامي فلا
/// تُطبَّق على تنفيذ سابق له. لا تشمل التصنيفات الفرعية: مطابقة التصنيف نفسه.
/// </summary>
public sealed class PayrollCommissionCategoryRule
{
    public Guid Id { get; set; }
    public Guid CategoryId { get; set; }
    public string CategoryCode { get; set; } = "";
    public string CategoryNameAr { get; set; } = "";
    /// <summary>بند المرتبات المستهدف لهذه القاعدة؛ فارغ = البند العام (0299).</summary>
    public Guid? PayrollItemId { get; set; }
    /// <summary>كود بند المرتبات المستهدف للعرض — يُملأ بضم payroll_items (0299).</summary>
    public string? PayrollItemCode { get; set; }
    public string Method { get; set; } = PayrollCommissionMethods.Revenue;
    public string QuantityBasis { get; set; } = PayrollCommissionQuantityBases.Quantity;
    public decimal ProfitPercent { get; set; } = 100m;
    public decimal EmployeePercent { get; set; }
    public decimal UnitValue { get; set; }
    /// <summary>حد أقصى اختياري كنسبة من إيراد العملية؛ فارغ = بلا حد (0298).</summary>
    public decimal? MaxPercentOfRevenue { get; set; }
    public bool IsExcluded { get; set; }
    public bool IsActive { get; set; } = true;
    public DateOnly EffectiveFrom { get; set; }
}

/// <summary>
/// ربط نموذج قواعد العمولة في الشاشة: الحقول المشتركة (الطريقة، أساس الكمية،
/// النسب، قيمة الوحدة، الاستبعاد، النشاط) واحدة لنطاقي الصنف والتصنيف،
/// فيُملأ النموذج منها عند تعديل قاعدة تصنيف وتُنقل إليها عند الحفظ —
/// بلا ذلك تُحفظ قاعدة التصنيف بالافتراضيات مهما أُدخل في الشاشة.
/// </summary>
public static class PayrollCommissionRuleForm
{
    /// <summary>نموذج الشاشة مملوءاً من قاعدة تصنيف قائمة عند التعديل.</summary>
    public static PayrollCommissionItemRule FromCategoryRule(
        PayrollCommissionCategoryRule rule) => new()
    {
        Method = rule.Method, QuantityBasis = rule.QuantityBasis,
        ProfitPercent = rule.ProfitPercent, EmployeePercent = rule.EmployeePercent,
        UnitValue = rule.UnitValue, MaxPercentOfRevenue = rule.MaxPercentOfRevenue,
        PayrollItemId = rule.PayrollItemId,
        IsExcluded = rule.IsExcluded,
        IsActive = rule.IsActive
    };

    /// <summary>نقل قيم النموذج المدخلة إلى قاعدة التصنيف قبل حفظها.</summary>
    public static void ApplyToCategoryRule(PayrollCommissionItemRule form,
        PayrollCommissionCategoryRule rule)
    {
        rule.Method = form.Method;
        rule.QuantityBasis = form.QuantityBasis;
        rule.ProfitPercent = form.ProfitPercent;
        rule.EmployeePercent = form.EmployeePercent;
        rule.UnitValue = form.UnitValue;
        rule.MaxPercentOfRevenue = form.MaxPercentOfRevenue;
        rule.PayrollItemId = form.PayrollItemId;
        rule.IsExcluded = form.IsExcluded;
        rule.IsActive = form.IsActive;
    }
}

/// <summary>
/// استثناء موظف على تصنيف كامل (0290): نسبة و/أو قيمة وحدة خاصة تتغلب على
/// القيم العامة للقاعدة الفائزة؛ الحقل الفارغ يقع على القيمة التي تحته.
/// </summary>
public sealed class PayrollCommissionEmployeeCategoryException
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeNameAr { get; set; } = "";
    public Guid CategoryId { get; set; }
    public string CategoryCode { get; set; } = "";
    public string CategoryNameAr { get; set; } = "";
    public decimal? EmployeePercent { get; set; }
    public decimal? UnitValue { get; set; }
    /// <summary>حد أقصى خاص كنسبة من الإيراد يتقدم على حد القاعدة؛ فارغ = حد القاعدة (0298).</summary>
    public decimal? MaxPercentOfRevenue { get; set; }
    /// <summary>بند المرتبات المستهدف لهذا الموظف؛ فارغ = بند القاعدة (0302).</summary>
    public Guid? PayrollItemId { get; set; }
    /// <summary>كود بند المرتبات المستهدف للعرض — يُملأ بضم payroll_items (0302).</summary>
    public string? PayrollItemCode { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>القاعدة الفائزة لسطر تنفيذ بصورتها النهائية وقت الحساب (0290).</summary>
public sealed record PayrollCommissionResolvedRule(
    string Scope, Guid RuleId, Guid? CategoryId, string Method, string QuantityBasis,
    decimal ProfitPercent, decimal EmployeePercent, decimal UnitValue,
    decimal? MaxPercentOfRevenue, bool IsExcluded,
    /// <summary>بند المرتبات المستهدف من القاعدة الفائزة؛ فارغ = البند العام (0299).</summary>
    Guid? PayrollItemId = null);

/// <summary>
/// حسم قاعدة سطر التنفيذ عند تعارض القواعد (0290): قاعدة الصنف الأخص تتغلب
/// على قاعدة التصنيف، وقاعدة التصنيف لا تُطبَّق قبل تاريخ سريانها. النسب
/// الأخص أولاً: استثناء الموظف على الصنف، ثم استثناءه على التصنيف، ثم القيم
/// العامة للقاعدة الفائزة. الاستبعاد الصريح في القاعدة الفائزة يغلب
/// الاستثناءات (سلوك 0287 القائم). بلا قاعدة = null فيبقى السطر معلّقاً.
/// </summary>
public static class PayrollCommissionResolution
{
    public static PayrollCommissionResolvedRule? Resolve(
        PayrollCommissionItemRule? itemRule,
        PayrollCommissionCategoryRule? categoryRule,
        PayrollCommissionEmployeeException? itemException,
        PayrollCommissionEmployeeCategoryException? categoryException,
        DateOnly executionDate,
        IReadOnlySet<Guid>? ignoreProfitPercentItems = null)
    {
        if (itemRule is { IsActive: true })
        {
            var target = Target(categoryException, itemRule.PayrollItemId);
            return Build(PayrollCommissionScopes.Item, itemRule.Id, null,
                itemRule.Method, itemRule.QuantityBasis,
                Profit(itemRule.ProfitPercent, target, ignoreProfitPercentItems),
                Percent(itemRule.EmployeePercent, itemException, categoryException),
                UnitValue(itemRule.UnitValue, itemException, categoryException),
                MaxPercentOfRevenue(itemRule.MaxPercentOfRevenue, itemException, categoryException),
                itemRule.IsExcluded, target);
        }

        if (categoryRule is { IsActive: true } category
            && category.EffectiveFrom <= executionDate)
        {
            var target = Target(categoryException, category.PayrollItemId);
            return Build(PayrollCommissionScopes.Category, category.Id, category.CategoryId,
                category.Method, category.QuantityBasis,
                Profit(category.ProfitPercent, target, ignoreProfitPercentItems),
                Percent(category.EmployeePercent, itemException, categoryException),
                UnitValue(category.UnitValue, itemException, categoryException),
                MaxPercentOfRevenue(category.MaxPercentOfRevenue, itemException, categoryException),
                category.IsExcluded, target);
        }

        return null;
    }

    /// <summary>بند الاستثناء الأخص أولاً، ثم بند القاعدة، والغياب يعني البند العام (0302).</summary>
    private static Guid? Target(PayrollCommissionEmployeeCategoryException? categoryException,
        Guid? rulePayrollItemId) =>
        categoryException is { IsActive: true, PayrollItemId: { } target }
            ? target : rulePayrollItemId;

    /// <summary>نسبة ربح الصنف: 100 لبند يتجاهلها، وإلا نسبة القاعدة كما هي (0302).</summary>
    private static decimal Profit(decimal ruleProfitPercent, Guid? payrollItemId,
        IReadOnlySet<Guid>? ignoreProfitPercentItems) =>
        payrollItemId is { } target && ignoreProfitPercentItems?.Contains(target) == true
            ? 100m : ruleProfitPercent;

    /// <summary>هل تُطبَّق قاعدة التصنيف على تاريخ تنفيذ معيّن؟ (السريان إلزامي)</summary>
    public static bool AppliesOn(PayrollCommissionCategoryRule? rule, DateOnly executionDate) =>
        rule is { IsActive: true } && rule.EffectiveFrom <= executionDate;

    private static PayrollCommissionResolvedRule Build(string scope, Guid ruleId,
        Guid? categoryId, string method, string quantityBasis, decimal profitPercent,
        decimal employeePercent, decimal unitValue, decimal? maxAmount, bool isExcluded,
        Guid? payrollItemId) =>
        new(scope, ruleId, categoryId, method, quantityBasis, profitPercent,
            employeePercent, unitValue, maxAmount, isExcluded, payrollItemId);

    private static decimal Percent(decimal general,
        PayrollCommissionEmployeeException? itemException,
        PayrollCommissionEmployeeCategoryException? categoryException) =>
        itemException is { IsActive: true, EmployeePercent: { } itemPercent } ? itemPercent
        : categoryException is { IsActive: true, EmployeePercent: { } categoryPercent }
            ? categoryPercent
            : general;

    /// <summary>نسبة حد الاستثناء الأخص أولاً، ثم القاعدة، والغياب بلا حد (0298).</summary>
    private static decimal? MaxPercentOfRevenue(decimal? general,
        PayrollCommissionEmployeeException? itemException,
        PayrollCommissionEmployeeCategoryException? categoryException) =>
        itemException is { IsActive: true, MaxPercentOfRevenue: { } itemMax } ? itemMax
        : categoryException is { IsActive: true, MaxPercentOfRevenue: { } categoryMax }
            ? categoryMax
            : general;

    private static decimal UnitValue(decimal general,
        PayrollCommissionEmployeeException? itemException,
        PayrollCommissionEmployeeCategoryException? categoryException) =>
        itemException is { IsActive: true, UnitValue: { } itemUnit } ? itemUnit
        : categoryException is { IsActive: true, UnitValue: { } categoryUnit } ? categoryUnit
        : general;
}

/// <summary>تحويل القاعدة الفائزة لصيغة حساب 0287 نفسها فلا تتكرر معادلة المبلغ.</summary>
public static class PayrollCommissionResolvedRuleExtensions
{
    public static PayrollCommissionItemRule ToEffectiveRule(
        this PayrollCommissionResolvedRule resolved) => new()
    {
        Id = resolved.RuleId,
        Method = resolved.Method,
        QuantityBasis = resolved.QuantityBasis,
        ProfitPercent = resolved.ProfitPercent,
        EmployeePercent = resolved.EmployeePercent,
        UnitValue = resolved.UnitValue,
        MaxPercentOfRevenue = resolved.MaxPercentOfRevenue,
        PayrollItemId = resolved.PayrollItemId,
        IsExcluded = resolved.IsExcluded,
        IsActive = true
    };
}

/// <summary>
/// أثر قاعدة تصنيف قبل حفظها (0290): كم سطر تنفيذ سيغطيه نطاقها، وكم موظف،
/// وما إيراده، وكم منهم معلّق اليوم في الدفتر. تُعرض في الشاشة قبل الحفظ
/// فلا تُفرَّج عمولات قديمة بلا علم.
/// </summary>
public sealed record PayrollCommissionCategoryImpact(
    int LinesCount, int EmployeesCount, decimal Revenue, int HeldCount);
