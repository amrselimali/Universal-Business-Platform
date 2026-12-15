using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// الكود اليدوي لترتيب بنود المرتبات في الأعمدة والكشوف (0293):
/// يُحفظ ويُمسح من شاشة بنود المرتبات، والتكرار والفراغ مسموحان،
/// وأعمدة نتائج الدورة مرتبة به تصاعدياً وغير المرقّم أخيراً ثم الاسم.
/// </summary>
public sealed class PayrollItemManualSortCodeTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollItemManualSortCodeTests(TestDb db) => _db = db;

    [Fact]
    public async Task Item_manual_code_is_saved_cleared_and_duplicated()
    {
        var repo = new PayrollConfigurationRepository(_db.Factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var firstId = await repo.CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = "IMS-SAVE-" + suffix,
            NameAr = "بند حفظ الكود اليدوي", CategoryCode = "earning",
            Nature = PayrollItemNatures.Addition, ManualSortCode = 5
        });
        async Task<PayrollItem> Load(Guid id) =>
            Assert.Single(await repo.ListItemsAsync(true), i => i.Id == id);
        Assert.Equal(5, (await Load(firstId)).ManualSortCode);

        // المسح من نفس مسار تعديل البند في الشاشة.
        await repo.UpdateItemAccountingAsync(firstId, PayrollItemNatures.Addition,
            null, null);
        Assert.Null((await Load(firstId)).ManualSortCode);

        // إعادة الترقيم، وبند آخر بنفس الرقم: التكرار مسموح.
        await repo.UpdateItemAccountingAsync(firstId, PayrollItemNatures.Addition,
            null, 3);
        var secondId = await repo.CreateItemAsync(new PayrollItem
        {
            Id = Guid.CreateVersion7(), Code = "IMS-DUP-" + suffix,
            NameAr = "بند تكرار الكود اليدوي", CategoryCode = "earning",
            Nature = PayrollItemNatures.Addition, ManualSortCode = 3
        });
        Assert.Equal(3, (await Load(firstId)).ManualSortCode);
        Assert.Equal(3, (await Load(secondId)).ManualSortCode);
    }

    [Fact]
    public async Task Result_columns_follow_item_manual_code_then_name()
    {
        var branch = await _db.CreateBranchAsync("IMS1", "فرع أعمدة البنود");
        var actor = await _db.AdminActorAsync();
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "IMS-EMP", NameAr = "موظف أعمدة البنود", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);

        // C=1، A/B=2 (تكرار: الاسم يحسم)، D بلا كود، وسطرا نظام بلا بند.
        var config = new PayrollConfigurationRepository(_db.Factory);
        var items = new (string Code, string Name, int? Manual)[]
        {
            ("IMS-B", "بدل أعمدة", 2), ("IMS-A", "أجر أعمدة", 2),
            ("IMS-C", "حافز أعمدة", 1), ("IMS-D", "دعم أعمدة", null)
        };
        foreach (var (code, name, manual) in items)
            await config.CreateItemAsync(new PayrollItem
            {
                Id = Guid.CreateVersion7(), Code = code, NameAr = name,
                CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
                ManualSortCode = manual
            });

        var runId = Guid.CreateVersion7();
        var resultId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_runs
                (id, status, run_type, branch_id, salary_from, salary_to,
                 variables_from, variables_to, created_by)
            VALUES (@runId, 'calculated', 'REGULAR', @branch, '2026-03-01',
                    '2026-03-31', '2026-03-01', '2026-03-31', @userId);
            INSERT INTO payroll_results
                (id, payroll_run_id, employee_id, currency_code, gross_amount,
                 deductions_amount, net_amount, calculation_version)
            VALUES (@resultId, @runId, @employeeId, 'EGP', 5000, 0, 5000, 'test')
            """, new { runId, resultId, branch, employeeId, userId = actor.UserId });
        foreach (var code in new[]
                 { "IMS-B", "IMS-D", "BASIC", "IMS-A", "EMPLOYER_COST", "IMS-C" })
            await connection.ExecuteAsync("""
                INSERT INTO payroll_result_details
                    (id, payroll_result_id, item_code, amount)
                VALUES (@id, @resultId, @code, 100)
                """, new { id = Guid.CreateVersion7(), resultId, code });

        var runs = new PayrollRunRepository(_db.Factory);
        var details = await runs.ListRunResultDetailsAsync(runId);
        Assert.Equal(6, details.Count);
        // أسماء السطور النظامية كما تعرضها الشاشة مترجمة.
        string Label(PayrollResultDetail d) => d.ItemCode switch
        {
            "BASIC" => "الراتب الأساسي حسب العقد",
            "EMPLOYER_COST" => "تكلفة صاحب العمل",
            _ => d.ItemNameAr ?? d.ItemCode
        };
        var columns = PayrollResultColumns.Build(details, Label);
        Assert.Equal(
            new[] { "IMS-C", "IMS-A", "IMS-B", "BASIC", "EMPLOYER_COST", "IMS-D" },
            columns.Select(c => c.ItemCode).ToArray());
        Assert.Equal(PayrollResultDetailDisplay.Info,
            columns.Single(c => c.ItemCode == "EMPLOYER_COST").Kind);

        // كشف الموظف بنفس الترتيب: المرقّم أولاً وغير المرقّم بعده.
        var payslip = await new PayrollReportingRepository(_db.Factory)
            .PayslipAsync(runId, employeeId);
        var order = payslip.Select(r => r.ItemCode).ToList();
        Assert.True(order.IndexOf("IMS-C") < order.IndexOf("IMS-A"));
        Assert.True(order.IndexOf("IMS-A") < order.IndexOf("IMS-B"));
        Assert.True(order.IndexOf("IMS-B") < order.IndexOf("IMS-D"));
        Assert.True(order.IndexOf("IMS-B") < order.IndexOf("BASIC"));
    }
}

/// <summary>ترتيب الأعمدة وتصنيف المعلوماتي — وحدة بلا قاعدة بيانات.</summary>
public sealed class PayrollResultColumnsTests
{
    [Fact]
    public void Unnumbered_items_come_last_and_info_items_are_marked()
    {
        var details = new[]
        {
            new PayrollResultDetail
            {
                ItemCode = "PLAIN", ItemNameAr = "بند بلا رقم",
                ItemNature = PayrollItemNatures.Addition
            },
            new PayrollResultDetail
            {
                ItemCode = "SECOND", ItemNameAr = "الثاني", ItemManualSortCode = 2,
                ItemNature = PayrollItemNatures.Deduction
            },
            new PayrollResultDetail
            {
                ItemCode = "FIRST", ItemNameAr = "الأول", ItemManualSortCode = 1,
                ItemNature = PayrollItemNatures.Addition,
                ItemAffectsNetSalary = false
            }
        };
        var columns = PayrollResultColumns.Build(details,
            d => d.ItemNameAr ?? d.ItemCode);
        Assert.Equal(new[] { "FIRST", "SECOND", "PLAIN" },
            columns.Select(c => c.ItemCode).ToArray());
        // بند لا يؤثر في الصافي = معلوماتي، والخصم يبقى خصماً.
        Assert.Equal(PayrollResultDetailDisplay.Info, columns[0].Kind);
        Assert.Equal(PayrollResultDetailDisplay.Deduction, columns[1].Kind);
    }

    [Fact]
    public void Visible_columns_hide_info_and_totals_and_net_rounding_are_display_only()
    {
        var details = new[]
        {
            new PayrollResultDetail
            {
                ItemCode = "EARN", ItemNameAr = "استحقاق", ItemManualSortCode = 1,
                ItemNature = PayrollItemNatures.Addition
            },
            new PayrollResultDetail
            {
                ItemCode = "INFO", ItemNameAr = "معلوماتي", ItemManualSortCode = 2,
                ItemNature = PayrollItemNatures.Addition,
                ItemAffectsNetSalary = false
            },
            new PayrollResultDetail
            {
                ItemCode = "DEDUCT", ItemNameAr = "خصم", ItemManualSortCode = 3,
                ItemNature = PayrollItemNatures.Deduction
            }
        };
        var columns = PayrollResultColumns.BuildVisible(details,
            d => d.ItemNameAr ?? d.ItemCode);
        // المعلوماتي مخفي من نتائج الدورة، والباقي بترتيبه.
        Assert.Equal(new[] { "EARN", "DEDUCT" },
            columns.Select(c => c.ItemCode).ToArray());
        // إجمالي العمود بإشارته المعروضة: الخصم سالب.
        Assert.Equal(1500m, PayrollResultColumns.ColumnTotal(
            columns[0], new[] { 1000m, 500m }));
        Assert.Equal(-300m, PayrollResultColumns.ColumnTotal(
            columns[1], new[] { 100m, 200m }));
        // تقريب الصرف الفعلي لأقرب خطوة مضبوطة، ونصفها بعيداً عن الصفر.
        Assert.Equal(4140m, PayrollResultColumns.RoundNet(4142m, 5m));
        Assert.Equal(4145m, PayrollResultColumns.RoundNet(4143m, 5m));
        Assert.Equal(4145m, PayrollResultColumns.RoundNet(4142.50m, 5m));
        Assert.Equal(0m, PayrollResultColumns.RoundNet(2.49m, 5m));
        Assert.Equal(4142m, PayrollResultColumns.RoundNet(4142m, 0m));
    }
}
