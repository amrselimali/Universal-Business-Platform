using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من AssetMeterStatementTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class AssetMeterStatementTests
{
    /// <summary>
    /// استهلاك التنفيذ يظهر في كشف المتابعة بـ**يوم الشفت** الذي ينتمي إليه — لا بتاريخ تسجيل
    /// المستند ولا بتاريخ ترحيله/اعتماد مراجعته: تنفيذ/مستند معدّل أُنشئ اليوم لشفت يوم 29 يظهر
    /// يوم 29 (حتى وهو مسودة) ولا يظهر في يوم لا شفت فيه — 0221.
    /// </summary>
    [Fact]
    public async Task Execution_consumption_follows_its_shift_day_not_the_approval_date()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CustomerReceivable,
            chart["1110"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);

        var branch = await _db.CreateBranchAsync("MC-B-4", "فرع تاريخ التسجيل");
        var warehouse = await _db.CreateWarehouseAsync("MC-W-4", "مخزن تاريخ التسجيل", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "MC-U-4", NameAr = "وحدة تاريخ التسجيل" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "MC-SV-4", NameAr = "خدمة تاريخ التسجيل", ItemType = "SERVICE",
            BaseUnitId = unit.Id,
            Units = new List<ItemUnitInput> { new() { UnitId = unit.Id, ConversionFactor = 1 } }
        });
        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("""
                INSERT INTO asset_categories
                    (id, code, name_ar, depreciation_method, useful_life_months, is_metered)
                VALUES (@id, 'MC-AC-4', 'تصنيف تاريخ التسجيل', 'LINEAR', 60, true)
                """, new { id = categoryId });
            await c.ExecuteAsync("""
                INSERT INTO fixed_assets
                    (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                     meter_type, current_meter_value)
                VALUES (@id, 'MC-AS-4', 'ماكينة تاريخ التسجيل', @category, @branch, current_date, 1000,
                        true, 'UNITS', 0)
                """, new { id = assetId, category = categoryId, branch });
            await c.ExecuteAsync("UPDATE items SET is_metered = true WHERE id = @id",
                new { id = service.Id });
        }

        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "MC-C-4", NameAr = "عميل تاريخ التسجيل" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MC-E-4", NameAr = "موظف تاريخ التسجيل", IsServiceExecutor = true },
            actor.UserId);
        // ==== shift + execution ====
        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var booking = await _db.BookingService().CreateAsync(actor, new BookingInput
        {
            BranchId = branch, BookingDate = DateTime.Today, CustomerId = customer.Id,
            AssignedEmployeeId = employeeId,
            Lines = { new BookingLineInput { ItemId = service.Id, UnitId = service.BaseUnitId,
                WarehouseId = warehouse, Quantity = 1, UnitPrice = 100 } }
        });
        await _db.BookingService().ConfirmAsync(actor, booking.Id);
        var line = (await _db.BookingService().GetAsync(actor, booking.Id)).Lines.Single();
        var execution = await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = line.Id, Quantity = 1, MeteredAssetId = assetId, MeterUnits = 3 });

        // التنفيذ سُجّل اليوم لكنه ينتمي لشفت **يوم أمس** ⇒ يظهر في يوم أمس لا اليوم.
        var yesterday = DateTime.Today.AddDays(-1);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            await c.ExecuteAsync(
                "UPDATE cashier_shifts SET opened_at = opened_at - interval '1 day' " +
                "WHERE id = @id", new { id = shift.Id });
        }

        // قبل الترحيل: المسودة تظهر في يوم الشفت (أمس) ولا تظهر اليوم.
        var draftYesterday = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, yesterday);
        Assert.Equal(3m, Assert.Single(draftYesterday.Rows).Consumed);
        Assert.Contains(draftYesterday.Movements, m => m.IsDraft && m.Units == 3m);
        Assert.Equal(0m, Assert.Single((await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today)).Rows).Consumed);

        // اعتماد المراجعة اليوم: الترحيل يُنشئ قراءة اليوم، لكن الاستهلاك يبقى في يوم التسجيل.
        await shifts.CloseShiftAsync(actor, shift.Id);
        await shifts.ReviewShiftAsync(actor, shift.Id);

        var postedYesterday = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, yesterday);
        Assert.Equal(3m, Assert.Single(postedYesterday.Rows).Consumed);
        Assert.DoesNotContain(postedYesterday.Movements, m => m.IsDraft);
        Assert.Contains(postedYesterday.Movements,
            m => !m.IsAdjustment && !m.IsDraft && m.Units == 3m);
        Assert.Equal(0m, Assert.Single((await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today)).Rows).Consumed);
    }

    /// <summary>
    /// تسلسل الكشف: «بداية المدة» لكل فترة = «الرصيد» (آخر المدة) للفترة السابقة، وليست آخر
    /// قيمة قراءة مسجَّلة — فيقرأ الكشف متصلًا، وتظهر فروق القراءة الفعلية في خانة «الفرق» — 0221.
    /// </summary>
    [Fact]
    public async Task Opening_balance_rolls_over_from_previous_period_closing()
    {
        var actor = await _db.AdminActorAsync();
        var asset = await CreateAssetAsync("MC-3");
        var day1 = DateTime.Today.AddDays(-2);
        var day2 = DateTime.Today.AddDays(-1);
        var day3 = DateTime.Today;

        await AddReadingRowAsync(asset.Id, new DateTimeOffset(day1.AddHours(12)), 100m, 100m);
        // قراءة فعلية بقفزة (500) بلا استهلاك: يجب ألّا تكسر تسلسل الرصيد.
        await AddReadingRowAsync(asset.Id, new DateTimeOffset(day2.AddHours(12)), 500m, 0m);

        var statement = await _db.Assets().MeterStatementAsync(actor, asset.Id,
            MeterStatementModes.Day, day1, day3);

        Assert.Equal(3, statement.Rows.Count);
        Assert.Equal(0m, statement.Rows[0].Opening);
        Assert.Equal(100m, statement.Rows[0].Closing);

        Assert.Equal(100m, statement.Rows[1].Opening);      // من رصيد اليوم السابق لا من القراءة
        Assert.Equal(100m, statement.Rows[1].Closing);
        Assert.Equal(500m, statement.Rows[1].ActualReading);
        Assert.Equal(400m, statement.Rows[1].Difference);   // فرق القراءة الفعلية

        Assert.Equal(100m, statement.Rows[2].Opening);      // يتسلسل من اليوم السابق أيضًا
        Assert.Equal(100m, statement.Rows[2].Closing);
    }

    /// <summary>
    /// تحميل فرق تسوية العدّاد: على حساب من الشجرة أو على موظف عبر **الافتراضي
    /// employee_penalties (12.2)** لا عبر حساب علاجه — بسعر وحدة (الإجمالي =
    /// |الوحدات| × السعر) وإنشاء قيد «meter_adjustment» مرحّلًا: مدين حساب التحميل /
    /// دائن الإيرادات — 0230.
    /// </summary>
    [Fact]
    public async Task Adjustment_can_be_charged_to_a_chart_account_or_to_employee_penalties()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("MC-B-5", "فرع تحميل فرق العدّاد");
        var asset = await CreateAssetAsync("MC-5", branch);
        var chargeAccount = chart["5100"].Id;

        var toAccount = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = 12, UnitPrice = 2.5m,
                ChargeType = MeterAdjustmentChargeTypes.Account, AccountId = chargeAccount,
                Note = "فرق عدّاد محمّل على حساب"
            });
        Assert.Equal(30m, toAccount.TotalAmount);
        Assert.NotNull(toAccount.JournalEntryId);

        // حساب العلاج المربوط بالموظف لا يُستخدم في التحميل (12.2) — التحميل على موظف
        // يرحَّل دائمًا على الافتراضي employee_penalties (1150)؛ وحساب العلاج لا بد أن
        // يكون بلا طرف (كحساب سلف/عهد) — حسابات الذمم تتطلب عميلًا/موردًا.
        var treatmentAccount = chart.Values.First(a => !a.IsGroup &&
            a.AccountType != AccountTypes.AssetReceivable &&
            a.AccountType != AccountTypes.LiabilityPayable).Id;
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "MC-E-5", NameAr = "موظف تحميل فرق العدّاد",
            TreatmentAccountId = treatmentAccount
        }, actor.UserId);

        var toEmployee = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = -4, UnitPrice = 5m,
                ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
                Note = "خصم على الموظف"
            });
        Assert.Equal(20m, toEmployee.TotalAmount);
        Assert.NotNull(toEmployee.JournalEntryId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var lines = (await connection.QueryAsync<(Guid AccountId, decimal Debit, decimal Credit)>(
            "SELECT account_id, debit, credit FROM journal_entry_lines WHERE entry_id = @id " +
            "ORDER BY line_no", new { id = toAccount.JournalEntryId })).ToList();
        Assert.Equal(chargeAccount, lines[0].AccountId);
        Assert.Equal(30m, lines[0].Debit);
        // دائن إيرادات تسويات العدادات (4920 — مربوطة من الشجرة القياسية) لا إيراد المبيعات.
        Assert.Equal(chart["4920"].Id, lines[1].AccountId);
        Assert.Equal(30m, lines[1].Credit);

        // الوحدات سالبة ⇒ اتجاه القيد ثابت: مدين الافتراضي employee_penalties /
        // دائن الإيرادات (0231) — لا حساب العلاج.
        var employeeLines = (await connection.QueryAsync<(Guid AccountId, decimal Debit,
            decimal Credit)>(
            "SELECT account_id, debit, credit FROM journal_entry_lines WHERE entry_id = @id " +
            "ORDER BY line_no", new { id = toEmployee.JournalEntryId })).ToList();
        Assert.Equal(chart["1150"].Id, employeeLines[0].AccountId);
        Assert.Equal(20m, employeeLines[0].Debit);
        Assert.Equal(chart["4920"].Id, employeeLines[1].AccountId);
        Assert.Equal(20m, employeeLines[1].Credit);

        var status = await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = toAccount.JournalEntryId });
        Assert.Equal("posted", status);
    }

    /// <summary>تحميل الفرق على موظف بلا حساب علاج أو بسعر صفر يُرفض برسالة واضحة — 0230.</summary>
    /// <summary>
    /// تحميل فرق العدّاد على موظف (12.2): لا يشترط حساب علاج للموظف — التحميل يرحَّل
    /// على الافتراضي employee_penalties (1150)؛ أما سعر الوحدة فإلزامي (صفر ⇒ رفض).
    /// </summary>
    [Fact]
    public async Task Charged_adjustment_without_treatment_account_uses_penalties_default_and_requires_unit_price()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("MC-B-6", "فرع تحميل بلا حساب علاج");
        var asset = await CreateAssetAsync("MC-6", branch);

        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MC-E-6", NameAr = "موظف بلا حساب علاج", BranchId = branch }, actor.UserId);

        // بلا حساب علاج: التسوية تنجح وتُحمَّل على الافتراضي employee_penalties (12.2).
        var charged = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, Units = 2, UnitPrice = 3m,
                ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
                Note = "بلا حساب علاج"
            });
        Assert.Equal(6m, charged.TotalAmount);
        Assert.NotNull(charged.JournalEntryId);
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        Assert.Equal(chart["1150"].Id, await connection.ExecuteScalarAsync<Guid>(
            "SELECT account_id FROM journal_entry_lines WHERE entry_id = @id AND line_no = 1",
            new { id = charged.JournalEntryId }));

        var noPrice = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, Units = 2, UnitPrice = 0m,
                ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
                Note = "بلا سعر وحدة"
            }));
        Assert.Equal("validation.meter_adjustment_price", noPrice.Code);
    }

}
