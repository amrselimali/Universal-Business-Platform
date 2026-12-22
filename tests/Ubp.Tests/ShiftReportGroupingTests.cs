using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

public sealed class ShiftReportGroupingTests
{
    private static readonly Guid Booking = Guid.NewGuid();
    private static readonly Guid Booking2 = Guid.NewGuid();
    private static readonly Guid Item = Guid.NewGuid();
    private static readonly Guid Emp = Guid.NewGuid();
    private static readonly Guid Emp2 = Guid.NewGuid();

    private static ShiftCollectionRow Exec(Guid booking, Guid emp, decimal revenue,
        decimal qty = 1, decimal meter = 0, string status = "paid") => new()
    {
        CustomerName = "زهرة عبد الصمد", BookingId = booking, ItemId = Item,
        EmployeeId = emp, EmployeeName = emp == Emp ? "دكتور دروب" : "منفذ آخر",
        ItemName = "باكدج بلصات", Revenue = revenue, Quantity = qty, MeterUnits = meter,
        UnitPrice = 0.56m, Source = "تنفيذ خدمة محجوزة", PaymentStatus = status,
    };

    private static ShiftCollectionRow Collect(Guid booking, decimal amount,
        string treasury = "نقدي") => new()
    {
        CustomerName = "زهرة عبد الصمد", BookingId = booking, ItemId = Item,
        ItemName = "باكدج بلصات × 5400", Collected = amount,
        TreasuryName = treasury, Source = "تحصيل/قبض",
    };

    [Fact]
    public void SameBookingServiceExecutor_RevenueAndCollection_OneRow()
    {
        var lines = new[] { Collect(Booking, 3000), Exec(Booking, Emp, 2455, 4419, 4419) };
        var grouped = ShiftReportGrouping.Group(lines);
        var row = Assert.Single(grouped);
        Assert.Equal(3000, row.Collected);
        Assert.Equal(2455, row.Revenue);
        Assert.Equal(4419, row.Quantity);
        Assert.Equal(4419, row.MeterUnits);
        Assert.Equal("paid", row.PaymentStatus);
        Assert.Equal("نقدي", row.TreasuryName);
    }

    [Fact]
    public void TwoBookings_SameService_StayTwoRows()
    {
        var lines = new[]
        {
            Collect(Booking, 100), Exec(Booking, Emp, 90),
            Collect(Booking2, 200), Exec(Booking2, Emp, 90),
        };
        var grouped = ShiftReportGrouping.Group(lines);
        Assert.Equal(2, grouped.Count);
        Assert.Equal(300, grouped.Sum(r => r.Collected));
        Assert.Equal(180, grouped.Sum(r => r.Revenue));
    }

    [Fact]
    public void TwoExecutors_RevenueStaysTwoRows_CollectionNotAttributed()
    {
        var lines = new[]
        {
            Collect(Booking, 500), Exec(Booking, Emp, 250), Exec(Booking, Emp2, 250),
        };
        var grouped = ShiftReportGrouping.Group(lines);
        Assert.Equal(3, grouped.Count);
        Assert.Equal(500, grouped.Sum(r => r.Collected));
        Assert.Equal(500, grouped.Sum(r => r.Revenue));
        Assert.Equal(2, grouped.Count(r => r.Revenue > 0));
    }

    [Fact]
    public void MultiplePaymentMethods_BreakdownUnderCollected()
    {
        var lines = new[]
        {
            Collect(Booking, 100, "نقدي"), Collect(Booking, 50, "فودافون كاش"),
            Exec(Booking, Emp, 150),
        };
        var row = Assert.Single(ShiftReportGrouping.Group(lines));
        Assert.Equal(150, row.Collected);
        Assert.Contains("نقدي: 100.00", row.TreasuryBreakdown);
        Assert.Contains("فودافون كاش: 50.00", row.TreasuryBreakdown);
    }

    [Fact]
    public void CollectionOnlyAndExecutionOnly_AndSpecialRows_StayDistinct()
    {
        var charge = Collect(Booking2, 90);
        charge.Source = "تحميل على موظف — دكتور دروب (جلسات موظفين)";
        var lines = new[] { Collect(Booking, 90), Exec(Booking2, Emp, 90), charge };
        var grouped = ShiftReportGrouping.Group(lines);
        Assert.Equal(3, grouped.Count);
        Assert.Equal(180, grouped.Sum(r => r.Collected));
    }
}
