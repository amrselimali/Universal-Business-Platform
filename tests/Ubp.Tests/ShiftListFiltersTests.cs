using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// شاشة الشفتات (0309): الفلتر الافتراضي «من يوم 24 في الشهر السابق» وإجمالي
/// «إجمالي تحصيلات الشفت» = مجموع الشفتات المعروضة بالفلاتر الحالية.
/// </summary>
public sealed class ShiftListFiltersTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void Default_from_is_the_24th_of_the_previous_month()
    {
        Assert.Equal(new DateTime(2026, 11, 24), ShiftListFilters.DefaultFrom(new DateTime(2026, 12, 16)));
        Assert.Equal(new DateTime(2026, 11, 24), ShiftListFilters.DefaultFrom(new DateTime(2026, 12, 1)));
        Assert.Equal(new DateTime(2026, 11, 24), ShiftListFilters.DefaultFrom(new DateTime(2026, 12, 31)));
        // بداية السنة: الشهر السابق هو ديسمبر من السنة الماضية.
        Assert.Equal(new DateTime(2025, 12, 24), ShiftListFilters.DefaultFrom(new DateTime(2026, 1, 5)));
        // مارس: الشهر السابق فبراير، ويوم 24 موجود دائماً.
        Assert.Equal(new DateTime(2026, 2, 24), ShiftListFilters.DefaultFrom(new DateTime(2026, 3, 31)));
    }

    [Fact]
    public void Receipts_total_is_the_sum_of_the_displayed_shifts()
    {
        var shifts = new List<Shift>
        {
            new() { Code = "S-1", ReceiptsTotal = 1200.50m },
            new() { Code = "S-2", ReceiptsTotal = 300m },
            new() { Code = "S-3", ReceiptsTotal = 0m }
        };

        Assert.Equal(1500.50m, ShiftListFilters.ReceiptsTotal(shifts));
        // قائمة فاضية (فلتر بلا نتائج) ⇒ صفر، لا خطأ.
        Assert.Equal(0m, ShiftListFilters.ReceiptsTotal(Array.Empty<Shift>()));
        // مجموع صف واحد = قيمة الصف نفسه.
        Assert.Equal(1200.50m, ShiftListFilters.ReceiptsTotal(shifts.Take(1)));
    }

    [Fact]
    public void Shifts_screen_uses_the_default_filter_and_shows_the_displayed_total()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot, "src", "Ubp.Web", "Pages", "Treasury",
            "Shifts.razor"));

        // الفلتر الافتراضي مربوط بالدالة المشتركة، لا بتاريخ ثابت في الشاشة.
        Assert.Contains("_from ??= ShiftListFilters.DefaultFrom(Fmt.Today)", page);
        // الإجمالي فوق عمود «إجمالي تحصيلات الشفت» ويُحسب من الصفوف المعروضة نفسها.
        Assert.Contains("ShiftListFilters.ReceiptsTotal(_items)", page);
        // ولا يتغيّر شيء آخر في العمود نفسه.
        Assert.Contains("@T.T(\"treasury.receipts_total\")", page);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
