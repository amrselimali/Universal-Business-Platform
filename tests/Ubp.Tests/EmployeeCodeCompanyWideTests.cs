using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// كود الموظف الآلي على مستوى الشركة — 0328: موظفان في فرعين مختلفين
/// لا يأخذان الرقم نفسه، والتعديل على نفس الكود يحفظ عادياً.
/// </summary>
public sealed class EmployeeCodeCompanyWideTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public EmployeeCodeCompanyWideTests(TestDb db) => _db = db;

    [Fact]
    public async Task Codes_are_company_wide_and_edit_keeps_same_code()
    {
        var admin = await _db.AdminActorAsync();
        var branchA = await _db.CreateBranchAsync("EC-A1", "كود أ 1");
        var branchB = await _db.CreateBranchAsync("EC-B1", "كود ب 1");

        var first = await _db.MasterData().SaveEmployeeAsync(admin, null, 0,
            new EmployeeInput
            {
                NameAr = "كود أول 1", IsServiceExecutor = true, BranchId = branchA,
                Phone = "01000000501"
            });
        var second = await _db.MasterData().SaveEmployeeAsync(admin, null, 0,
            new EmployeeInput
            {
                NameAr = "كود ثان 1", IsServiceExecutor = true, BranchId = branchB,
                Phone = "01000000502"
            });
        Assert.NotEqual(first.Code, second.Code);

        // تعديل على نفس الكود الآلي يحفظ عادياً.
        var edited = await _db.MasterData().SaveEmployeeAsync(admin, first.Id,
            first.Version, new EmployeeInput
            {
                Code = first.Code, NameAr = "كود أول معدّل 1",
                IsServiceExecutor = true, BranchId = branchA, Phone = "01000000501"
            });
        Assert.Equal(first.Code, edited.Code);
        Assert.Equal("كود أول معدّل 1", edited.NameAr);

        // نقل الأساسي لفرع آخر مع نفس الكود لا يصطدم بكود فرع آخر.
        var moved = await _db.MasterData().SaveEmployeeAsync(admin, edited.Id,
            edited.Version, new EmployeeInput
            {
                Code = edited.Code, NameAr = edited.NameAr,
                IsServiceExecutor = true, BranchId = branchB, Phone = "01000000501"
            });
        Assert.Equal(edited.Code, moved.Code);
        Assert.Equal(branchB, moved.BranchId);
    }
}
