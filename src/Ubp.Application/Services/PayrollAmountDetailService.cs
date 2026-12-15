using System.Globalization;
using Dapper;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Application.Services;

/// <summary>
/// تفصيل رقم في نتائج دورة المرتبات بأسطر مصدره الفعلية عند الضغط عليه:
/// إضافي/غياب بسطر لكل يوم (دخول/خروج/مدة/سعر ساعة/قيمة اليوم)، عمولات
/// بكل عملية بتاريخها وحسابها، سلف وجزاءات بسطور استهلاكها في الدورة،
/// رسم إدارة بمكونات تحصيل الفرع، ضريبة وتأمين بوعائهما وشرائحهما،
/// والثابت بقيمته ومدخلاته. البيانات من مصادرها لفترة متغيرات الدورة
/// (مقصوصة عند القطع) وفرع الموظف/الدورة، بلا أرقام مخترعة: إن تعذّر
/// تفصيل بند ظهر سببه سطراً معلوماتياً. عرض فقط — لا تغيير أي حساب أو
/// صرف، ومجموع الأسطر غير المعلوماتية يطابق الرقم أو يظهر فرقه في الواجهة.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private readonly IDbConnectionFactory _factory;
    private readonly IPayrollConfigurationRepository _configuration;

    public PayrollAmountDetailService(IDbConnectionFactory factory,
        IPayrollConfigurationRepository configuration)
    {
        _factory = factory;
        _configuration = configuration;
    }

    private sealed class Context
    {
        public Guid RunId { get; set; }
        public Guid EmployeeId { get; set; }
        public Guid? BranchId { get; set; }
        public DateOnly SalaryTo { get; set; }
        public DateOnly VariablesFrom { get; set; }
        public DateOnly VariablesTo { get; set; }
        public string ItemCode { get; set; } = "";
        public decimal Amount { get; set; }
        public string? FormulaReference { get; set; }
        public string? ItemNameAr { get; set; }
        public string? ItemNameEn { get; set; }
    }

    /// <summary>أسطر مصدر الرقم المضغوط (قيمته بلا إشارة كما في سطر التفصيل).</summary>
    public async Task<IReadOnlyList<PayrollAmountDetailLine>> ListSourceLinesAsync(
        Guid runId, Guid employeeId, string itemCode, decimal amount,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var context = await connection.QuerySingleOrDefaultAsync<Context>(
            new CommandDefinition("""
                SELECT r.id AS RunId, @employeeId AS EmployeeId,
                    COALESCE(e.branch_id, r.branch_id) AS BranchId,
                    r.salary_to AS SalaryTo, r.variables_from AS VariablesFrom,
                    r.variables_to AS VariablesTo, @itemCode AS ItemCode,
                    @amount AS Amount,
                    (SELECT string_agg(d.formula_reference, ' | ')
                     FROM payroll_result_details d
                     JOIN payroll_results pr ON pr.id = d.payroll_result_id
                     WHERE pr.payroll_run_id = r.id AND pr.employee_id = @employeeId
                       AND upper(d.item_code) = upper(@itemCode)) AS FormulaReference,
                    pi.name_ar AS ItemNameAr, pi.name_en AS ItemNameEn
                FROM payroll_runs r
                LEFT JOIN employees e ON e.id = @employeeId
                LEFT JOIN payroll_items pi ON upper(pi.code) = upper(@itemCode)
                WHERE r.id = @runId
                """, new { runId, employeeId, itemCode, amount }, cancellationToken: ct));
        if (context is null) return Array.Empty<PayrollAmountDetailLine>();
        // نافذة المتغيرات مقصوصة عند قطع الدورة كما قرأها الحساب تماماً.
        var run = await connection.QuerySingleOrDefaultAsync<PayrollRun>(
            new CommandDefinition("""
                SELECT id AS Id, branch_id AS BranchId, salary_from AS SalaryFrom,
                    salary_to AS SalaryTo, variables_from AS VariablesFrom,
                    variables_to AS VariablesTo, cutoff_at AS CutoffAt
                FROM payroll_runs WHERE id = @runId
                """, new { runId }, cancellationToken: ct));
        if (run is not null)
            context.VariablesTo = PayrollWindow.ClampTo(
                run.VariablesFrom, run.VariablesTo, run.CutoffAt);

        var code = context.ItemCode.ToUpperInvariant();
        var reference = context.FormulaReference ?? "";
        if (code is "INCOME_TAX" or "INCOME_TAX_CREDIT" or "TAX_CREDIT_CARRIED"
            or "SOCIAL_INSURANCE_EMPLOYEE" or "SOCIAL_INSURANCE_EMPLOYER"
            or "HEALTH_INSURANCE_EMPLOYEE" or "HEALTH_INSURANCE_EMPLOYER"
            or "INSURABLE_BASE" or "HEALTH_INSURANCE_BASE" or "EMPLOYER_COST")
            return await StatutoryLinesAsync(connection, context, ct);
        if (code == PayrollInputsBuilder.OvertimeItemCode)
            return await AttendanceLinesAsync(connection, context, overtime: true, ct);
        if (code == PayrollInputsBuilder.AbsenceDeductionItemCode
            || (code == "LATE_DEDUCTION" && reference.Contains("ABSENCE",
                StringComparison.OrdinalIgnoreCase)))
            return await AttendanceLinesAsync(connection, context, overtime: false, ct);
        if (code is "LOAN_DEDUCTION" or "PENALTY_DEDUCTION")
            return await SettlementLinesAsync(connection, context, ct);
        if (await IsCommissionItemAsync(connection, code, ct))
            return await CommissionLinesAsync(connection, context, ct);
        if (reference.Contains(PayrollBranchAdminFee.FormulaCode,
                StringComparison.OrdinalIgnoreCase)
            || reference.Contains(PayrollBranchAdminFee.CollectionVariable,
                StringComparison.OrdinalIgnoreCase)
            || reference.Contains(PayrollBranchAdminFee.PercentVariable,
                StringComparison.OrdinalIgnoreCase))
            return await AdminFeeLinesAsync(connection, context, ct);
        return await GenericLinesAsync(connection, context, ct);
    }

    private static async Task<bool> IsCommissionItemAsync(
        System.Data.Common.DbConnection connection, string itemCode, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM payroll_commission_settings s
                           JOIN payroll_items i ON i.id = s.payroll_item_id
                           WHERE upper(i.code) = @itemCode)
            """, new { itemCode }, cancellationToken: ct));

    /// <summary>
    /// بند ثابت/عام: تسوياته اليدوية المعتمدة في فترة المتغيرات بسطورها
    /// وتواريخها، والباقي سطر بقيمته الثابتة/مدخل معادلته كما خُزن مرجعه
    /// عند الحساب. بند جلسات يعرض أيضاً أجور الجلسات المصروفة في الفترة
    /// سطوراً معلوماتية (تُصرف خارج المرتب فلا تدخل مجموعه).
    /// </summary>
    private async Task<IReadOnlyList<PayrollAmountDetailLine>> GenericLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var lines = await AdjustmentLinesAsync(connection, context, ct);
        var remainder = context.Amount - lines.Sum(l => l.Amount);
        if (remainder != 0m || lines.Count == 0)
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = context.ItemNameAr ?? context.ItemCode,
                TitleEn = context.ItemNameEn ?? context.ItemCode,
                InfoAr = "قيمة ثابتة/مدخل حساب كما خُزن عند الحساب: "
                         + (context.FormulaReference ?? "—"),
                InfoEn = "Fixed value / calculation input as stored at calculation: "
                         + (context.FormulaReference ?? "—"),
                Amount = remainder
            });
        var label = $"{context.ItemCode} {context.ItemNameAr} {context.ItemNameEn}";
        if (label.Contains("SESSION", StringComparison.OrdinalIgnoreCase)
            || label.Contains("جلس", StringComparison.Ordinal))
            lines.AddRange(await SessionFeeLinesAsync(connection, context, ct));
        return lines;
    }

    /// <summary>تسويات يدوية معتمدة مرتبطة بالبند في فترة المتغيرات.</summary>
    private static async Task<List<PayrollAmountDetailLine>> AdjustmentLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(DateOnly EffectiveDate, decimal Amount)>(
            new CommandDefinition("""
                SELECT a.effective_date AS EffectiveDate, a.amount AS Amount
                FROM payroll_adjustments a
                JOIN payroll_items pi ON pi.id = a.payroll_item_id
                WHERE a.employee_id = @EmployeeId AND upper(pi.code) = upper(@ItemCode)
                  AND lower(a.status) = 'approved'
                  AND a.effective_date BETWEEN @VariablesFrom AND @VariablesTo
                ORDER BY a.effective_date, a.id
                """, context, cancellationToken: ct));
        return rows.Select(r => new PayrollAmountDetailLine
        {
            Date = r.EffectiveDate,
            TitleAr = "تسوية يدوية معتمدة", TitleEn = "Approved manual adjustment",
            InfoAr = "مدخلة على البند في فترة المتغيرات",
            InfoEn = "Entered on the item in the variables period",
            Amount = r.Amount
        }).ToList();
    }

    /// <summary>أجور جلسات مصروفة للموظف في الفترة — معلوماتية خارج المرتب.</summary>
    private static async Task<IReadOnlyList<PayrollAmountDetailLine>> SessionFeeLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(
            DateOnly DocDate, string? DocNo, string TypeName,
            decimal? SessionsCount, decimal? UnitAmount, decimal Amount)>(
            new CommandDefinition("""
                SELECT x.doc_date AS DocDate, x.doc_no AS DocNo,
                    t.name_ar AS TypeName, x.sessions_count AS SessionsCount,
                    x.unit_amount AS UnitAmount, x.amount AS Amount
                FROM payroll_employee_expenses x
                JOIN payroll_employee_expense_types t ON t.id = x.expense_type_id
                WHERE x.employee_id = @EmployeeId AND t.is_session_fee
                  AND x.status = 'posted'
                  AND x.doc_date BETWEEN @VariablesFrom AND @VariablesTo
                ORDER BY x.doc_date, x.id
                """, context, cancellationToken: ct));
        return rows.Select(r => new PayrollAmountDetailLine
        {
            Date = r.DocDate, IsInfo = true,
            TitleAr = $"أجر جلسة {r.DocNo ?? ""}".Trim(),
            TitleEn = $"Session fee {r.DocNo ?? ""}".Trim(),
            InfoAr = $"{r.TypeName} · جلسات {N(r.SessionsCount ?? 0)}"
                     + $" × {N(r.UnitAmount ?? 0)} · مصروف خارج المرتب لا يدخل مجموعه",
            InfoEn = $"{r.TypeName} · Sessions {N(r.SessionsCount ?? 0)}"
                     + $" × {N(r.UnitAmount ?? 0)} · Paid outside salary, excluded from its total",
            Amount = r.Amount
        }).ToList();
    }

    private static PayrollAmountDetailLine Info(string ar, string en) => new()
    {
        TitleAr = "ملاحظة", TitleEn = "Note", InfoAr = ar, InfoEn = en, IsInfo = true
    };

    private static PayrollAmountDetailLine AmountLine(Context context) => new()
    {
        TitleAr = context.ItemNameAr ?? context.ItemCode,
        TitleEn = context.ItemNameEn ?? context.ItemCode,
        InfoAr = "الرقم كما حُسب في الدورة", InfoEn = "Amount as calculated in the run",
        Amount = context.Amount
    };

    internal static string N(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Time(TimeOnly? value) =>
        value?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "—";

    /// <summary>قيمة مفتاح في مرجع حساب مخزّن (key:value;key:value).</summary>
    internal static decimal? ReferenceValue(string? reference, string key)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        foreach (var part in reference.Split(';', '|', ','))
        {
            var pair = part.Trim().Split('=', ':');
            if (pair.Length == 2
                && string.Equals(pair[0].Trim(), key, StringComparison.OrdinalIgnoreCase)
                && decimal.TryParse(pair[1].Trim(), NumberStyles.Any,
                    CultureInfo.InvariantCulture, out var value))
                return value;
        }
        return null;
    }

    internal static string? ReferenceText(string? reference, string key)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        foreach (var part in reference.Split(';', '|'))
        {
            var pair = part.Trim().Split(':', 2);
            if (pair.Length == 2
                && string.Equals(pair[0].Trim(), key, StringComparison.OrdinalIgnoreCase))
                return pair[1].Trim();
        }
        return null;
    }
}
