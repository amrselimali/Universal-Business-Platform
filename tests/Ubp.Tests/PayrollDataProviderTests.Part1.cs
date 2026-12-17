using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Migrations;
using Ubp.Infrastructure.Repositories;
using Ubp.Infrastructure.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من PayrollDataProviderTests — تقسيم لسقف 300 سطر (نفس الاختبارات، بلا تغيير).</summary>
public sealed partial class PayrollDataProviderTests
{
    private async Task SeedExecutionAsync(Guid bookingId, Guid lineId, Guid employeeId,
        decimal net, decimal total, string status = "posted", bool isReversed = false)
    {
        await using var connection = await _db.Factory.OpenAsync();
        var bookingBranch = await connection.ExecuteScalarAsync<Guid>(
            "SELECT branch_id FROM bookings WHERE id = @id", new { id = bookingId });
        var lineItem = await connection.QuerySingleAsync<(Guid ItemId, Guid UnitId)>(
            "SELECT item_id AS ItemId, unit_id AS UnitId FROM booking_lines WHERE id = @id",
            new { id = lineId });
        var executionId = Guid.CreateVersion7();
        await connection.ExecuteAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date, booking_id, status, is_reversed)
            VALUES (@id, @branch, DATE '2026-01-10', @bookingId, @status, @isReversed)
            """, new { id = executionId, branch = bookingBranch, bookingId, status, isReversed });
        await connection.ExecuteAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id, item_id, unit_id,
                quantity, net_amount, total_amount, employee_id)
            VALUES (@id, @executionId, @lineId, @itemId, @unitId, 1, @net, @total, @employeeId)
            """, new
        {
            id = Guid.CreateVersion7(), executionId, lineId,
            itemId = lineItem.ItemId, unitId = lineItem.UnitId, net, total, employeeId
        });
    }

    private async Task SeedMeterAdjustmentAsync(Guid branch, Guid employeeId, decimal total)
    {
        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO asset_categories (id, code, name_ar)
            VALUES (@id, @code, 'فئة عدّاد اختبار')
            ON CONFLICT (code) DO NOTHING
            """, new { id = categoryId, code = "PDP-AC-" + Guid.NewGuid().ToString("N")[..8] });
        await connection.ExecuteAsync("""
            INSERT INTO fixed_assets (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered, meter_type)
            VALUES (@id, @code, 'أصل عدّاد اختبار', @categoryId, @branch, DATE '2025-01-01', 1000, true, 'UNITS')
            """, new
        {
            id = assetId, code = "PDP-FA-" + Guid.NewGuid().ToString("N")[..8],
            categoryId, branch
        });
        await connection.ExecuteAsync("""
            INSERT INTO asset_meter_adjustments
                (id, asset_id, adjusted_at, units, charge_type, employee_id, unit_price, total_amount)
            VALUES (@id, @assetId, TIMESTAMPTZ '2026-01-12 10:00:00+00', 10, 'EMPLOYEE', @employeeId, @unitPrice, @total)
            """, new { id = Guid.CreateVersion7(), assetId, employeeId, unitPrice = total / 10m, total });
    }

    /// <summary>
    /// تفعيل بند على الموظف بقيمة يدوية (payroll_employee_items): صف لكل بند نشط
    /// (EnsureEmployeeItemsAsync) ثم تفعيل البند المطلوب بقيمته — الحساب يقرأ من هذا
    /// الجدول لا من العقد، وهذا ما تفعله شاشة بنود الموظف.
    /// </summary>
    private async Task ActivateEmployeeItemAsync(Guid employeeId, string itemCode,
        decimal amount = 0m)
    {
        var actor = await _db.AdminActorAsync();
        await ConfigRepo().EnsureEmployeeItemsAsync(employeeId, actor.UserId);
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE payroll_employee_items ei
               SET is_active = true, amount = @amount
              FROM payroll_items pi
             WHERE pi.id = ei.payroll_item_id AND ei.employee_id = @employeeId
               AND pi.code = @itemCode
            """, new { employeeId, itemCode, amount });
    }

    private async Task SeedCommissionItemAsync(string itemCode, string formulaCode)
    {
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.NewGuid(), Code = itemCode, NameAr = "عمولة بيع",
            CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
            IsVariable = true, AffectsNetSalary = true
        });
        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Id = Guid.NewGuid(), Code = formulaCode, NameAr = "عمولة الحجوزات",
            Expression = "BOOKINGS_TOTAL * 0.1"
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            Id = Guid.NewGuid(), PayrollItemId = itemId,
            EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = formulaCode, IsApproved = true
        });
    }

    /// <summary>
    /// إيقاف بند العمولة بعد الاختبار: إصدار البند بتاريخ نهاية قبل فترة
    /// الاختبار + تعطيل الصيغة نفسها (مدقق المعادلات يتحقق من كل الصيغ
    /// النشطة بغض النظر عن سريان إصدار البند — فتعطيل الإصدار وحده لا يكفي:
    /// صيغة تشير إلى BOOKINGS_TOTAL بلا مصدر نشط تُسقط حساب كل موظف).
    /// </summary>
    private async Task DeactivateCommissionItemAsync(string formulaCode)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            UPDATE payroll_item_versions SET effective_to = DATE '2025-12-31'
            WHERE formula_code = @formulaCode;
            UPDATE payroll_formulas SET is_active = false WHERE code = @formulaCode;
            """, new { formulaCode });
    }

    /// <summary>
    /// بند راتب أساسي بصيغة BASE (إنتاجياً: القالب يزرعه يدوياً فيُضاف الأساسي
    /// كسطر BASIC احتياطياً فقط عند غياب أي استحقاق — ومع بند عمولة بصيغة
    /// يلزم أساسي بصيغة حتى يُجمع الراتب + العمولة؛ سلوك محرك قائم لم يُمسّ).
    /// </summary>
    private async Task SeedBasicSalaryItemAsync(string itemCode, string formulaCode)
    {
        var itemId = await ConfigRepo().CreateItemAsync(new PayrollItem
        {
            Id = Guid.NewGuid(), Code = itemCode, NameAr = "الراتب الأساسي",
            CategoryCode = "earning", Nature = PayrollItemNatures.Addition,
            IsVariable = false, AffectsNetSalary = true
        });
        await ConfigRepo().CreateFormulaAsync(new PayrollFormula
        {
            Id = Guid.NewGuid(), Code = formulaCode, NameAr = "الراتب الأساسي",
            Expression = "BASE"
        });
        await ConfigRepo().AddItemVersionAsync(new PayrollItemVersion
        {
            Id = Guid.NewGuid(), PayrollItemId = itemId,
            EffectiveFrom = new DateOnly(2020, 1, 1),
            CalculationType = "formula", FormulaCode = formulaCode, IsApproved = true
        });
    }

    [Fact]
    public async Task BookingsProviderReadsEmployeeTotalWithinPeriodAndBranch()
    {
        var branch = await _db.CreateBranchAsync("PDP-B1", "فرع مزود حجوزات");
        var otherBranch = await _db.CreateBranchAsync("PDP-B1X", "فرع آخر");
        var employeeId = await CreateEmployeeAsync("B1", branch);
        var customerId = await CreateCustomerAsync("B1");
        await SeedBookingAsync(branch, customerId, employeeId, 5000m, new DateOnly(2026, 1, 5));
        await SeedBookingAsync(branch, customerId, employeeId, 2000m, new DateOnly(2026, 1, 20));
        await SeedBookingAsync(branch, customerId, employeeId, 9999m, new DateOnly(2026, 2, 3));
        await SeedBookingAsync(otherBranch, customerId, employeeId, 7777m, new DateOnly(2026, 1, 7));
        await SeedBookingAsync(branch, customerId, employeeId, 1111m, new DateOnly(2026, 1, 9),
            status: "cancelled");

        var provider = new BookingsPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T1", ProviderCode = "bookings", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(7000m, total);

        var countSource = new PayrollDataSource
            { Code = "T1", ProviderCode = "bookings", AggregationCode = "count" };
        var count = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), countSource));
        Assert.Equal(2m, count);

        var withCancelledSource = new PayrollDataSource
            { Code = "T1", ProviderCode = "bookings", AggregationCode = "sum", IncludeCancelled = true };
        var withCancelled = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), withCancelledSource));
        Assert.Equal(8111m, withCancelled);
    }

    [Fact]
    public async Task ExecutionProviderReadsNetAndExcludesDraftCancelledAndReversed()
    {
        var branch = await _db.CreateBranchAsync("PDP-B2", "فرع مزود تنفيذ");
        var employeeId = await CreateEmployeeAsync("B2", branch);
        var customerId = await CreateCustomerAsync("B2");
        var bookingId = await SeedBookingAsync(branch, customerId, employeeId, 5000m,
            new DateOnly(2026, 1, 5));
        var lineId = await SeedBookingLineAsync(bookingId, employeeId, 5000m);
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 800m, total: 1000m);
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 50m, total: 60m,
            status: "draft");
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 70m, total: 80m,
            status: "cancelled");
        await SeedExecutionAsync(bookingId, lineId, employeeId, net: 90m, total: 100m,
            isReversed: true);

        var provider = new ExecutionPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T2", ProviderCode = "execution", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(800m, total);

        var withCancelledSource = new PayrollDataSource
            { Code = "T2", ProviderCode = "execution", AggregationCode = "sum", IncludeCancelled = true };
        var withCancelled = await provider.ReadAsync(new PayrollProviderQuery(employeeId, branch,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), withCancelledSource));
        Assert.Equal(870m, withCancelled);
    }

    [Fact]
    public async Task BookingLinesProviderReadsLineTotalAndRespectsParentCancellation()
    {
        var branch = await _db.CreateBranchAsync("PDP-B3", "فرع مزود سطور");
        var employeeId = await CreateEmployeeAsync("B3", branch);
        var customerId = await CreateCustomerAsync("B3");
        var bookingId = await SeedBookingAsync(branch, customerId, employeeId, 5000m,
            new DateOnly(2026, 1, 5));
        await SeedBookingLineAsync(bookingId, employeeId, 300m, operationType: "treatment");
        var cancelledId = await SeedBookingAsync(branch, customerId, employeeId, 400m,
            new DateOnly(2026, 1, 6), status: "cancelled");
        await SeedBookingLineAsync(cancelledId, employeeId, 400m);

        var provider = new BookingLinesPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource { Code = "T3", ProviderCode = "booking_lines", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(300m, total);
    }

    [Fact]
    public async Task MeterAdjustmentProviderReadsChargedTotal()
    {
        var branch = await _db.CreateBranchAsync("PDP-B4", "فرع مزود عدّاد");
        var employeeId = await CreateEmployeeAsync("B4", branch);
        await SeedMeterAdjustmentAsync(branch, employeeId, 250m);

        var provider = new MeterAdjustmentPayrollDataProvider(_db.Factory);
        var source = new PayrollDataSource
            { Code = "T4", ProviderCode = "meter_adjustments", AggregationCode = "sum" };
        var total = await provider.ReadAsync(new PayrollProviderQuery(
            employeeId, branch, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), source));
        Assert.Equal(250m, total);
    }

    [Fact]
    public async Task Unknown_provider_is_rejected_when_creating_the_source()
    {
        // الحارس صار عند الإدخال (2026-12-05): لا يُنشأ مصدر بمزود غير معروف إطلاقاً،
        // فلا يصل إلى دورة ولا يُحتسب صفراً صامتاً.
        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            CreateSourceAsync("PDP-SRC-UNKNOWN", "no_such_provider"));

        Assert.Equal("validation.payroll_source_provider_unknown", error.Code);
    }

    [Fact]
    public async Task LegacyInactiveUnknownSourceIsSkippedSilently()
    {
        var branch = await _db.CreateBranchAsync("PDP-B6", "فرع مصدر معطل");
        var employeeId = await CreateEmployeeAsync("B6", branch);
        await ApproveEmployeeAsync(employeeId, 20000m);
        // مصدر قديم بمزود غير معروف أُنشئ قبل الحارس — يُدرج مباشرة، ومعطَّل ⇒ يُتخطى بصمت.
        await InsertLegacySourceAsync("PDP-SRC-INACTIVE", "no_such_provider", isActive: false);
        var runId = await CreateRunAsync(branch);
        var summary = await RunService().CalculateRunAsync(runId, "test-providers", null,
            new[] { branch });
        Assert.Equal(1, summary.CalculatedCount);
        Assert.Equal(PayrollRunStatuses.Calculated, summary.Status);
    }

    /// <summary>إدراج مصدر قديم مباشرة (يتجاوز حارس المزود) — يمثل بيانات ما قبل 2026-12-05.</summary>
    private async Task InsertLegacySourceAsync(string code, string provider, bool isActive)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO payroll_data_sources
                (id, code, name_ar, provider_code, aggregation_code, include_cancelled, is_active)
            VALUES (@id, @code, @name, @provider, 'sum', false, @isActive)
            """, new { id = Guid.NewGuid(), code, name = "مصدر قديم " + code, provider, isActive });
    }

}
