using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// جلسات الموظفين من نقطة البيع (0280): تُسجَّل فورًا على حساب الموظف كقيد **مسودة** مربوط
/// بالشفت، ولا تصل للأستاذ إلا عند اعتماد المراجعة، وتظهر في تقرير الشفت بسطر إيراد وسطر
/// تحصيل، والتحصيل يضاف لإجمالي التحصيلات بدون أي أثر على نقد الخزائن.
/// </summary>
public sealed partial class EmployeeSessionTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public EmployeeSessionTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid EmployeeId, Guid ServiceId, Guid ShiftId,
        Dictionary<string, Account> Chart);

    private async Task<Fixture> SetupAsync(string suffix, bool openShift = true)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeSessions,
            chart["1150"].Id);

        var branch = await _db.CreateBranchAsync("ES-B-" + suffix, "فرع جلسات " + suffix);
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            Code = "ES-E-" + suffix, NameAr = "موظف جلسات " + suffix, BranchId = branch,
            Phone = "0100000" + suffix.PadLeft(4, '0'), JobTitle = "منفذ خدمات",
            IsServiceExecutor = true
        });
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "ES-U-" + suffix, NameAr = "جلسة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "ES-S-" + suffix, NameAr = "خدمة جلسة " + suffix, BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 200m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });

        var shiftId = Guid.Empty;
        if (openShift)
            shiftId = (await _db.TreasuryService().OpenShiftAsync(actor,
                new ShiftInput { NormalShift = true, BranchId = branch })).Id;

        return new Fixture(branch, employee.Id, service.Id, shiftId, chart);
    }

    private async Task<EmployeeSession> CreateSessionAsync(Fixture f, decimal quantity = 1,
        decimal price = 200m)
    {
        var actor = await _db.AdminActorAsync();
        return await _db.EmployeeSessions().CreateAsync(actor, new EmployeeSessionInput
        {
            BranchId = f.Branch, EmployeeId = f.EmployeeId, ItemId = f.ServiceId,
            Quantity = quantity, UnitPrice = price, DocDate = DateTime.Today,
            CartToken = Guid.CreateVersion7()
        });
    }

    private async Task CloseShiftAsync(Fixture f)
    {
        var actor = await _db.AdminActorAsync();
        // إغلاق عبر المستودع (بلا شرط جدول اليوم التالي الخاص بالإغلاق من الشاشة).
        await _db.TreasuryRepo.CloseShiftAsync(f.ShiftId, null, null, actor.UserId, false);
    }

    private static async Task<decimal> GlDebitAsync(Guid accountId, Guid branchId)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0)
            FROM journal_entry_lines l
            JOIN journal_entries e ON e.id = l.entry_id
            WHERE e.status = 'posted' AND e.branch_id = @branchId AND l.account_id = @accountId
            """, new { accountId, branchId });
    }
}
