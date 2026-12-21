using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// ربط الفروع المتعددة — 0327: الأساسي للمرتبات والحضور، والإضافية
/// للتنفيذ والعمليات؛ موظف الشركة بلا روابط في كل الفروع كما كان؛
/// الدكتور الخارجي بفروع محددة أو نطاق شركة.
/// </summary>
public sealed class MultiBranchLinkTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public MultiBranchLinkTests(TestDb db) => _db = db;

    [Fact]
    public async Task Linked_employee_visible_in_linked_branches_only_and_payroll_primary_only()
    {
        var admin = await _db.AdminActorAsync();
        var primary = await _db.CreateBranchAsync("MB-P1", "أساسي 1");
        var extra = await _db.CreateBranchAsync("MB-X1", "إضافي 1");
        var third = await _db.CreateBranchAsync("MB-T1", "ثالث 1");
        var employee = await _db.MasterData().SaveEmployeeAsync(admin, null, 0,
            new EmployeeInput
            {
                NameAr = "متنقل 1", IsServiceExecutor = true, BranchId = primary,
                BranchIds = new List<Guid> { extra }, Phone = "01000000401"
            });

        Assert.Contains(primary, employee.BranchIds);
        Assert.Contains(extra, employee.BranchIds);

        foreach (var branch in new[] { primary, extra })
        {
            var options = await _db.EmployeeRepo.ListOptionsAsync(
                new[] { branch }, false, includeSeniorManagement: true);
            Assert.Contains(options, e => e.Id == employee.Id);
        }
        var thirdOptions = await _db.EmployeeRepo.ListOptionsAsync(
            new[] { third }, false, includeSeniorManagement: true);
        Assert.DoesNotContain(thirdOptions, e => e.Id == employee.Id);

        // المرتبات: مرشح دورة الأساسي فقط، لا دورة الإضافي.
        var primaryCandidates = await _db.EmployeeRepo.ListRunCandidatesAsync(
            new[] { primary }, false);
        Assert.Single(primaryCandidates, e => e.Id == employee.Id);
        var extraCandidates = await _db.EmployeeRepo.ListRunCandidatesAsync(
            new[] { extra }, false);
        Assert.DoesNotContain(extraCandidates, e => e.Id == employee.Id);

        // حارس السيرفر: عملية في فرع غير مرتبط تُرفض.
        var guard = new BranchLinkGuard(_db.EmployeeRepo);
        await guard.EnsureEmployeeLinkedAsync(employee.Id, extra);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            guard.EnsureEmployeeLinkedAsync(employee.Id, third));
    }

    [Fact]
    public async Task Company_employee_without_links_and_single_branch_unchanged()
    {
        var admin = await _db.AdminActorAsync();
        var branchA = await _db.CreateBranchAsync("MB-A2", "فرع أ 2");
        var branchB = await _db.CreateBranchAsync("MB-B2", "فرع ب 2");
        var company = await _db.MasterData().SaveEmployeeAsync(admin, null, 0,
            new EmployeeInput
            {
                NameAr = "شركة 2", IsServiceExecutor = true, BranchId = null,
                Phone = "01000000402"
            });
        var single = await _db.MasterData().SaveEmployeeAsync(admin, null, 0,
            new EmployeeInput
            {
                NameAr = "فرع واحد 2", IsServiceExecutor = true, BranchId = branchA,
                Phone = "01000000403"
            });

        foreach (var branch in new[] { branchA, branchB })
        {
            var options = await _db.EmployeeRepo.ListOptionsAsync(
                new[] { branch }, false, includeSeniorManagement: true);
            Assert.Contains(options, e => e.Id == company.Id);
        }
        var bOptions = await _db.EmployeeRepo.ListOptionsAsync(
            new[] { branchB }, false, includeSeniorManagement: true);
        Assert.DoesNotContain(bOptions, e => e.Id == single.Id);
        Assert.Equal(new[] { branchA }, single.BranchIds);
    }

    [Fact]
    public async Task External_doctor_multi_branch_and_company_scope()
    {
        var branchA = await _db.CreateBranchAsync("MB-DA3", "دكتور أ 3");
        var branchB = await _db.CreateBranchAsync("MB-DB3", "دكتور ب 3");
        var branchC = await _db.CreateBranchAsync("MB-DC3", "دكتور ج 3");
        await using var connection = await _db.Factory.OpenAsync();
        var doctorId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO customers (code, name_ar, scope_type, branch_id,
                is_external_doctor, phone, whatsapp_phone)
            VALUES ('MB-DOC3', 'دكتور متعدد 3', 'BRANCH', @branchA, true,
                '01000000404', '01000000404') RETURNING id
            """, new { branchA });
        foreach (var branch in new[] { branchA, branchB })
            await connection.ExecuteAsync("""
                INSERT INTO customer_branches (customer_id, branch_id)
                VALUES (@doctorId, @branch) ON CONFLICT DO NOTHING
                """, new { doctorId, branch });
        var companyDoctorId = await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO customers (code, name_ar, scope_type, branch_id,
                is_external_doctor, phone, whatsapp_phone)
            VALUES ('MB-DOC3C', 'دكتور شركة 3', 'COMPANY', NULL, true,
                '01000000405', '01000000405') RETURNING id
            """);

        var partners = new Ubp.Infrastructure.Repositories.PartnerRepository(_db.Factory);
        foreach (var branch in new[] { branchA, branchB })
        {
            var doctors = await partners.ListExternalDoctorsAsync(branch);
            Assert.Contains(doctors, d => d.Id == doctorId);
            Assert.Contains(doctors, d => d.Id == companyDoctorId);
        }
        var cDoctors = await partners.ListExternalDoctorsAsync(branchC);
        Assert.DoesNotContain(cDoctors, d => d.Id == doctorId);
        Assert.Contains(cDoctors, d => d.Id == companyDoctorId);
    }
}
