namespace Ubp.Core.Models;

/// <summary>طرق تنسيب الشهر الجزئي: 'calendar' (أيام تقويمية) أو 'working_days' (أيام عمل).</summary>
public static class PayrollProrationMethods
{
    public const string Calendar = "calendar";
    public const string WorkingDays = "working_days";

    public static bool IsValid(string? value) => value is Calendar or WorkingDays;
    public static string Normalize(string? value) => IsValid(value) ? value! : Calendar;
}

/// <summary>
/// أيام عطلة نهاية الأسبوع مخزَّنة نصاً بأسماء إنجليزية مفصولة بفاصلة ("Friday,Saturday").
/// الافتراضي جمعة/سبت — مطابق لـ PayrollProration.DefaultWeekend.
/// </summary>
public static class PayrollWeekendDays
{
    public static readonly IReadOnlyList<DayOfWeek> Default = new[] { DayOfWeek.Friday, DayOfWeek.Saturday };

    public static IReadOnlyList<DayOfWeek> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<DayOfWeek>();
        var days = new List<DayOfWeek>();
        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<DayOfWeek>(token, ignoreCase: true, out var day) && !days.Contains(day))
                days.Add(day);
        return days;
    }

    /// <summary>كل الرموز أسماء أيام إنجليزية صالحة (أو النص فارغ/بلا قيمة)؟</summary>
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(token => Enum.TryParse<DayOfWeek>(token, ignoreCase: true, out _));
    }

    /// <summary>صيغة التخزين القانونية: أسماء إنجليزية مفصولة بفاصلة، أو null إن لم تُضبط.</summary>
    public static string? Format(IEnumerable<DayOfWeek>? days)
    {
        if (days is null) return null;
        var list = days.Distinct().OrderBy(d => d).Select(d => d.ToString()).ToList();
        return list.Count == 0 ? null : string.Join(",", list);
    }
}

/// <summary>أساس راتب خصم الغياب والإضافي — الراتب الإجمالي أو التأميني للعقد المعتمد.</summary>
public static class PayrollAttendanceBases
{
    public const string Gross = "gross";
    public const string Insurable = "insurable";

    public static bool IsValid(string? value) => value is Gross or Insurable;
    public static string Normalize(string? value) => IsValid(value) ? value! : Gross;
}

/// <summary>
/// معامل يوم عطلة نهاية الأسبوع عند احتساب حضور العطلة إضافياً — 0274:
/// double = 2 (ضعف)، overtime = نفس معامل الإضافي المضبوط، normal = دون مضاعفة (1).
/// </summary>
public static class PayrollWeekendMultiplierModes
{
    public const string Double = "double";
    public const string Overtime = "overtime";
    public const string Normal = "normal";

    public static readonly IReadOnlyList<string> All = new[] { Double, Overtime, Normal };

    public static bool IsValid(string? value) =>
        value is Double or Overtime or Normal;

    public static string Normalize(string? value) => IsValid(value) ? value! : Double;

    /// <summary>المعامل الفعلي: 2 أو معامل الإضافي أو 1 — ولا يكون سالباً.</summary>
    public static decimal Resolve(string? mode, decimal overtimeMultiplier) =>
        Normalize(mode) switch
        {
            Double => 2m,
            Overtime => Math.Max(0, overtimeMultiplier),
            _ => 1m
        };
}

/// <summary>
/// قاعدة خصم الغياب وأثر الإضافي — صف واحد على مستوى الشركة (جدول
/// payroll_attendance_settings، 0253)، على نمط payroll_loan_settings.
/// القاعدة الموثقة (أيام تقويمية، متسقة مع التنسيب القائم):
///   الأجر اليومي = راتب الأساس المنسَّب ÷ أيام فترة الدورة التقويمية؛
///   الأجر الساعي = الأجر اليومي ÷ ساعات يوم العمل؛
///   خصم الغياب = ساعات الغياب × الأجر الساعي، مقفولاً بالراتب الإجمالي المنسَّب كحد أقصى؛
///   مبلغ الإضافي = ساعات الإضافي × الأجر الساعي × معامل الإضافي،
///   وتغلب عليه قيمة يدوية مدخلة لبند الإضافي في الدورة إن وُجدت.
/// راتب الأساس: 'gross' (الإجمالي) أو 'insurable' (التأميني، وإن غاب فالإجمالي).
/// كل القيم يضبطها المستخدم من قسم «قاعدة خصم الغياب والإضافي» في شاشة الحضور —
/// لا ثوابت سلوك في الكود؛ والقيم أدناه هي افتراضيات القراءة عند غياب الصف فقط
/// (تطابق البذر في 0253) — عدا ساعات يوم العمل: بلا صف محفوظ تُقرأ صفراً
/// (غير مضبوطة) فيفشل الحساب بصوت عالٍ بدل استعمال 8 افتراضياً، والـ 8 تظهر
/// في الشاشة فقط كقيمة أولية للحقل.
/// </summary>
public sealed class PayrollAttendanceSettings
{
    /// <summary>تفعيل خصم الغياب (الافتراضي مفعّل) — عند التعطيل يصبح مبلغ الخصم صفراً.</summary>
    public bool AbsenceDeductionEnabled { get; set; } = true;
    /// <summary>'gross' (الراتب الإجمالي) أو 'insurable' (الراتب التأميني).</summary>
    public string AbsenceBasis { get; set; } = PayrollAttendanceBases.Gross;
    /// <summary>ساعات يوم العمل لتحويل ساعات الغياب/الإضافي إلى أيام (إلزامية؛ بلا قيمة يفشل الحساب).</summary>
    public decimal HoursPerDay { get; set; } = 8m;
    /// <summary>معامل أجر ساعة الإضافي (الافتراضي 1 — بلا مضاعفة).</summary>
    public decimal OvertimeMultiplier { get; set; } = 1m;
    /// <summary>طريقة تنسيب الشهر الجزئي: 'calendar' (أيام تقويمية) أو 'working_days' (أيام عمل).</summary>
    public string ProrationMethod { get; set; } = PayrollProrationMethods.Calendar;
    /// <summary>أيام عطلة نهاية الأسبوع بأسماء إنجليزية مفصولة بفاصلة، مثال "Friday,Saturday".</summary>
    public string? WeekendDays { get; set; } = "Friday,Saturday";

    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static PayrollAttendanceSettings Defaults() => new();
}
