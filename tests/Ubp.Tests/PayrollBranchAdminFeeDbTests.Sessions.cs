using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحصيل الفرع يشمل جلسات الموظفين والتحميلات على موظف/حساب (قرار صاحب
/// المشروع): تُضاف مرة واحدة بلا إيصال قبض يزدوج معها، والملغي وشفت مفتوح
/// خارج الحساب كما في تقرير الشفت.
/// </summary>
public sealed partial class PayrollBranchAdminFeeDbTests
{
    private async Task EmployeeSessionAsync(Seed seed, string code, Guid? shiftId,
        decimal amount, string status, DateTime createdAt)
    {
        var unit = await _db.UnitRepo.CreateAsync(new Ubp.Core.Models.UnitInput
        { Code = code + "-U", NameAr = "جلسة " + code });
        var item = await _db.ItemRepo.CreateAsync(new Ubp.Core.Models.ItemInput
        {
            Code = code + "-S", NameAr = "خدمة " + code, BaseUnitId = unit.Id,
            ItemType = "SERVICE", DefaultPrice = amount,
            Units = { new Ubp.Core.Models.ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        await SqlAsync("""
            INSERT INTO employee_sessions (id, branch_id, shift_id, customer_id, doc_no,
                session_date, employee_id, employee_name, item_id, item_name, unit_id,
                quantity, unit_price, net_amount, total_amount, account_id, status, created_at)
            VALUES (@id, @branch, @shift, @customer, @doc, @date, @employee, 'موظف',
                    @item, 'خدمة', @unit, 1, @amount, @amount, @amount, @account,
                    @status, @created)
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, shift = shiftId,
            customer = seed.CustomerId, doc = code, date = DateOnly.FromDateTime(createdAt),
            employee = seed.EmployeeId, item = item.Id, unit = unit.Id, amount,
            account = seed.AccountId, status, created = createdAt
        });
    }

    private async Task BookingChargeAsync(Seed seed, string code, Guid shiftId,
        decimal amount, string status, DateTime createdAt)
    {
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, doc_no, booking_date, status, customer_id,
                source, total_amount, created_at)
            VALUES (@id, @branch, @doc, @date, 'confirmed', @customer, 'manual',
                    @amount, @created)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, doc = code + "-BK",
            date = DateOnly.FromDateTime(createdAt), customer = seed.CustomerId,
            amount, created = createdAt
        });
        await SqlAsync("""
            INSERT INTO booking_charges (id, branch_id, shift_id, booking_id, customer_id,
                doc_no, doc_date, charge_kind, employee_id, employee_name,
                employee_charge_type, debit_account_id, credit_account_id, amount,
                status, created_at)
            VALUES (@id, @branch, @shift, @booking, @customer, @doc, @date, 'employee',
                    @employee, 'موظف', 'employee_sessions', @account, @account, @amount,
                    @status, @created)
            """, new
        {
            id = Guid.CreateVersion7(), branch = seed.BranchId, shift = shiftId,
            booking = bookingId, customer = seed.CustomerId, doc = code,
            date = DateOnly.FromDateTime(createdAt), employee = seed.EmployeeId,
            account = seed.AccountId, amount, status, created = createdAt
        });
    }

    [Fact]
    public async Task Collection_includes_employee_sessions_and_booking_charges_once()
    {
        var seed = await SeedAsync("BA8");
        var shift = await ShiftAsync(seed, "BA8-S1", new DateTime(2026, 12, 5, 9, 0, 0),
            new DateTime(2026, 12, 5, 20, 0, 0), "closed");
        var openShift = await ShiftAsync(seed, "BA8-S2", new DateTime(2026, 12, 6, 9, 0, 0),
            null, "open");
        await ReceiptAsync(seed, shift, 1000m, new DateTime(2026, 12, 5, 12, 0, 0));
        // جلسة مربوطة بالشفت المقفول + جلسة قديمة بلا شفت داخل نافذته: تدخلان مرة.
        await EmployeeSessionAsync(seed, "BA8-ES1", shift, 300m, "posted",
            new DateTime(2026, 12, 5, 13, 0, 0));
        await EmployeeSessionAsync(seed, "BA8-ES2", null, 50m, "draft",
            new DateTime(2026, 12, 5, 14, 0, 0));
        // ملغاة وشفت مفتوح: خارج الحساب.
        await EmployeeSessionAsync(seed, "BA8-ES3", shift, 999m, "cancelled",
            new DateTime(2026, 12, 5, 15, 0, 0));
        await EmployeeSessionAsync(seed, "BA8-ES4", openShift, 888m, "draft",
            new DateTime(2026, 12, 6, 13, 0, 0));
        // تحميل على موظف في الشفت المقفول يدخل، والملغي والمفتوح خارجان.
        await BookingChargeAsync(seed, "BA8-BC1", shift, 200m, "draft",
            new DateTime(2026, 12, 5, 16, 0, 0));
        await BookingChargeAsync(seed, "BA8-BC2", shift, 777m, "cancelled",
            new DateTime(2026, 12, 5, 17, 0, 0));
        await BookingChargeAsync(seed, "BA8-BC3", openShift, 666m, "draft",
            new DateTime(2026, 12, 6, 16, 0, 0));

        // 1000 إيصال + 300 + 50 جلسات + 200 تحميل = 1550 بلا ازدواج.
        Assert.Equal(1550m, await CollectionAsync(seed.BranchId, seed.EmployeeId));
    }
}
