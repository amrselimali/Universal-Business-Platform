using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حفظ تجميعات بنود تقارير المرتبات لكل مستخدم (0310): أكثر من
/// عمود تجميع بسجل المرتبات وأكثر من سطر بالقسيمة تُحفظ وتُسترجع
/// كما هي للمرات القادمة، منفصلة لكل مستخدم ولكل سطح، والتعديل
/// والحذف بالحفظ الكامل، وبند في عمودين مرفوض قبل أي حفظ.
/// </summary>
public sealed class PayrollReportGroupingDbTests
{
    private static PayrollReportGroupingService Service(IsolatedDb db) =>
        new(new PayrollReportGroupingRepository(db.Factory));

    private static PayrollReportGrouping Group(string name,
        params string[] codes) => new()
    {
        Name = name, ItemCodes = codes.ToList()
    };

    [Fact]
    public async Task Save_and_reload_multiple_groups_per_user_and_surface()
    {
        await using var db = await IsolatedDb.CreateAsync("grp");
        var service = Service(db);
        var userId = await db.CreateAdminAsync();

        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Register, new[]
            {
                Group("إضافات", "BASIC", "OVERTIME"),
                Group("أخرى", "ABSENCE", "NET_ITEM")
            });
        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Payslip, new[]
            {
                Group("حضور", "OVERTIME", "ABSENCE")
            });

        var register = await service.ListAsync(userId,
            PayrollReportGroupingSurfaces.Register);
        Assert.Equal(2, register.Count);
        Assert.Equal("إضافات", register[0].Name);
        Assert.Equal(new[] { "BASIC", "OVERTIME" }, register[0].ItemCodes);
        Assert.Equal("أخرى", register[1].Name);
        Assert.Equal(new[] { "ABSENCE", "NET_ITEM" }, register[1].ItemCodes);

        var payslip = await service.ListAsync(userId,
            PayrollReportGroupingSurfaces.Payslip);
        Assert.Single(payslip);
        Assert.Equal(new[] { "OVERTIME", "ABSENCE" }, payslip[0].ItemCodes);

        // مستخدم آخر لا يرى تجميعات غيره.
        var other = await service.ListAsync(Guid.NewGuid(),
            PayrollReportGroupingSurfaces.Register);
        Assert.Empty(other);
    }

    [Fact]
    public async Task Edit_and_delete_groupings_by_full_save()
    {
        await using var db = await IsolatedDb.CreateAsync("grp2");
        var service = Service(db);
        var userId = await db.CreateAdminAsync();

        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Register, new[]
            {
                Group("أ", "BASIC"), Group("ب", "OVERTIME")
            });
        // تعديل الأول وحذف الثاني.
        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Register, new[]
            {
                Group("أ المعدّل", "BASIC", "ABSENCE")
            });

        var loaded = await service.ListAsync(userId,
            PayrollReportGroupingSurfaces.Register);
        Assert.Single(loaded);
        Assert.Equal("أ المعدّل", loaded[0].Name);
        Assert.Equal(new[] { "BASIC", "ABSENCE" }, loaded[0].ItemCodes);

        // حذف الكل: حفظ فارغ يرجع بلا تجميعات.
        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Register,
            Array.Empty<PayrollReportGrouping>());
        Assert.Empty(await service.ListAsync(userId,
            PayrollReportGroupingSurfaces.Register));
    }

    [Fact]
    public async Task Item_in_two_groups_is_rejected_without_saving()
    {
        await using var db = await IsolatedDb.CreateAsync("grp3");
        var service = Service(db);
        var userId = await db.CreateAdminAsync();

        await service.SaveAsync(userId,
            PayrollReportGroupingSurfaces.Register, new[]
            {
                Group("أ", "BASIC")
            });
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            service.SaveAsync(userId,
                PayrollReportGroupingSurfaces.Register, new[]
                {
                    Group("أ", "BASIC", "OVERTIME"),
                    Group("ب", "OVERTIME", "ABSENCE")
                }));
        Assert.Equal("payroll.reports.group_item_duplicate", ex.Code);

        // الحفظ المرفوض لم يمسّ المحفوظ قبلاً.
        var loaded = await service.ListAsync(userId,
            PayrollReportGroupingSurfaces.Register);
        Assert.Single(loaded);
        Assert.Equal(new[] { "BASIC" }, loaded[0].ItemCodes);
    }
}
