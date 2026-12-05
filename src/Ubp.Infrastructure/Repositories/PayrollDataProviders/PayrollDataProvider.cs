using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// كتالوج مزودي بيانات المرتبات المسجلين — المصدر الوحيد المعتمد لأكواد
/// المزودين وأسماء متغيراتهم: شاشة ربط المصادر تعرض هذه القائمة فقط،
/// والمستودع يرفض حفظ مصدر بمزود خارجها، وخدمة المزودين تحلّ منها أسماء
/// المتغيرات. إضافة مزود جديد = صف هنا + تنفيذ IPayrollDataProvider +
/// تسجيله في ServiceRegistration — بلا أي قائمة أخرى تُحدَّث.
/// </summary>
public sealed record PayrollProviderDescriptor(
    string Code, string VariableName, string NameAr, bool SupportsIncludeCancelled);

public static class PayrollProviderCatalog
{
    public static readonly PayrollProviderDescriptor Bookings = new(
        "bookings", "BOOKINGS_TOTAL", "الحجوزات", SupportsIncludeCancelled: true);
    public static readonly PayrollProviderDescriptor BookingLines = new(
        "booking_lines", "BOOKING_LINES_TOTAL", "سطور الحجوزات", SupportsIncludeCancelled: true);
    public static readonly PayrollProviderDescriptor Execution = new(
        "execution", "EXECUTION_TOTAL", "التنفيذ", SupportsIncludeCancelled: true);
    public static readonly PayrollProviderDescriptor MeterAdjustments = new(
        "meter_adjustments", "METER_ADJUSTMENT_TOTAL", "تسويات العدادات",
        SupportsIncludeCancelled: false);

    /// <summary>المزودون المسجلون الأربعة — وهم وحدهم ما تعرضه شاشة ربط المصادر.</summary>
    public static readonly IReadOnlyList<PayrollProviderDescriptor> All = new[]
        { Bookings, BookingLines, Execution, MeterAdjustments };

    /// <summary>أكواد المزودين الثلاثة التي تقرأ المال نفسه (حجز/تنفيذ):
    /// استخدام اثنين منها معاً في معادلة واحدة يضاعف القيمة — يمنعه مدقق الصيغ.</summary>
    public static readonly IReadOnlyList<string> OverlappingMoneyVariables = new[]
        { Bookings.VariableName, BookingLines.VariableName, Execution.VariableName };

    public static bool IsRegistered(string? code) =>
        !string.IsNullOrWhiteSpace(code) && All.Any(x =>
            string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));

    public static bool TryGet(string? code, out PayrollProviderDescriptor descriptor)
    {
        descriptor = All.FirstOrDefault(x =>
            string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase))!;
        return descriptor is not null;
    }

    public static string? VariableNameFor(string? code) =>
        TryGet(code, out var descriptor) ? descriptor.VariableName : null;
}

/// <summary>أكواد التجميع الستة المعتمدة لمصادر بيانات المرتبات (نفسها في
/// PayrollDataProviderBase.AggregationSql وPayrollDataProviderService.KnownAggregations).</summary>
public static class PayrollDataProviderAggregations
{
    public static readonly IReadOnlyList<string> All = new[]
        { "sum", "count", "count_distinct", "avg", "min", "max" };

    public static bool IsValid(string? code) => !string.IsNullOrWhiteSpace(code) && All.Contains(code,
        StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// استعلام مزود بيانات مرتبات: موظف واحد داخل نافذة متغيرات الدورة، مع تعريف
/// المصدر (كود التجميع + تضمين الملغي) ونطاق الفرع.
/// </summary>
public sealed record PayrollProviderQuery(
    Guid EmployeeId,
    Guid? BranchId,
    DateOnly From,
    DateOnly To,
    PayrollDataSource Source);

/// <summary>
/// عقد مزود بيانات مرتبات واحد: كل مزود يعلن كوده (قيمة ProviderCode في
/// payroll_data_sources) واسم متغير المعادلة الذي يغذّيه، ويقرأ تجميعاً واحداً
/// من بيانات وحدته لموظف وفترة. لإضافة مزود جديد: نفّذ هذا العقد في ملف
/// جديد هنا وسجّله في ServiceRegistration (AddScoped&lt;IPayrollDataProvider&gt;)
/// — بلا أي تغيير في محرك الحساب أو في PayrollDataProviderService.
/// </summary>
public interface IPayrollDataProvider
{
    /// <summary>كود المزود — قيمة ProviderCode في تعريف المصدر (مثال: bookings).</summary>
    string Code { get; }

    /// <summary>اسم متغير المعادلة الذي يغذّيه المزود (مثال: BOOKINGS_TOTAL).</summary>
    string VariableName { get; }

    /// <summary>
    /// يقرأ تجميع المصدر لموظف وفترة، محترماً نطاق الفرع وعلامة IncludeCancelled.
    /// غياب البيانات ينتج صفراً (قيمة مجمّعة فعلية لا مصدر مفقوداً)؛
    /// وكود تجميع غير معروف يرفع ArgumentException بكود PAYROLL_SOURCE_AGGREGATION_UNKNOWN.
    /// </summary>
    Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default);
}

/// <summary>أساس مشترك للمزودين: بناء تعبير التجميع من AggregationCode + تنفيذ قراءة مجمّعة واحدة.</summary>
public abstract class PayrollDataProviderBase : IPayrollDataProvider
{
    protected readonly IDbConnectionFactory Factory;

    protected PayrollDataProviderBase(IDbConnectionFactory factory) => Factory = factory;

    public abstract string Code { get; }
    public abstract string VariableName { get; }
    public abstract Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default);

    /// <summary>
    /// تعبير التجميع: sum/avg/min/max على تعبير القيمة، count على الصفوف،
    /// count_distinct على مفتاح المستند الأب (حتى لا يُضاعف عدّ الأسطر مستنداً واحداً).
    /// </summary>
    protected static string AggregationSql(string valueExpression, string distinctExpression,
        string aggregationCode) => aggregationCode switch
    {
        "sum" => $"COALESCE(SUM({valueExpression}), 0)",
        "count" => "COUNT(*)::numeric",
        "count_distinct" => $"COUNT(DISTINCT {distinctExpression})::numeric",
        "avg" => $"COALESCE(AVG({valueExpression}), 0)",
        "min" => $"COALESCE(MIN({valueExpression}), 0)",
        "max" => $"COALESCE(MAX({valueExpression}), 0)",
        _ => throw new ArgumentException(
            $"PAYROLL_SOURCE_AGGREGATION_UNKNOWN: aggregation '{aggregationCode}' is not supported.",
            nameof(aggregationCode))
    };

    protected async Task<decimal> ReadAggregateAsync(string sql, object parameters,
        CancellationToken ct)
    {
        await using var connection = await Factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<decimal>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
    }
}

/// <summary>
/// مزود الحجوزات (code: bookings — متغير BOOKINGS_TOTAL):
/// مجموع/تجميع total_amount للحجوزات المسندة للموظف (assigned_employee_id)
/// بتاريخ الحجز داخل النافذة وفي فرع الموظف. افتراضياً تُستبعد الملغاة
/// والمنتهية (status IN 'cancelled','expired')؛ وIncludeCancelled=true يضمّها.
/// حجز المسودة (status='draft') مستبعد دائماً — غير مؤكد فلا يدخل قاعدة
/// العمولة حتى مع IncludeCancelled=true (المسودة ليست ملغاة).
/// المسندون التنفيذيون (booking_assignments role='executor') لا يُقرأون هنا:
/// إسناد إجمالي الحجز الكامل لهم مع المالك كان سيضاعف القيمة، وتقسيم الإجمالي
/// بينهم يحتاج قاعدة توزيع لم تُقرَّر بعد — والمالك (assigned_employee_id)
/// هو المرجع الواحد المعتمد.
/// </summary>
public sealed class BookingsPayrollDataProvider : PayrollDataProviderBase
{
    public BookingsPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.Bookings.Code;
    public override string VariableName => PayrollProviderCatalog.Bookings.VariableName;

    public override Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default)
    {
        var aggregate = AggregationSql("b.total_amount", "b.id", query.Source.AggregationCode);
        return ReadAggregateAsync($"""
            SELECT {aggregate}
            FROM bookings b
            WHERE b.assigned_employee_id = @employeeId
              AND b.booking_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR b.branch_id = @branchId)
              AND b.status NOT IN ('draft')
              AND (@includeCancelled OR b.status NOT IN ('cancelled', 'expired'))
            """, new
        {
            employeeId = query.EmployeeId, branchId = query.BranchId,
            from = query.From, to = query.To, includeCancelled = query.Source.IncludeCancelled
        }, ct);
    }
}

/// <summary>
/// مزود سطور الحجز (code: booking_lines — متغير BOOKING_LINES_TOTAL):
/// مجموع/تجميع total_amount لسطور الحجز المسندة للموظف مباشرة
/// (booking_lines.employee_id — 0084) بتاريخ الحجز الأب داخل النافذة.
/// سطور الهدية (operation_type='gift') قيمتها صفر عادة فلا تؤثر، وسطور العلاج
/// ('treatment') تُقرأ بقيمتها الكاملة. فلتر الإلغاء على حالة الحجز الأب.
/// تنبيه: هذه قراءة بديلة لنفس حجوزات مزود bookings لا مضافة إليها —
/// استخدام المتغيرين معاً في معادلة واحدة يضاعف القيمة.
/// </summary>
public sealed class BookingLinesPayrollDataProvider : PayrollDataProviderBase
{
    public BookingLinesPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.BookingLines.Code;
    public override string VariableName => PayrollProviderCatalog.BookingLines.VariableName;

    public override Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default)
    {
        var aggregate = AggregationSql("bl.total_amount", "bl.booking_id", query.Source.AggregationCode);
        return ReadAggregateAsync($"""
            SELECT {aggregate}
            FROM booking_lines bl
            JOIN bookings b ON b.id = bl.booking_id
            WHERE bl.employee_id = @employeeId
              AND b.booking_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR b.branch_id = @branchId)
              AND b.status NOT IN ('draft')
              AND (@includeCancelled OR b.status NOT IN ('cancelled', 'expired'))
            """, new
        {
            employeeId = query.EmployeeId, branchId = query.BranchId,
            from = query.From, to = query.To, includeCancelled = query.Source.IncludeCancelled
        }, ct);
    }
}

/// <summary>
/// مزود التنفيذ (code: execution — متغير EXECUTION_TOTAL):
/// مجموع/تجميع قيمة سطور التنفيذ المنسوبة للمنفذ (booking_execution_lines.
/// employee_id — 0088، أدق منفذ) بتاريخ التنفيذ داخل النافذة.
/// القيمة: net_amount (الصافي بلا ضريبة — أساس العمولة) وإلا total_amount.
/// تُقرأ التنفيذات المرحّلة فقط (status='posted')؛ المسودة مستبعدة دائماً
/// (ليست نهائية)، والملغاة تُضمّ فقط مع IncludeCancelled=true.
/// التنفيذات المعكوسة (is_reversed) مستبعدة دائماً، وإيصالاها العكسي/المعدّل
/// (REVERSAL/ADJUSTED بقيم سالبة/جديدة) يُقرآن — فيكون صافي المعكوس صفراً
/// والمعدّل بقيمته الجديدة وحدها. تنبيه: التنفيذ جزء من الحجز نفسه،
/// فلا يُجمع EXECUTION_TOTAL مع BOOKINGS_TOTAL في معادلة واحدة.
/// </summary>
public sealed class ExecutionPayrollDataProvider : PayrollDataProviderBase
{
    public ExecutionPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.Execution.Code;
    public override string VariableName => PayrollProviderCatalog.Execution.VariableName;

    public override Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default)
    {
        var aggregate = AggregationSql("COALESCE(el.net_amount, el.total_amount, 0)",
            "el.execution_id", query.Source.AggregationCode);
        return ReadAggregateAsync($"""
            SELECT {aggregate}
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE el.employee_id = @employeeId
              AND be.execution_date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR be.branch_id = @branchId)
              AND NOT be.is_reversed
              AND (be.status = 'posted'
                   OR (@includeCancelled AND be.status IN ('cancelled', 'reversed')))
            """, new
        {
            employeeId = query.EmployeeId, branchId = query.BranchId,
            from = query.From, to = query.To, includeCancelled = query.Source.IncludeCancelled
        }, ct);
    }
}

/// <summary>
/// مزود تسويات عدّاد الأصول (code: meter_adjustments — متغير METER_ADJUSTMENT_TOTAL):
/// مجموع/تجميع total_amount لتسويات العدّاد المحمّلة على الموظف
/// (asset_meter_adjustments.employee_id — 0230، charge_type='EMPLOYEE')
/// بتاريخ التسوية داخل النافذة، وفرع الأصل (fixed_assets.branch_id).
/// هذه التسويات موصولة محاسبياً فقط (قيد meter_adjustment على حساب الجزاءات)
/// ولا تنشئ صفاً في employee_penalties، فلا يراها PENALTY_DEDUCTION إطلاقاً —
/// والمزود هنا هو ربطها الوحيد بالمرتبات. القيمة بإشارتها (سالبة عند وحدات سالبة).
/// بلا حالة إلغاء في الجدول (لا عمود status في asset_meter_adjustments)،
/// فعلامة IncludeCancelled بلا أثر هنا إطلاقاً: الكتالوج يعلن
/// SupportsIncludeCancelled=false، وشاشة ربط المصادر تعطل مربع الاختيار
/// عند اختيار هذا المزود وتجبر القيمة false عند الحفظ.
/// تنبيه ازدواج مستقبلي: إن أنشأت التسويات يوماً صفوف جزاءات، صار
/// METER_ADJUSTMENT_TOTAL + PENALTY_DEDUCTION ازدواجاً — يُراجَع المزود حينها.
/// </summary>
public sealed class MeterAdjustmentPayrollDataProvider : PayrollDataProviderBase
{
    public MeterAdjustmentPayrollDataProvider(IDbConnectionFactory factory) : base(factory) { }

    public override string Code => PayrollProviderCatalog.MeterAdjustments.Code;
    public override string VariableName => PayrollProviderCatalog.MeterAdjustments.VariableName;

    public override Task<decimal> ReadAsync(PayrollProviderQuery query, CancellationToken ct = default)
    {
        var aggregate = AggregationSql("am.total_amount", "am.asset_id", query.Source.AggregationCode);
        return ReadAggregateAsync($"""
            SELECT {aggregate}
            FROM asset_meter_adjustments am
            JOIN fixed_assets fa ON fa.id = am.asset_id
            WHERE am.employee_id = @employeeId
              AND am.charge_type = 'EMPLOYEE'
              AND am.adjusted_at::date BETWEEN @from AND @to
              AND (@branchId::uuid IS NULL OR fa.branch_id = @branchId)
            """, new
        {
            employeeId = query.EmployeeId, branchId = query.BranchId,
            from = query.From, to = query.To
        }, ct);
    }
}
