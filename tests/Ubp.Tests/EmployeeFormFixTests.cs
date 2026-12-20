using Dapper;
using Ubp.Core;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Web.Services;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إصلاح فورم إضافة/تعديل الموظف: الكود اليدوي النصي (E16)، تاريخ
/// التعيين بالصيغ الشائعة، وحفظ كامل الحقول من نفس مسار الفورم
/// (MasterDataService.SaveEmployeeAsync) مع فشل صريح برسالة لا صمت.
/// </summary>
public sealed class EmployeeFormFixTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public EmployeeFormFixTests(TestDb db) => _db = db;

    [Theory]
    [InlineData("01/01/2025")]
    [InlineData("2025-01-01")]
    [InlineData("1/1/2025")]
    [InlineData("01-01-2025")]
    [InlineData("٢٠٢٥-٠١-٠١")]
    public void Hire_date_accepts_common_formats(string text)
    {
        Assert.True(FlexibleDate.TryParse(text, out var value));
        Assert.Equal(new DateTime(2025, 1, 1), value);
        // نفس ما يفعله محوّل منتقي التاريخ في الفورم.
        Assert.Equal(new DateTime(2025, 1, 1),
            FlexibleDateConverter.Instance.ConvertBack(text));
    }

    [Theory]
    [InlineData("2025-13-01")]
    [InlineData("32/01/2025")]
    [InlineData("امبارح")]
    public void Hire_date_rejects_invalid_format_explicitly(string text)
    {
        Assert.False(FlexibleDate.TryParse(text, out _));
        var ex = Assert.ThrowsAny<Exception>(
            () => FlexibleDateConverter.Instance.ConvertBack(text));
        // مفتاح مترجم للعربية في الموارد، لا رسالة إنجليزية خام.
        Assert.Contains("Converter_InvalidDateTime", ex.Message);
    }

    [Fact]
    public void Hire_date_blank_is_allowed()
    {
        Assert.True(FlexibleDate.TryParse("", out var value));
        Assert.Null(value);
        Assert.Null(FlexibleDateConverter.Instance.ConvertBack(""));
    }

    [Fact]
    public void Manual_code_natural_order_keeps_old_numeric_order()
    {
        var codes = new string?[] { "E16", "10", null, "E9", "2", "E16", "1" };
        var sorted = codes.OrderBy(c => c, NaturalStringComparer.Instance).ToArray();
        Assert.Equal(new string?[] { "1", "2", "10", "E9", "E16", "E16", null }, sorted);
    }

    [Fact]
    public async Task Create_and_edit_employee_with_full_fields()
    {
        var branch = await _db.CreateBranchAsync("EF1", "فرع فورم الموظف");
        var actor = await _db.AdminActorAsync();
        Guid roleId;
        await using (var connection = await _db.Factory.OpenAsync())
        {
            roleId = await connection.ExecuteScalarAsync<Guid>(
                "INSERT INTO roles (code, name_ar) VALUES ('EF-ROLE', 'دور فورم الموظف') RETURNING id");
        }

        Assert.True(FlexibleDate.TryParse("01/01/2025", out var hireDate));
        var created = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            NameAr = "موظف فورم كامل", NameEn = "Full Form", Phone = "01000000000",
            JobTitle = "محاسب", RoleId = roleId, BranchId = branch,
            ManualSortCode = "E16", HireDate = hireDate,
            IsServiceExecutor = true, IsActive = true
        });

        Assert.Equal("E16", created.ManualSortCode);
        Assert.Equal("محاسب", created.JobTitle);
        Assert.Equal(roleId, created.RoleId);
        Assert.Equal(branch, created.BranchId);
        Assert.Equal(new DateTime(2025, 1, 1), created.HireDate?.Date);

        // التعديل من نفس المسار: وظيفة وكود يدوي وتاريخ بصيغة أخرى.
        Assert.True(FlexibleDate.TryParse("2025-02-03", out var newHireDate));
        var updated = await _db.MasterData().SaveEmployeeAsync(actor, created.Id,
            created.Version, new EmployeeInput
            {
                Code = created.Code, NameAr = created.NameAr, JobTitle = "مدير حسابات",
                RoleId = roleId, BranchId = branch, ManualSortCode = "E17",
                HireDate = newHireDate, IsServiceExecutor = true, IsActive = true
            });

        Assert.Equal("E17", updated.ManualSortCode);
        Assert.Equal("مدير حسابات", updated.JobTitle);
        Assert.Equal(new DateTime(2025, 2, 3), updated.HireDate?.Date);
        var reloaded = await _db.EmployeeRepo.GetAsync(created.Id);
        Assert.Equal("E17", reloaded!.ManualSortCode);
    }

    [Fact]
    public async Task Save_failure_is_explicit_not_silent()
    {
        var branch = await _db.CreateBranchAsync("EF2", "فرع فشل الحفظ");
        var actor = await _db.AdminActorAsync();

        // بلا أي دور: الفورم يعرض هذه الرسالة العربية داخل الحوار.
        var noRole = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
            {
                NameAr = "موظف بلا دور", BranchId = branch, ManualSortCode = "E16"
            }));
        Assert.Equal("validation.employee_role_required", noRole.Code);

        var tooLong = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
            {
                NameAr = "موظف كود طويل", BranchId = branch, IsSeller = true,
                ManualSortCode = new string('E', 51)
            }));
        Assert.Equal("validation.manual_sort_code_too_long", tooLong.Code);
    }

    [Fact]
    public async Task Employee_list_orders_by_natural_manual_code_nulls_last()
    {
        var branch = await _db.CreateBranchAsync("EF3", "فرع ترتيب الأكواد");
        var actor = await _db.AdminActorAsync();
        var codes = new[] { "E16", "10", "E9", "2" };
        foreach (var code in codes.Append(null))
        {
            await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
            {
                NameAr = $"موظف ترتيب {code ?? "بلا كود"}", BranchId = branch,
                ManualSortCode = code, IsSeller = true, IsActive = true
            });
        }

        var page = await _db.EmployeeRepo.ListAsync(
            new PageRequest { Page = 1, PageSize = 25, SortBy = "manual_sort_code" },
            false, new[] { branch });
        var mine = page.Items.Where(e => e.BranchId == branch)
            .Select(e => e.ManualSortCode).ToArray();
        Assert.Equal(new string?[] { "2", "10", "E9", "E16", null }, mine);
    }

    [Fact]
    public async Task Manual_code_column_is_text_with_natural_key_function()
    {
        await using var connection = await _db.Factory.OpenAsync();
        var type = await connection.ExecuteScalarAsync<string>("""
            SELECT data_type FROM information_schema.columns
            WHERE table_name = 'employees' AND column_name = 'manual_sort_code'
            """);
        Assert.Equal("character varying", type);

        var ordered = (await connection.QueryAsync<string>("""
            SELECT code FROM (VALUES ('E16'), ('10'), ('E9'), ('2')) AS t(code)
            ORDER BY ubp_natural_sort_key(code)
            """)).ToArray();
        Assert.Equal(new[] { "2", "10", "E9", "E16" }, ordered);
    }
}
