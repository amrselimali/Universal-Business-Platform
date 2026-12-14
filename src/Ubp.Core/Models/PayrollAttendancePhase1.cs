namespace Ubp.Core.Models;

/// <summary>الحضور المعياري الاختياري لفرع (0286): وقت الوصول المعياري لحساب التأخير.</summary>
public sealed class BranchAttendanceStandard
{
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    /// <summary>وقت الوصول المعياري بصيغة HH:mm؛ null = بلا حضور معياري لهذا الفرع.</summary>
    public string? StandardArrivalTime { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>افتراضي فترة المرتب عند إنشاء دورة (0286): يوم بداية/نهاية، مثال 24-23.</summary>
public sealed class PayrollPeriodDefaults
{
    public bool IsEnabled { get; set; }
    public int StartDay { get; set; } = 1;
    public int EndDay { get; set; } = 31;

    /// <summary>
    /// الفترة الافتراضية التي تحتوي <paramref name="today"/> (أو التالية إن وقع اليوم
    /// في فجوة بين فترتين): البداية يوم <see cref="StartDay"/> والنهاية يوم
    /// <see cref="EndDay"/> في الشهر نفسه إن كان النهاية ≥ البداية، وإلا في الشهر
    /// التالي (24-23). اليوم يُقصّ على طول الشهر (31 في فبراير = آخر يوم فيه).
    /// </summary>
    public (DateOnly From, DateOnly To) Resolve(DateOnly today)
    {
        var startDay = Math.Clamp(StartDay, 1, 31);
        var endDay = Math.Clamp(EndDay, 1, 31);
        var periods = new List<(DateOnly From, DateOnly To)>();
        for (var offset = -3; offset <= 2; offset++)
        {
            var month = new DateOnly(today.Year, today.Month, 1).AddMonths(offset);
            var from = Clamped(month.Year, month.Month, startDay);
            var endMonth = endDay >= startDay ? month : month.AddMonths(1);
            var to = Clamped(endMonth.Year, endMonth.Month, endDay);
            if (to <= from) to = from.AddMonths(1).AddDays(-1);
            periods.Add((from, to));
        }
        periods.Sort((a, b) => a.From.CompareTo(b.From));
        foreach (var period in periods)
            if (period.From <= today && today <= period.To) return period;
        foreach (var period in periods)
            if (period.From > today) return period;
        return periods[^1];
    }

    private static DateOnly Clamped(int year, int month, int day) =>
        new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
}

/// <summary>اقتراح استكمال بصمة ناقصة (0286): وقتا دخول/خروج مقترحان واتجاه البصمة الموجودة.</summary>
public sealed record IncompletePunchSuggestion(
    TimeOnly SuggestedCheckIn, TimeOnly SuggestedCheckOut,
    string SuggestedDirection, string ReasonCode);

/// <summary>
/// استكمال البصمة الناقصة بساعات الموظف القياسية (0286) — منطق نقي:
/// الاتجاه المقترح للبصمة الواحدة من حد الوقت المضبوط إن وُجد (قبله دخول،
/// عنده/بعده خروج)، وإلا من قربها لنمط الموظف (وسيط دخوله/خروجه المعتاد)
/// أو لبداية/نهاية ورديته. الطرف الناقص = البصمة ± (الساعات القياسية + الراحة).
/// بلا ساعات قياسية (لا وردية مسندة) لا اقتراح — يلزم وقت فعلي يدخله المستخدم.
/// </summary>
public static class PayrollIncompletePunch
{
    public const string DirectionIn = "in";
    public const string DirectionOut = "out";

    public static IncompletePunchSuggestion? Suggest(
        TimeOnly punchTime, int standardMinutes, int breakMinutes,
        TimeOnly? thresholdTime, TimeOnly? patternIn, TimeOnly? patternOut)
    {
        if (standardMinutes <= 0) return null;
        var span = standardMinutes + Math.Max(0, breakMinutes);
        string direction;
        string reason;
        if (thresholdTime is { } threshold)
        {
            direction = punchTime < threshold ? DirectionIn : DirectionOut;
            reason = "threshold";
        }
        else if (patternIn is { } typicalIn && patternOut is { } typicalOut)
        {
            direction = Distance(punchTime, typicalIn) <= Distance(punchTime, typicalOut)
                ? DirectionIn : DirectionOut;
            reason = "pattern";
        }
        else
        {
            // بلا حد وبلا نمط: البصمة دخول افتراضياً (الطرف الناقص هو الخروج).
            direction = DirectionIn;
            reason = "default_in";
        }
        return direction == DirectionIn
            ? new IncompletePunchSuggestion(punchTime, punchTime.AddMinutes(span), direction, reason)
            : new IncompletePunchSuggestion(punchTime.AddMinutes(-span), punchTime, direction, reason);
    }

    /// <summary>المسافة الدائرية بالدقائق بين وقتين (يدعم الوردية الليلية).</summary>
    public static int Distance(TimeOnly a, TimeOnly b)
    {
        var diff = Math.Abs((a.Hour * 60 + a.Minute) - (b.Hour * 60 + b.Minute));
        return Math.Min(diff, 24 * 60 - diff);
    }

    /// <summary>وسيط أوقات (نمط الموظف) أو null إن لم توجد أوقات.</summary>
    public static TimeOnly? Median(IReadOnlyList<TimeOnly> times)
    {
        if (times.Count == 0) return null;
        var sorted = times.Select(t => t.Hour * 60 + t.Minute).OrderBy(m => m).ToList();
        var median = sorted[sorted.Count / 2];
        return new TimeOnly(median / 60, median % 60);
    }
}

/// <summary>حالة بصمة ناقصة للعرض قبل الحساب (0286): يومية بطرف واحد فقط.</summary>
public sealed class PayrollIncompletePunchCase
{
    public Guid AttendanceId { get; set; }
    public Guid EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeName { get; set; }
    public Guid? BranchId { get; set; }
    public string? BranchName { get; set; }
    public DateOnly WorkDate { get; set; }
    public TimeOnly? CheckIn { get; set; }
    public TimeOnly? CheckOut { get; set; }
    public decimal WorkedHours { get; set; }
    public string Status { get; set; } = "raw";
    /// <summary>ساعات الموظف القياسية من ورديته ذلك اليوم؛ 0 = لا ساعات قياسية (يلزم وقت فعلي).</summary>
    public decimal StandardHours { get; set; }
    public bool CompletionEnabled { get; set; }
    public TimeOnly? SuggestedCheckIn { get; set; }
    public TimeOnly? SuggestedCheckOut { get; set; }
    /// <summary>اتجاه البصمة الموجودة المقترح: in أو out.</summary>
    public string? SuggestedDirection { get; set; }
    public string? SuggestionReason { get; set; }
    // -- من وردية الموظف ذلك اليوم (لاقتراح الاستكمال) --
    public string? ShiftStartTime { get; set; }
    public string? ShiftEndTime { get; set; }
    public int ShiftBreakMinutes { get; set; }
    public string? IncompleteThresholdTime { get; set; }
}

/// <summary>التأخير بوقت الوصول (0286) — منطق نقي.</summary>
public static class PayrollArrivalLateness
{
    /// <summary>
    /// دقائق التأخير = وصول الموظف بعد الحضور المعياري مطروحاً منه السماح
    /// (سماح الموظف إن ضُبط وإلا سماح الوردية)، ولا تقل عن صفر ولا تتجاوز
    /// دقائق الوردية المجدولة إن عُرفت.
    /// </summary>
    public static int LateMinutes(TimeOnly checkIn, TimeOnly standardArrival,
        int graceMinutes, int scheduledMinutes)
    {
        var late = (checkIn.Hour * 60 + checkIn.Minute)
            - (standardArrival.Hour * 60 + standardArrival.Minute)
            - Math.Max(0, graceMinutes);
        // وصول قبل المعياري بساعات (وردية ليلية) ليس تأخيراً — القيمة السالبة صفر.
        late = Math.Max(0, late);
        return scheduledMinutes > 0 ? Math.Min(late, scheduledMinutes) : late;
    }
}
