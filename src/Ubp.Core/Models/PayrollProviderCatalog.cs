namespace Ubp.Core.Models;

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
    /// <summary>تحصيل الفرع بإقفال الشفت — أساس نسبة الإدارة (0291).</summary>
    public static readonly PayrollProviderDescriptor BranchCollection = new(
        "branch_collection", PayrollBranchAdminFee.CollectionVariable, "تحصيل الفرع",
        SupportsIncludeCancelled: false);
    /// <summary>نسبة الموظف على فرعه من جدول نسب الإدارة (0291).</summary>
    public static readonly PayrollProviderDescriptor BranchAdminRate = new(
        "branch_admin_rate", PayrollBranchAdminFee.PercentVariable, "نسبة إدارة الفرع",
        SupportsIncludeCancelled: false);

    /// <summary>المزودون المسجلون — وهم وحدهم ما تعرضه شاشة ربط المصادر.</summary>
    public static readonly IReadOnlyList<PayrollProviderDescriptor> All = new[]
        { Bookings, BookingLines, Execution, MeterAdjustments, BranchCollection, BranchAdminRate };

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
