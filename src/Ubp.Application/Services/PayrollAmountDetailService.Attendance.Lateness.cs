using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// (0295) أسطر تفصيل خصم التأخير وحده — كانت مدمجة في سطر «غياب/تأخير اليوم»،
/// وهي الآن سطر لكل يوم له ساعات تأخير مسجّلة، بنفس سعر الساعة المستخدم في
/// الغياب، ومعلوماتية بقيمة صفر عند تعطيل مفتاح خصم التأخير في سياسة الوردية.
/// </summary>
public sealed partial class PayrollAmountDetailService
{
    private void AddLatenessLines(List<PayrollAmountDetailLine> lines,
        IReadOnlyList<PayrollAttendanceDaily> attendance, AttendanceBasis basis,
        IReadOnlyDictionary<DateOnly, (string Ar, string En)> scheduled)
    {
        var enabled = basis.LatenessEnabled;
        if (!enabled)
            lines.Add(Info(
                "خصم التأخير معطّل في سياسة الوردية، فمكونات التأخير التالية معلوماتية بقيمة صفر في الحساب.",
                "Lateness deduction is off in the shift policy; the components below are informational at zero in the calculation."));
        decimal Value(decimal hours) => enabled ? Round2(hours * basis.HourlyRate) : 0m;

        foreach (var day in attendance.Where(d => d.LateHours > 0))
            lines.Add(new PayrollAmountDetailLine
            {
                Date = day.WorkDate, IsInfo = !enabled,
                TitleAr = "تأخير اليوم", TitleEn = "Day lateness",
                InfoAr = $"دخول {Time(day.CheckIn)} · خروج {Time(day.CheckOut)} · "
                         + $"حضور {N(day.WorkedHours)} س · مدة التأخير {N(day.LateHours)} س"
                         + $" × سعر الساعة {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).Ar,
                InfoEn = $"In {Time(day.CheckIn)} · Out {Time(day.CheckOut)} · "
                         + $"Worked {N(day.WorkedHours)} h · Lateness {N(day.LateHours)} h"
                         + $" × hourly rate {Rate(basis.HourlyRate)}"
                         + ScheduledText(scheduled, day.WorkDate).En,
                Amount = Value(day.LateHours)
            });
        if (lines.Count == 1)
            lines.Add(Info("لا ساعات تأخير مسجّلة في يومية الحضور لفترة متغيرات الدورة.",
                "No lateness hours in the attendance daily for the variables period."));
    }
}
