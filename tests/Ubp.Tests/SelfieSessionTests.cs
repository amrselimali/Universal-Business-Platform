using Dapper;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>جلسة سيلفي: دكتور افتراضي وصنف محدد في الإعدادات، تأكيد موعد بلا دوام،
/// ومنفذ تنفيذ ثابت غير قابل للتعديل.</summary>
public sealed class SelfieSessionTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public SelfieSessionTests(TestDb db) => _db = db;

    [Fact]
    public async Task Selfie_appointment_confirms_without_schedule_and_execution_uses_default_doctor()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("SLF-B-1", "فرع سيلفي");
        var warehouse = await _db.CreateWarehouseAsync("SLF-W-1", "مخزن سيلفي", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "SLF-U-1", NameAr = "وحدة سيلفي" });
        var item = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "SLF-SV-1", NameAr = "باكدج سيلفي", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "SLF-C-1", NameAr = "عميلة سيلفي" });
        var doctor = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(doctor, new EmployeeInput
        {
            Code = "SLF-E-1", NameAr = "دكتور سيلفي", BranchId = branch,
            IsServiceExecutor = true
        }, actor.UserId);
        var other = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(other, new EmployeeInput
        {
            Code = "SLF-E-2", NameAr = "منفذ آخر", BranchId = branch,
            IsServiceExecutor = true
        }, actor.UserId);

        var settings = await _db.Settings().GetAsync();
        settings.SelfieDefaultEmployeeId = doctor;
        settings.SelfieItemId = item.Id;
        await _db.Settings().UpdateAsync(actor, settings.Clone());

        // الدكتور الافتراضي متاح للشاشة باسمه لعرضه مقفلاً في خلية المسؤول.
        var selfieDoctor = await _db.BookingService().SelfieDefaultEmployeeAsync(actor);
        Assert.Equal(doctor, selfieDoctor?.Id);
        Assert.Equal("دكتور سيلفي", selfieDoctor?.NameAr);

        // موعد سيلفي بمسؤول آخر مرسل وبلا دوام للدكتور: يثبت الدكتور الافتراضي ويتأكد.
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(13), TimeSpan.Zero);
        var appointment = await _db.BookingService().CreateSessionAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = start.UtcDateTime.Date, CustomerId = customer.Id,
            StartsAt = start, EndsAt = start.AddMinutes(30), IsSelfie = true, Notes = "المنطقة",
            AssignedEmployeeId = other
        });
        Assert.True(appointment.IsSelfie);
        Assert.Equal(doctor, appointment.AssignedEmployeeId);
        var confirmed = await _db.BookingService().ConfirmAsync(actor, appointment.Id);
        Assert.Equal(BookingStatuses.Confirmed, confirmed.Status);

        // تنفيذ رصيد صنف السيلفي بمنفذ آخر مرسل: يثبت على الدكتور الافتراضي.
        await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            Lines =
            {
                new BookingLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, WarehouseId = warehouse,
                    Quantity = 2, UnitPrice = 100
                }
            }
        });
        await _db.BookingRepo.ConfirmAsync(booking.Id, actor.UserId, reserveStock: false);
        var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
        var preview = await _db.Executions().GetPreviewAsync(actor, line.Id);
        Assert.True(preview.IsSelfie);
        Assert.Equal(doctor, preview.SelfieDefaultEmployeeId);

        var result = await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = line.Id, Quantity = 1, EmployeeId = other });
        await using var connection = await _db.Factory.OpenAsync();
        var executor = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT employee_id FROM booking_execution_lines WHERE execution_id = @id",
            new { id = result.ExecutionId }));
        Assert.Equal(doctor, executor);
    }
}
