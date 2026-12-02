namespace Ubp.Core.Models;

/// <summary>
/// متابعة عداد جهاز (أصل ثابت مُكوَّد وله عداد): رصيد أول المدة + الحركات المسجلة مقابل
/// القراءة الفعلية، والفرق بينهما — يُعرض في مركز الترحيل والمطابقات (0229).
/// </summary>
public sealed class AssetMeterMonitorRow
{
    public Guid AssetId { get; set; }
    public string Code { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? MeterType { get; set; }

    /// <summary>آخر قراءة فعلية (يدوية) قبل بداية الفترة.</summary>
    public decimal Opening { get; set; }
    /// <summary>الحركات المسجلة خلال الفترة (وحدات العدّاد من التنفيذات).</summary>
    public decimal Consumed { get; set; }
    /// <summary>آخر قراءة فعلية حتى نهاية الفترة.</summary>
    public decimal Actual { get; set; }
    public DateTimeOffset? LastReadingAt { get; set; }
    public int Readings { get; set; }

    public decimal Expected => Math.Round(Opening + Consumed, 2, MidpointRounding.AwayFromZero);
    /// <summary>الفرق = الفعلي − المتوقع (موجب زيادة / سالب عجز).</summary>
    public decimal Difference => Math.Round(Actual - Expected, 2, MidpointRounding.AwayFromZero);
    public bool HasVariance => Difference != 0;
}

/// <summary>حركة عداد يوم: المسجَّل والقراءة الفعلية والفرق — لتحليل سبب الفرق بالأيام.</summary>
public sealed class AssetMeterDailyRow
{
    public DateTime Date { get; set; }
    /// <summary>وحدات مسجَّلة في اليوم (تنفيذات).</summary>
    public decimal Consumed { get; set; }
    /// <summary>التراكمي المسجَّل حتى نهاية اليوم (شامل أول المدة).</summary>
    public decimal Expected { get; set; }
    /// <summary>آخر قراءة فعلية في اليوم (إن وُجدت).</summary>
    public decimal? Actual { get; set; }
    public decimal? Variance { get; set; }
    public int Readings { get; set; }
    public bool HasReading => Actual is not null;
}

public sealed class AssetMeterDetail
{
    public AssetMeterMonitorRow Row { get; set; } = new();
    public IReadOnlyList<AssetMeterDailyRow> Days { get; set; } =
        Array.Empty<AssetMeterDailyRow>();
}
