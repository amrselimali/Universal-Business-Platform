using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تقرير الإيرادات ضمن تقارير المرتبات: محور موظف × تصنيف من كل
/// إيراد الشفتات (تنفيذ وأصناف بيعية وجلسات موظفين)، وما لا موظف
/// له في صف «سيلفى»، إجماليات وترتيب بالكود اليدوي، وسطر إيراد
/// نقدي من مزوّد تحصيل الفرع نفسه.
/// </summary>
public sealed class PayrollRevenueReportTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollRevenueReportTests(TestDb db) => _db = db;

    private static PayrollRevenueCell Cell(string code, int? sort, Guid? category,
        string? categoryCode, decimal revenue) => new()
    {
        EmployeeId = Guid.NewGuid(), EmployeeCode = code,
        EmployeeNameAr = "موظف " + code, ManualSortCode = sort?.ToString(),
        CategoryId = category, CategoryCode = categoryCode,
        CategoryNameAr = categoryCode, Revenue = revenue
    };

    [Fact]
    public void Pivot_totals_and_manual_sort_order()
    {
        var laser = Guid.NewGuid();
        var skin = Guid.NewGuid();
        var emp1 = Guid.NewGuid();
        var emp2 = Guid.NewGuid();
        PayrollRevenueCell C(Guid emp, string code, int? sort, Guid? cat,
            string? catCode, decimal revenue) => new()
        {
            EmployeeId = emp, EmployeeCode = code, EmployeeNameAr = code,
            ManualSortCode = sort?.ToString(), CategoryId = cat, CategoryCode = catCode,
            CategoryNameAr = catCode, Revenue = revenue
        };
        var report = PayrollRevenueReport.Build(null, null,
            new DateOnly(2026, 10, 24), new DateOnly(2026, 11, 23),
            PayrollCommissionRevenueBases.Net,
            new[]
            {
                C(emp1, "E1", 2, laser, "LASER", 100m),
                C(emp1, "E1", 2, skin, "SKIN", 50m),
                C(emp2, "E2", 1, laser, "LASER", 200m),
                C(emp2, "E2", 1, null, null, 25m)
            }, cashRevenue: 999m);

        Assert.Equal(3, report.Columns.Count);
        Assert.Null(report.Columns[^1].CategoryId);
        Assert.Equal("E2", report.Rows[0].Code);
        Assert.Equal(225m, report.Rows[0].Total);
        Assert.Equal(150m, report.Rows[1].Total);
        Assert.Equal(300m, report.ColumnTotal(report.Columns[0]));
        Assert.Equal(375m, report.GrandTotal);
        Assert.Equal(999m, report.CashRevenue);
        var csv = report.ToCsv();
        Assert.Contains("الإيراد النقدي", csv);
        Assert.Contains("999.00", csv);
    }

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> SqlGuidAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>(sql, parameters);
    }

    [Fact]
    public async Task Revenue_cells_and_cash_revenue_from_branch_collection()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("REV", "فرع REV");
        var warehouse = await _db.CreateWarehouseAsync("REV-W", "مخزن REV", branch);
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "REV-1", NameAr = "موظف REV", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "REV-C", NameAr = "عميل REV" });
        var categoryId = await SqlGuidAsync("""
            INSERT INTO item_categories (id, code, name_ar, name_en)
            VALUES (@id, 'REV-CAT', 'تصنيف REV', 'REV Category') RETURNING id
            """, new { id = Guid.CreateVersion7() });
        var item = await _db.CreateItemAsync("REV-IT", "صنف REV");
        await SqlAsync("UPDATE items SET category_id = @category WHERE id = @item",
            new { category = categoryId, item = item.Id });
        var date = new DateOnly(2026, 11, 10);
        var bookingId = await SqlGuidAsync("""
            INSERT INTO bookings (id, branch_id, booking_date, status, customer_id,
                assigned_employee_id, total_amount, deposit_amount)
            VALUES (@id, @branch, @date, 'confirmed', @customer, @employee,
                    1000, 0) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch, date,
            customer = customer.Id, employee = employeeId
        });
        var lineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 1, @item, @unit, @warehouse, 1,
                    1000, 1000, 0, 1000, 'normal', @employee) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse, employee = employeeId
        });
        var executionId = await SqlGuidAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date,
                booking_id, status, is_reversed)
            VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, date, booking = bookingId });
        await SqlAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units,
                employee_id, unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, 0,
                    @employee, 1000, 1000, 0, 1000)
            """, new
        {
            id = Guid.CreateVersion7(), execution = executionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse,
            employee = employeeId
        });

        // صنف بيعي منفذ بلا موظف مسؤول: يدخل صف «سيلفى» لا يُستبعد.
        var saleExecutionId = await SqlGuidAsync("""
            INSERT INTO booking_executions (id, branch_id, execution_date,
                booking_id, status, is_reversed)
            VALUES (@id, @branch, @date, @booking, 'posted', false) RETURNING id
            """, new { id = Guid.CreateVersion7(), branch, date, booking = bookingId });
        await SqlAsync("""
            INSERT INTO booking_execution_lines (id, execution_id, booking_line_id,
                item_id, unit_id, warehouse_id, quantity, meter_units,
                employee_id, unit_price, net_amount, tax_amount, total_amount)
            VALUES (@id, @execution, @line, @item, @unit, @warehouse, 1, 0,
                    NULL, 300, 300, 0, 300)
            """, new
        {
            id = Guid.CreateVersion7(), execution = saleExecutionId, line = lineId,
            item = item.Id, unit = item.BaseUnitId, warehouse
        });
        // جلسة موظف بإيراد 200 لنفس الموظف والتصنيف.
        var accountId = await SqlGuidAsync("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, 'REV-ACC', 'حساب REV', '/REV-ACC/', 1, false, 'asset_cash')
            RETURNING id
            """, new { id = Guid.CreateVersion7() });
        await SqlAsync("""
            INSERT INTO employee_sessions (id, branch_id, session_date, employee_id,
                employee_name, item_id, item_name, unit_id, quantity, unit_price,
                net_amount, total_amount, account_id, status)
            VALUES (@id, @branch, @date, @employee, 'موظف REV', @item,
                    'صنف REV', @unit, 1, 200, 200, 200, @account, 'posted')
            """, new
        {
            id = Guid.CreateVersion7(), branch, date, employee = employeeId,
            item = item.Id, unit = item.BaseUnitId, account = accountId
        });
        // فاتورة بيع مربوطة بسطر الحجز نفسه: فوترة لتنفيذ مسجل أصلاً،
        // فلا تدخل مرة ثانية وإلا ازدوج الإيراد.
        var invoiceId = await SqlGuidAsync("""
            INSERT INTO commercial_documents (id, branch_id, doc_date, doc_type,
                customer_id, status, total)
            VALUES (@id, @branch, @date, 'sales_invoice', @customer, 'draft', 1000)
            RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch, date, customer = customer.Id
        });
        await SqlAsync("""
            INSERT INTO commercial_document_lines (id, document_id, line_no, item_id,
                unit_id, quantity, unit_price, net_amount, total_amount,
                booking_line_id)
            VALUES (@id, @doc, 1, @item, @unit, 1, 1000, 1000, 1000, @line)
            """, new
        {
            id = Guid.CreateVersion7(), doc = invoiceId, item = item.Id,
            unit = item.BaseUnitId, line = lineId
        });

        // فرق تسوية عميل سالب على سطر حجز بلا موظف: يخصم من خلية
        // «سيلفى» فيظهر تفصيلها تنفيذاً موجباً وتسوية سالبة.
        var freeLineId = await SqlGuidAsync("""
            INSERT INTO booking_lines (id, booking_id, line_no, item_id, unit_id,
                warehouse_id, quantity, unit_price, net_amount, tax_amount,
                total_amount, operation_type, employee_id)
            VALUES (@id, @booking, 2, @item, @unit, @warehouse, 1,
                    300, 300, 0, 300, 'normal', NULL) RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), booking = bookingId, item = item.Id,
            unit = item.BaseUnitId, warehouse
        });
        var settlementId = await SqlGuidAsync("""
            INSERT INTO customer_account_settlements (id, branch_id, customer_id,
                doc_date, status)
            VALUES (@id, @branch, @customer, @date, 'posted') RETURNING id
            """, new
        {
            id = Guid.CreateVersion7(), branch, customer = customer.Id, date
        });
        await SqlAsync("""
            INSERT INTO customer_account_settlement_lines (id, settlement_id,
                line_no, booking_id, booking_line_id, item_id, booking_date,
                booked_qty, consumed_qty, settled_qty, booked_unit_price,
                external_unit_price, refund_amount, revenue_adjustment)
            VALUES (@id, @settlement, 1, @booking, @line, @item, @date,
                    1, 1, 0, 300, 180, 0, -120)
            """, new
        {
            id = Guid.CreateVersion7(), settlement = settlementId,
            booking = bookingId, line = freeLineId, item = item.Id, date
        });

        var service = new PayrollReportingService(
            new PayrollReportingRepository(_db.Factory),
            new PayrollRunRepository(_db.Factory),
            new PayrollStatutoryRepository(_db.Factory),
            providers: new IPayrollDataProvider[]
            {
                new BranchCollectionPayrollDataProvider(_db.Factory)
            },
            commissions: new PayrollCommissionRepository(_db.Factory));
        var report = await service.RevenueAsync(branch, "فرع REV",
            new DateOnly(2026, 10, 24), new DateOnly(2026, 11, 23));

        Assert.Equal(2, report.Rows.Count);
        var row = report.Rows[0];
        Assert.False(row.IsSelfie);
        Assert.Equal(1200m, row.Total);
        var selfie = report.Rows[1];
        Assert.True(selfie.IsSelfie);
        Assert.Equal("سيلفى", selfie.NameAr);
        Assert.Equal(180m, selfie.Total);
        Assert.Equal("تصنيف REV", Assert.Single(report.Columns).NameAr);
        Assert.Equal(1380m, report.GrandTotal);
        Assert.Contains("سيلفى", report.ToCsv());
        // بلا شفتات مفتوحة في الفترة: الإيراد النقدي صفر بمنطق تحصيلات الشفتات.
        Assert.Equal(0m, report.CashRevenue);

        // تفصيل خلية «سيلفى» × التصنيف: تنفيذ موجب وتسوية سالبة،
        // ومجموع السطور يطابق الخلية.
        var detail = await service.RevenueDetailAsync(branch,
            new DateOnly(2026, 10, 24), new DateOnly(2026, 11, 23),
            employeeId: null, categoryId);
        Assert.Equal(2, detail.Count);
        Assert.Equal(selfie.Total, detail.Sum(d => d.Revenue));
        Assert.Contains(detail, d =>
            d.SourceType == PayrollRevenueSources.Execution && d.Revenue == 300m);
        Assert.Contains(detail, d =>
            d.SourceType == PayrollRevenueSources.SettlementDifference
            && d.Revenue == -120m);
        // تفصيل خلية الموظف: تنفيذ وجلسة بمجموع يطابق إجمالي صفه.
        var employeeDetail = await service.RevenueDetailAsync(branch,
            new DateOnly(2026, 10, 24), new DateOnly(2026, 11, 23),
            employeeId, categoryId);
        Assert.Equal(row.Total, employeeDetail.Sum(d => d.Revenue));
    }
}
