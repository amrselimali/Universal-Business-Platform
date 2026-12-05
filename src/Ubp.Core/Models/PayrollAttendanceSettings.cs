namespace Ubp.Core.Models;

/// <summary>أساس راتب خصم الغياب والإضافي — الراتب الإجمالي أو التأميني للعقد المعتمد.</summary>
public static class PayrollAttendanceBases
{
    public const string Gross = "gross";
    public const string Insurable = "insurable";

    public static bool IsValid(string? value) => value is Gross or Insurable;
    public static string Normalize(string? value) => IsValid(value) ? value! : Gross;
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
/// (تطابق البذر في 0253).
/// </summary>
public sealed class PayrollAttendanceSettings
{
    /// <summary>تفعيل خصم الغياب (الافتراضي مفعّل) — عند التعطيل يصبح مبلغ الخصم صفراً.</summary>
    public bool AbsenceDeductionEnabled { get; set; } = true;
    /// <summary>'gross' (الراتب الإجمالي) أو 'insurable' (الراتب التأميني).</summary>
    public string AbsenceBasis { get; set; } = PayrollAttendanceBases.Gross;
    /// <summary>ساعات يوم العمل لتحويل ساعات الغياب/الإضافي إلى أيام (الافتراضي 8).</summary>
    public decimal HoursPerDay { get; set; } = 8m;
    /// <summary>معامل أجر ساعة الإضافي (الافتراضي 1 — بلا مضاعفة).</summary>
    public decimal OvertimeMultiplier { get; set; } = 1m;
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static PayrollAttendanceSettings Defaults() => new();
}
