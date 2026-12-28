using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// خيار الصنف «يشترط دكتور منفذ عند التنفيذ المباشر» (0372): مطفأ افتراضيًا،
/// والمفعّل يرفض بيع نقطة البيع بلا منفذ أو بمنفذ غير مرتبط بفرع البيع،
/// وبمنفذ يُحفظ على سطر الحجز والتنفيذ فيظهر في تقرير الشفت وتقرأه العمولة.
/// وجلسة مباشرة بلا دكتور يُعيَّن لها دكتور من «تعديل بيانات الشفت» بتاريخ
/// التنفيذ الأصلي نفسه فلا تنتقل عمولتها لفترة أخرى.
/// </summary>
public sealed class DirectExecutorTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public DirectExecutorTests(TestDb db) => _db = db;

    private sealed record Fixture(
        ActorContext Actor, Guid Branch, Guid Warehouse, Guid CustomerId,
        Item Flagged, Item Plain, Guid DoctorId, Guid ForeignDoctorId,
        Guid NonExecutorId, Guid ShiftId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync($"DE-B-{suffix}", "فرع دكتور منفذ " + suffix);
        var otherBranch = await _db.CreateBranchAsync($"DE-BX-{suffix}", "فرع آخر " + suffix);
        var warehouse = await _db.CreateWarehouseAsync($"DE-W-{suffix}",
            "مخزن دكتور منفذ " + suffix, branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = $"DE-U-{suffix}", NameAr = "جلسة دكتور منفذ" });
        async Task<Item> MakeItem(string code, string name, bool flagged) =>
            await _db.ItemRepo.CreateAsync(new ItemInput
            {
                Code = code, NameAr = name, ItemType = "SERVICE", BaseUnitId = unit.Id,
                ExecutionMode = ItemExecutionModes.Direct,
                RequiresDirectExecutor = flagged, DefaultPrice = 100m,
                Units = { new ItemUnitInput { UnitId = unit.Id, ConversionFactor = 1 } }
            });
        var flagged = await MakeItem($"DE-F-{suffix}", "خدمة مباشرة بدكتور " + suffix, true);
        var plain = await MakeItem($"DE-P-{suffix}", "خدمة مباشرة عادية " + suffix, false);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = $"DE-C-{suffix}", NameAr = "عميلة دكتور منفذ " + suffix });

        async Task<Guid> MakeEmployee(string code, string name, Guid empBranch, bool executor)
        {
            var id = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
            {
                Code = code, NameAr = name, BranchId = empBranch,
                BranchIds = { empBranch }, IsServiceExecutor = executor
            }, actor.UserId);
            return id;
        }
        var doctor = await MakeEmployee($"DE-D-{suffix}", "دكتور منفذ " + suffix, branch, true);
        var foreign = await MakeEmployee($"DE-DF-{suffix}", "دكتور فرع آخر " + suffix,
            otherBranch, true);
        var nonExecutor = await MakeEmployee($"DE-NE-{suffix}", "موظف غير منفذ " + suffix,
            branch, false);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        return new Fixture(actor, branch, warehouse, customer.Id, flagged, plain,
            doctor, foreign, nonExecutor, shift.Id);
    }

    private Task<PosReceipt> CheckoutAsync(Fixture f, Item item, Guid? employeeId,
        DateTime? docDate = null) =>
        _db.Pos().CheckoutAsync(f.Actor, new PosCheckoutInput
        {
            BranchId = f.Branch, CustomerId = f.CustomerId, WarehouseId = f.Warehouse,
            DocDate = docDate ?? DateTime.Today,
            Lines =
            {
                new PosLineInput
                {
                    ItemId = item.Id, UnitId = item.BaseUnitId, Quantity = 1,
                    UnitPrice = 100m, EmployeeId = employeeId
                }
            }
        });

    [Fact]
    public async Task Flagged_direct_item_requires_branch_executor_and_saves_him()
    {
        var f = await SetupAsync("1");

        // الافتراضي مطفأ، والمفعّل محفوظ ويظهر في خيارات نقطة البيع.
        Assert.False(f.Plain.RequiresDirectExecutor);
        Assert.True((await _db.ItemRepo.GetAsync(f.Flagged.Id))!.RequiresDirectExecutor);
        var options = await _db.ItemRepo.ListOptionsAsync("بدكتور", 500, true,
            branchId: f.Branch, posVisibleOnly: true);
        Assert.True(Assert.Single(options, i => i.Id == f.Flagged.Id).RequiresDirectExecutor);

        // بلا منفذ: رفض خادمي قبل أي إنشاء.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CheckoutAsync(f, f.Flagged, null));
        Assert.Equal("validation.direct_executor_required", ex.Code);

        // منفذ فرع آخر: رفض خادمي.
        ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CheckoutAsync(f, f.Flagged, f.ForeignDoctorId));
        Assert.Equal("validation.direct_executor_branch", ex.Code);

        // بمنفذ فرع البيع: يُحفظ على سطر الحجز وسطر التنفيذ.
        var receipt = await CheckoutAsync(f, f.Flagged, f.DoctorId);
        Assert.True(receipt.Executed);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(f.DoctorId, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT employee_id FROM booking_lines WHERE booking_id = @id",
            new { id = receipt.BookingId }));
        Assert.Equal(f.DoctorId, await connection.ExecuteScalarAsync<Guid?>("""
            SELECT el.employee_id FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE be.booking_id = @id
            """, new { id = receipt.BookingId }));

        // يظهر باسمه في تقرير الشفت المفتوح، ومصدر العمولة يقرأ إيراده باسمه.
        var report = await _db.TreasuryService().GetShiftReportAsync(f.Actor, f.ShiftId);
        Assert.Contains(report.Lines, l => l.EmployeeId == f.DoctorId
            && l.ItemId == f.Flagged.Id && l.Revenue == 100m);
        Assert.Equal(100m, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(el.net_amount), 0) FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE el.employee_id = @doctor AND be.status = 'posted'
            """, new { doctor = f.DoctorId }));

        // غير المفعّل ينفذ كما قبل بلا منفذ.
        var plainReceipt = await CheckoutAsync(f, f.Plain, null);
        Assert.True(plainReceipt.Executed);
    }

    [Fact]
    public async Task Shift_edit_assigns_doctor_to_direct_session_keeping_original_date()
    {
        var f = await SetupAsync("2");
        var originalDate = DateTime.Today.AddDays(-20);

        // جلسة مباشرة بلا دكتور (صنف غير مفعّل) بتاريخ قديم داخل الشفت المفتوح.
        var receipt = await CheckoutAsync(f, f.Plain, null, originalDate);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var (executionId, lineId) = await connection.QuerySingleAsync<(Guid, Guid)>("""
            SELECT be.id, el.id FROM booking_executions be
            JOIN booking_execution_lines el ON el.execution_id = be.id
            WHERE be.booking_id = @id
            """, new { id = receipt.BookingId });

        // السطر ظاهر في تعديل بيانات الشفت كتنفيذ مباشر وخلية الموظف قابلة للتعديل.
        var editable = Assert.Single((await _db.ShiftEdit().ListAsync(f.Actor, f.ShiftId))
            .Where(l => l.EntityType == "booking_execution" && l.DocId == executionId));
        Assert.True(editable.IsDirectExecution);
        Assert.Contains("employee", editable.Fields);
        Assert.Null(editable.EmployeeId);

        // غير منفذ خدمة ومنفذ فرع آخر يُرفضان خادميًا.
        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(f.Actor, new ShiftLineEditInput
            {
                ShiftId = f.ShiftId, EntityType = "booking_execution", DocId = executionId,
                LineId = lineId, Field = "employee", NewValue = f.NonExecutorId.ToString()
            }));
        Assert.Equal("validation.direct_executor_branch", ex.Code);
        ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().ApplyAsync(f.Actor, new ShiftLineEditInput
            {
                ShiftId = f.ShiftId, EntityType = "booking_execution", DocId = executionId,
                LineId = lineId, Field = "employee", NewValue = f.ForeignDoctorId.ToString()
            }));
        Assert.Equal("validation.direct_executor_branch", ex.Code);

        // تعيين الدكتور وحده: العكسي والمعدّل بتاريخ التنفيذ الأصلي،
        // والإيراد كما هو والعمولة للدكتور بعد ترحيل المعدّل مع الشفت.
        await _db.ShiftEdit().ApplyAsync(f.Actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "booking_execution", DocId = executionId,
            LineId = lineId, Field = "employee", NewValue = f.DoctorId.ToString()
        });
        var pair = (await connection.QueryAsync<(string Type, DateOnly Date, Guid? Employee,
            decimal Net, string Status)>("""
            SELECT be.execution_type, be.execution_date, el.employee_id, el.net_amount, be.status
            FROM booking_executions be
            JOIN booking_execution_lines el ON el.execution_id = be.id
            WHERE be.parent_execution_id = @id
            """, new { id = executionId })).ToList();
        Assert.Equal(2, pair.Count);
        Assert.All(pair, r => Assert.Equal(
            DateOnly.FromDateTime(originalDate), r.Date));
        var adjusted = Assert.Single(pair, r => r.Type == "ADJUSTED");
        Assert.Equal(f.DoctorId, adjusted.Employee);
        Assert.Equal(100m, adjusted.Net);
        Assert.Equal(f.DoctorId, await connection.ExecuteScalarAsync<Guid?>(
            "SELECT employee_id FROM booking_lines WHERE booking_id = @id",
            new { id = receipt.BookingId }));

        await _db.TreasuryService().CloseShiftAsync(f.Actor, f.ShiftId);
        await _db.TreasuryService().ReviewShiftAsync(f.Actor, f.ShiftId);
        Assert.Equal(100m, await connection.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(el.net_amount), 0) FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE el.employee_id = @doctor AND be.status = 'posted'
              AND be.execution_date = @date
            """, new { doctor = f.DoctorId, date = DateOnly.FromDateTime(originalDate) }));
    }
}
