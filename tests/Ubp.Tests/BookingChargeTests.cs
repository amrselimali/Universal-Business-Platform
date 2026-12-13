using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحميل جلسة محجوزة على موظف / على حساب (0283): سداد غير نقدي ينقص مستحق العميل
/// فورًا، قيد مسودة مربوط بالشفت يُرحَّل باعتماد المراجعة فقط، وصف خصم المرتب
/// يُنشأ عند الاعتماد وحده فيُخصم مرة واحدة ببند PENALTY_DEDUCTION القائم.
/// </summary>
public sealed partial class BookingChargeTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public BookingChargeTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Guid CustomerId, Guid EmployeeId, Guid BookingId,
        Guid BookingLineId, Guid ShiftId, Guid TreasuryId, Dictionary<string, Account> Chart);

    /// <summary>
    /// حجز 5 × 100 = 500 منفذ منه 3 (قيمة المنفذ 300) وعربون قابل للضبط، وموظف فرع،
    /// وخزينة، وشفت مفتوح. حسابات مميزة: جلسات 1150، جزاءات 1140، علاجي 1120، ذمم 1110.
    /// </summary>
    private async Task<Fixture> SetupAsync(string suffix, decimal deposit = 0,
        bool openShift = true, bool treatmentAccount = true)
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await TreasuryFixtures.MapDefaultsAsync(_db, actor, chart);
        var settings = _db.AccountingSettings();
        await settings.SetDefaultAsync(actor, PostingKeys.EmployeeSessions, chart["1150"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.EmployeePenalties, chart["1140"].Id);
        await settings.SetDefaultAsync(actor, PostingKeys.EmployeeTreatment,
            treatmentAccount ? chart["1120"].Id : null);
        await settings.SetDefaultAsync(actor, PostingKeys.CustomerReceivable, chart["1110"].Id);

        var branch = await _db.CreateBranchAsync("BCH-B-" + suffix, "فرع تحميل " + suffix);
        var warehouse = await _db.CreateWarehouseAsync("BCH-W-" + suffix,
            "مخزن تحميل " + suffix, branch);
        var employee = await _db.MasterData().SaveEmployeeAsync(actor, null, 0, new EmployeeInput
        {
            Code = "BCH-E-" + suffix, NameAr = "موظف تحميل " + suffix, BranchId = branch,
            Phone = "0110000" + suffix.PadLeft(4, '0'), JobTitle = "منفذ خدمات",
            IsServiceExecutor = true
        });
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "BCH-U-" + suffix, NameAr = "جلسة " + suffix });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "BCH-S-" + suffix, NameAr = "خدمة تحميل " + suffix, BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = 100m,
            Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "BCH-C-" + suffix, NameAr = "عميل تحميل " + suffix });

        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branch, Code = "BCH-T-" + suffix, NameAr = "خزينة تحميل " + suffix,
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id
        }, actor.UserId);
        await _db.TreasuryRepo.CreateMethodAsync(Guid.CreateVersion7(), new TreasuryMethodInput
        {
            TreasuryId = treasuryId, Code = "CASH", NameAr = "نقدي",
            MethodType = PaymentMethodTypes.Cash
        }, actor.UserId);

        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today.AddDays(-5),
            CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = service.Id, UnitId = unit.Id, WarehouseId = warehouse,
                    Quantity = 5, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);

        Guid lineId;
        await using (var connection = await _db.Factory.OpenAsync())
        {
            lineId = await connection.ExecuteScalarAsync<Guid>(
                "SELECT id FROM booking_lines WHERE booking_id = @id ORDER BY line_no LIMIT 1",
                new { id = booking.Id });
            await connection.ExecuteAsync(
                "UPDATE bookings SET deposit_amount = @deposit WHERE id = @id",
                new { deposit, id = booking.Id });
            // تنفيذ 3 جلسات (قيمة المنفذ 300) مباشرة على السطر.
            await connection.ExecuteAsync(
                "UPDATE booking_lines SET delivered_qty = 3 WHERE id = @id", new { id = lineId });
        }

        var shiftId = Guid.Empty;
        if (openShift)
            shiftId = (await _db.TreasuryService().OpenShiftAsync(actor,
                new ShiftInput { NormalShift = true, BranchId = branch })).Id;

        return new Fixture(branch, customer.Id, employee.Id, booking.Id, lineId, shiftId,
            treasuryId, chart);
    }

    private async Task<BookingCharge> ChargeAsync(Fixture f, decimal amount,
        string kind = BookingChargeKinds.Employee, string? type = null,
        ActorContext? actor = null)
    {
        actor ??= await _db.AdminActorAsync();
        return await _db.BookingCharges().CreateAsync(actor, new BookingChargeInput
        {
            BranchId = f.Branch, BookingId = f.BookingId, ChargeKind = kind,
            EmployeeId = kind == BookingChargeKinds.Employee ? f.EmployeeId : null,
            EmployeeChargeType = type,
            DebitAccountId = kind == BookingChargeKinds.Account ? f.Chart["1130"].Id : null,
            Amount = amount, DocDate = DateTime.Today
        });
    }

    private async Task CloseAndReviewAsync(Fixture f)
    {
        var actor = await _db.AdminActorAsync();
        await _db.TreasuryRepo.CloseShiftAsync(f.ShiftId, null, null, actor.UserId, false);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
    }

    private async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<T>(sql, args);
    }

    private Task<decimal> RemainingAsync(Fixture f) => ScalarAsync<decimal>(
        "SELECT remaining_amount FROM v_customer_booking_balances WHERE booking_id = @id",
        new { id = f.BookingId });

    private Task<int> PenaltyCountAsync(Fixture f) => ScalarAsync<int>("""
        SELECT count(*)::int FROM employee_penalties
        WHERE employee_id = @employeeId AND source_type = 'booking_charge'
        """, new { employeeId = f.EmployeeId });

    private Task<decimal> GlBalanceAsync(Guid accountId, Guid branchId) => ScalarAsync<decimal>("""
        SELECT COALESCE(SUM(l.debit - l.credit), 0)
        FROM journal_entry_lines l
        JOIN journal_entries e ON e.id = l.entry_id
        WHERE e.status = 'posted' AND e.branch_id = @branchId AND l.account_id = @accountId
        """, new { accountId, branchId });

    /// <summary>مستخدم غير مدير بمنح صلاحية واحدة على شاشة واحدة.</summary>
    private async Task<ActorContext> GrantedActorAsync(Fixture f, string suffix,
        string screen, string action)
    {
        var userId = await _db.CreateUserAsync("bch-" + suffix, "Test-User!2026",
            new[] { f.Branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "BCH-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        await connection.ExecuteAsync("""
            INSERT INTO role_permissions (role_id, screen_code, action_code, is_allowed, scope)
            VALUES (@roleId, @screen, @action, true, 1)
            """, new { roleId, screen, action });
        return new ActorContext
        {
            UserId = userId, Username = "bch-" + suffix, IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = f.Branch, AllowedBranchIds = new[] { f.Branch },
            AllBranchIds = new[] { f.Branch }
        };
    }
}
