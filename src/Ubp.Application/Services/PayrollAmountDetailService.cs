using System.Globalization;
using Dapper;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Security;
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
    // رؤية الإدارة العليا (0326) — الافتراضي الإخفاء.
    private readonly SeniorVisibilityContext _seniorContext;

    public PayrollAmountDetailService(IDbConnectionFactory factory,
        IPayrollConfigurationRepository configuration,
        SeniorVisibilityContext? seniorContext = null)
    {
        _factory = factory;
        _configuration = configuration;
        _seniorContext = seniorContext ?? new SeniorVisibilityContext();
    }

    private sealed class Context
    {
        public Guid RunId { get; set; }
        public Guid EmployeeId { get; set; }
        public Guid? BranchId { get; set; }
        public DateOnly SalaryFrom { get; set; }
        public DateOnly SalaryTo { get; set; }
        public decimal GrossAmount { get; set; }
        public decimal DeductionsAmount { get; set; }
        public decimal NetAmount { get; set; }
        public DateOnly VariablesFrom { get; set; }
        public DateOnly VariablesTo { get; set; }
        public string ItemCode { get; set; } = "";
        public decimal Amount { get; set; }
        public string? FormulaReference { get; set; }
        public Guid? ItemId { get; set; }
        public Guid? GeneralCommissionItemId { get; set; }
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
                    r.salary_from AS SalaryFrom, r.salary_to AS SalaryTo,
                    COALESCE(pr0.gross_amount, 0) AS GrossAmount,
                    COALESCE(pr0.deductions_amount, 0) AS DeductionsAmount,
                    COALESCE(pr0.net_amount, 0) AS NetAmount,
                    r.variables_from AS VariablesFrom,
                    r.variables_to AS VariablesTo, @itemCode AS ItemCode,
                    @amount AS Amount,
                    (SELECT string_agg(d.formula_reference, ' | ')
                     FROM payroll_result_details d
                     JOIN payroll_results pr ON pr.id = d.payroll_result_id
                     WHERE pr.payroll_run_id = r.id AND pr.employee_id = @employeeId
                       AND upper(d.item_code) = upper(@itemCode)) AS FormulaReference,
                    pi.id AS ItemId,
                    (SELECT payroll_item_id FROM payroll_commission_settings
                     WHERE id = 1) AS GeneralCommissionItemId,
                    pi.name_ar AS ItemNameAr, pi.name_en AS ItemNameEn
                FROM payroll_runs r
                LEFT JOIN payroll_results pr0 ON pr0.payroll_run_id = r.id
                    AND pr0.employee_id = @employeeId
                LEFT JOIN employees e ON e.id = @employeeId
                LEFT JOIN payroll_items pi ON upper(pi.code) = upper(@itemCode)
                WHERE r.id = @runId
                  AND (@canViewSenior OR NOT COALESCE(e.is_senior_management, false))
                """, new
                {
                    runId, employeeId, itemCode, amount,
                    canViewSenior = _seniorContext.CanViewSeniorManagement
                }, cancellationToken: ct));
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
        var lines = await DispatchAsync(connection, context, code, reference, ct);
        return WithDifference(lines, context);
    }

    private async Task<IReadOnlyList<PayrollAmountDetailLine>> DispatchAsync(
        System.Data.Common.DbConnection connection, Context context, string code,
        string reference, CancellationToken ct)
    {
        if (code == "NET_ROUNDING") return RoundingLines(context);
        if (code == "BASIC") return BasicLines(context);
        if (code.EndsWith("_EMPLOYEE_SHARE", StringComparison.Ordinal))
            return EmployerShareLines(context);
        if (code is "INCOME_TAX" or "INCOME_TAX_CREDIT" or "TAX_CREDIT_CARRIED"
            or "SOCIAL_INSURANCE_EMPLOYEE" or "SOCIAL_INSURANCE_EMPLOYER"
            or "HEALTH_INSURANCE_EMPLOYEE" or "HEALTH_INSURANCE_EMPLOYER"
            or "INSURABLE_BASE" or "HEALTH_INSURANCE_BASE" or "EMPLOYER_COST")
            return await StatutoryLinesAsync(connection, context, ct);
        if (code == PayrollInputsBuilder.OvertimeItemCode)
            return await AttendanceLinesAsync(connection, context, overtime: true, ct);
        if (code == PayrollInputsBuilder.LateDeductionItemCode)
            return await AttendanceLinesAsync(connection, context, overtime: false, ct, lateness: true);
        if (code == PayrollInputsBuilder.AbsenceDeductionItemCode
            || (reference.Contains("ABSENCE_HOURS", StringComparison.OrdinalIgnoreCase)
                && !reference.Contains("OVERTIME", StringComparison.OrdinalIgnoreCase)))
            return await AttendanceLinesAsync(connection, context, overtime: false, ct);
        if (code is "LOAN_DEDUCTION" or "PENALTY_DEDUCTION" or "EMPLOYEE_SESSION_DEDUCTION")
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
        if (await MeterUnitsLinesAsync(connection, context, ct)
            is { } meterUnits)
            return meterUnits;
        if (await WorkedHoursLinesAsync(connection, context, code, ct)
            is { } workedHours)
            return workedHours;
        return await GenericLinesAsync(connection, context, ct);
    }

    private static async Task<bool> IsCommissionItemAsync(
        System.Data.Common.DbConnection connection, string itemCode, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM payroll_items i
                           WHERE upper(i.code) = @itemCode
                             AND (i.id = (SELECT payroll_item_id
                                          FROM payroll_commission_settings WHERE id = 1)
                                  OR EXISTS (SELECT 1 FROM payroll_commission_item_rules r
                                             WHERE r.payroll_item_id = i.id)
                                  OR EXISTS (SELECT 1 FROM payroll_commission_category_rules r
                                             WHERE r.payroll_item_id = i.id)
                                  OR EXISTS (SELECT 1 FROM payroll_commission_entries e
                                             WHERE e.payroll_item_id = i.id)))
            """, new { itemCode }, cancellationToken: ct));

    /// <summary>بند ثابت/نسبة/معادلة: مدخلاته المخزنة وخلية ملفه وتسوياته سطراً سطراً.</summary>
    private async Task<IReadOnlyList<PayrollAmountDetailLine>> GenericLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var lines = new List<PayrollAmountDetailLine>();
        // مدخلات الحساب كما خُزنت عند الحساب سطراً سطراً: نسبة وأساسها،
        // معادلة ومتغيراتها بقيمها، حدود ومدخل ثابت — لا مرجع خام مجمّع.
        foreach (var segment in (context.FormulaReference ?? "")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (segment.StartsWith("item:", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
                continue;
            lines.Add(new PayrollAmountDetailLine
            {
                IsInfo = true, TitleAr = segment, TitleEn = segment,
                InfoAr = "مدخل حساب كما خُزن عند الحساب",
                InfoEn = "Calculation input as stored at calculation"
            });
        }
        var cell = await connection.QuerySingleOrDefaultAsync<(decimal Amount, bool IsActive)?>(
            new CommandDefinition("""
                SELECT ei.amount AS Amount, ei.is_active AS IsActive
                FROM payroll_employee_items ei
                JOIN payroll_items pi ON pi.id = ei.payroll_item_id
                WHERE ei.employee_id = @EmployeeId AND upper(pi.code) = upper(@ItemCode)
                """, context, cancellationToken: ct));
        if (cell is { IsActive: true } fixedCell)
            lines.Add(new PayrollAmountDetailLine
            {
                IsInfo = true,
                TitleAr = $"قيمة خلية البند في ملف الموظف {N(fixedCell.Amount)}",
                TitleEn = $"Employee item cell value {N(fixedCell.Amount)}",
                InfoAr = "تُنسَّب بعامل فترة الراتب عند الحساب إن كانت الفترة جزئية",
                InfoEn = "Prorated by the salary-period factor at calculation if partial",
                Amount = fixedCell.Amount
            });
        lines.AddRange(await AdjustmentLinesAsync(connection, context, ct));
        var remainder = context.Amount - lines.Where(l => !l.IsInfo).Sum(l => l.Amount);
        if (remainder != 0m || lines.All(l => l.IsInfo))
            lines.Add(new PayrollAmountDetailLine
            {
                TitleAr = context.ItemNameAr ?? context.ItemCode,
                TitleEn = context.ItemNameEn ?? context.ItemCode,
                InfoAr = "قيمة البند المحسوبة من مدخلاته أعلاه كما خُزنت عند الحساب",
                InfoEn = "Item amount computed from its inputs above as stored at calculation",
                Amount = remainder
            });
        var label = $"{context.ItemCode} {context.ItemNameAr} {context.ItemNameEn}";
        if (label.Contains("SESSION", StringComparison.OrdinalIgnoreCase)
            || label.Contains("جلس", StringComparison.Ordinal))
            lines.AddRange(await SessionFeeLinesAsync(connection, context, ct));
        return lines;
    }

    /// <summary>تسويات البند التي دخلت هذه الدورة (ولو سريانها قبل فترة متغيراتها
    /// معلّقة من دورة سابقة)، والمعتمدة في الفترة قبل إعادة الحساب.</summary>
    private static async Task<List<PayrollAmountDetailLine>> AdjustmentLinesAsync(
        System.Data.Common.DbConnection connection, Context context, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(DateOnly EffectiveDate, decimal Amount)>(
            new CommandDefinition("""
                SELECT a.effective_date AS EffectiveDate, a.amount AS Amount
                FROM payroll_adjustments a
                JOIN payroll_items pi ON pi.id = a.payroll_item_id
                WHERE a.employee_id = @EmployeeId AND upper(pi.code) = upper(@ItemCode)
                  AND ((lower(a.status) = 'calculated' AND a.calculated_in_run_id = @RunId)
                       OR (lower(a.status) = 'approved'
                           AND a.effective_date BETWEEN @VariablesFrom AND @VariablesTo))
                ORDER BY a.effective_date, a.id
                """, context, cancellationToken: ct));
        var lines = rows.Select(r => new PayrollAmountDetailLine
        {
            Date = r.EffectiveDate,
            TitleAr = "تسوية يدوية معتمدة", TitleEn = "Approved manual adjustment",
            InfoAr = "مدخلة على البند في فترة المتغيرات",
            InfoEn = "Entered on the item in the variables period",
            Amount = r.Amount
        }).ToList();
        // تسوية يدوية «ضمن المرتب» مرتبطة بهذه الدورة وبندها: دخلت مبلغه
        // في الاحتساب، فتظهر سطراً في تفاصيله لا سطر فرق.
        var settlements = await connection.QueryAsync<(DateOnly SettleDate, decimal Amount)>(
            new CommandDefinition("""
                SELECT s.settle_date AS SettleDate, s.amount AS Amount
                FROM employee_advance_settlements s
                JOIN payroll_items pi ON pi.id = s.payroll_item_id
                WHERE s.employee_id = @EmployeeId AND upper(pi.code) = upper(@ItemCode)
                  AND s.payroll_run_id = @RunId
                  AND s.method = 'payroll' AND s.origin = 'manual'
                ORDER BY s.settle_date, s.id
                """, context, cancellationToken: ct));
        lines.AddRange(settlements.Select(r => new PayrollAmountDetailLine
        {
            Date = r.SettleDate,
            TitleAr = "تسوية ضمن المرتب", TitleEn = "Payroll settlement",
            InfoAr = "محمّلة على البند في هذه الدورة",
            InfoEn = "Charged to the item in this run",
            Amount = r.Amount
        }));
        return lines;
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
