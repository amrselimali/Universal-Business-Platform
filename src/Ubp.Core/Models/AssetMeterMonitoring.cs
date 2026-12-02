namespace Ubp.Core.Models;

/// <summary>
/// متابعة عداد جهاز (أصل ثابت له عداد) بنفس منطق شاشة «متابعة العدّاد»:
/// بداية المدة = آخر قراءة قبل الفترة + مسوداتها + تسوياتها، المستهلك = حركات القراءات
/// + استهلاك التنفيذات المسودة، التسويات، والرصيد المتوقع = بداية المدة + المستهلك + التسويات،
/// مقابل القراءة الفعلية — 0229.
/// </summary>
public sealed class AssetMeterMonitorRow
{
    public Guid AssetId { get; set; }
    public Guid BranchId { get; set; }
    public string? BranchName { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? MeterType { get; set; }

    /// <summary>بداية المدة (نفس عمود «بداية المدة» في متابعة العدّاد).</summary>
    public decimal Opening { get; set; }
    /// <summary>المستهلك (قراءات + تنفيذات مسودة) داخل الفترة.</summary>
    public decimal Consumed { get; set; }
    /// <summary>تسويات العدّاد داخل الفترة.</summary>
    public decimal Adjustments { get; set; }
    /// <summary>الحركات المسجَّلة = المستهلك + التسويات.</summary>
    public decimal Movement => Math.Round(Consumed + Adjustments, 2, MidpointRounding.AwayFromZero);
    /// <summary>المتوقع = الرصيد في متابعة العدّاد = بداية المدة + المستهلك + التسويات.</summary>
    public decimal Expected => Math.Round(Opening + Consumed + Adjustments, 2,
        MidpointRounding.AwayFromZero);

    /// <summary>آخر قراءة فعلية (يدوية) داخل الفترة — صفر إن لم تُسجَّل.</summary>
    public decimal Actual { get; set; }
    public DateTimeOffset? LastReadingAt { get; set; }
    public int Readings { get; set; }

    public decimal Difference => Math.Round(Actual - Expected, 2, MidpointRounding.AwayFromZero);
    public bool HasVariance => Difference != 0;
}

/// <summary>حركة عداد يوم: بداية اليوم + المستهلك + التسويات ⇒ المتوقع، مقابل القراءة الفعلية.</summary>
public sealed class AssetMeterDailyRow
{
    public DateTime Date { get; set; }
    public decimal Opening { get; set; }
    public decimal Consumed { get; set; }
    public decimal Adjustments { get; set; }
    public decimal Expected => Math.Round(Opening + Consumed + Adjustments, 2,
        MidpointRounding.AwayFromZero);
    public decimal? Actual { get; set; }
    public decimal? Difference { get; set; }
    public int Readings { get; set; }
    public bool HasReading => Actual is not null;
}

public sealed class AssetMeterDetail
{
    public AssetMeterMonitorRow Row { get; set; } = new();
    public IReadOnlyList<AssetMeterDailyRow> Days { get; set; } =
        Array.Empty<AssetMeterDailyRow>();
}
