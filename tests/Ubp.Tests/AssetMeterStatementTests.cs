using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// متابعة عدّاد الأصل: إجماليات بالشهر/اليوم/يوم محدد (بداية المدة + المستهلك + التسويات +
/// الرصيد)، وحركات القراءات والتسويات، وإضافة تسوية لعدّاد الجهاز.
/// </summary>
public sealed class AssetMeterStatementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public AssetMeterStatementTests(TestDb db) => _db = db;

    private static async Task<Guid> CreateCategoryAsync()
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<Guid>("""
            INSERT INTO asset_categories (code, name_ar, is_metered, useful_life_months)
            VALUES (@code, @name, true, 60) RETURNING id
            """, new { code = "MC" + Guid.NewGuid().ToString("N")[..6], name = "تصنيف عدّاد" });
    }

    private async Task<FixedAsset> CreateAssetAsync(string code, Guid? branchId = null,
        decimal meterUnitPrice = 0)
    {
        var actor = await _db.AdminActorAsync();
        var category = await CreateCategoryAsync();
        return await _db.Assets().CreateAsync(actor, new AssetInput
        {
            Code = code, NameAr = "ماكينة متابعة عدّاد", CategoryId = category, Cost = 1000,
            IsMetered = true, MeterType = MeterTypes.Copies, BranchId = branchId,
            MeterUnitPrice = meterUnitPrice
        });
    }

    private static async Task AddReadingRowAsync(Guid assetId, DateTimeOffset at, decimal value,
        decimal delta)
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        // Npgsql لا يقبل DateTimeOffset بإزاحة غير صفرية في timestamptz ⇒ يُرسل نفس اللحظة بتوقيت UTC.
        await connection.ExecuteAsync("""
            INSERT INTO asset_meter_readings (asset_id, reading_at, value, delta, source)
            VALUES (@assetId, @at, @value, @delta, 'MANUAL')
            """, new { assetId, at = at.ToUniversalTime(), value, delta });
    }

    [Fact]
    public async Task Monthly_statement_reports_opening_consumed_adjustments_and_balance()
    {
        var actor = await _db.AdminActorAsync();
        var asset = await CreateAssetAsync("MC-1");

        var thisMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var lastMonth = thisMonth.AddMonths(-1);

        await AddReadingRowAsync(asset.Id, new DateTimeOffset(lastMonth.AddDays(14).AddHours(12)),
            100, 100);
        await AddReadingRowAsync(asset.Id, new DateTimeOffset(thisMonth.AddDays(4).AddHours(12)),
            150, 50);
        await AddReadingRowAsync(asset.Id, new DateTimeOffset(thisMonth.AddDays(20).AddHours(12)),
            180, 30);

        await _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
        {
            AssetId = asset.Id, AdjustedAt = thisMonth.AddDays(10), Units = 20, Note = "زيادة جرد"
        });
        await _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
        {
            AssetId = asset.Id, AdjustedAt = thisMonth.AddDays(25), Units = -5, Note = "خصم خطأ قراءة"
        });

        var statement = await _db.Assets().MeterStatementAsync(actor, asset.Id,
            MeterStatementModes.Month, lastMonth, thisMonth);

        Assert.Equal(2, statement.Rows.Count);
        var previous = statement.Rows[0];
        Assert.Equal(0m, previous.Opening);
        Assert.Equal(100m, previous.Consumed);
        Assert.Equal(100m, previous.Closing);

        var current = statement.Rows[1];
        Assert.Equal(100m, current.Opening);
        Assert.Equal(80m, current.Consumed);
        Assert.Equal(15m, current.Adjustments);
        Assert.Equal(195m, current.Closing);
        Assert.Contains("زيادة جرد", current.AdjustmentNotes);
        Assert.Contains("خصم خطأ قراءة", current.AdjustmentNotes);

        Assert.Equal(5, statement.Movements.Count);
        Assert.Contains(statement.Movements, m => m.IsAdjustment && m.Units == 20m);
        Assert.Contains(statement.Movements, m => !m.IsAdjustment && m.Value == 180m);
    }

    [Fact]
    public async Task Single_day_statement_and_adjustment_validation()
    {
        var actor = await _db.AdminActorAsync();
        var asset = await CreateAssetAsync("MC-2");
        var today = DateTime.Today;

        await AddReadingRowAsync(asset.Id, new DateTimeOffset(today.AddHours(10)), 40, 40);

        var statement = await _db.Assets().MeterStatementAsync(actor, asset.Id,
            MeterStatementModes.SingleDay, today);
        Assert.Single(statement.Rows);
        Assert.Equal(40m, statement.Rows[0].Consumed);
        Assert.Single(statement.Movements);

        var noUnits = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            { AssetId = asset.Id, Units = 0, Note = "بدون وحدات" }));
        Assert.Equal("validation.meter_adjustment_units", noUnits.Code);

        var noNote = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            { AssetId = asset.Id, Units = 3 }));
        Assert.Equal("validation.meter_adjustment_note", noNote.Code);
    }

    /// <summary>
    /// كشف متابعة العدّاد يحتسب استهلاك **التنفيذات المسودة** (لم تُرحَّل) مع المرحّل، ويعرض
    /// «القراءة الفعلية» = آخر قراءة يدوية في الفترة (غير محسوبة) و«الفرق» = الفعلية − الرصيد — 0221.
    /// </summary>
    [Fact]
    public async Task Statement_includes_draft_consumption_and_actual_reading_columns()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.CustomerReceivable,
            chart["1110"].Id);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);

        var branch = await _db.CreateBranchAsync("MC-B-3", "فرع كشف العداد");
        var warehouse = await _db.CreateWarehouseAsync("MC-W-3", "مخزن كشف العداد", branch);
        var unit = await _db.UnitRepo.CreateAsync(new UnitInput
        { Code = "MC-U-3", NameAr = "وحدة كشف العداد" });
        var service = await _db.ItemRepo.CreateAsync(new ItemInput
        {
            Code = "MC-SV-3", NameAr = "خدمة كشف العداد", ItemType = "SERVICE",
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
                VALUES (@id, 'MC-AC-3', 'تصنيف كشف العداد', 'LINEAR', 60, true)
                """, new { id = categoryId });
            await c.ExecuteAsync("""
                INSERT INTO fixed_assets
                    (id, code, name_ar, category_id, branch_id, purchase_date, cost, is_metered,
                     meter_type, current_meter_value)
                VALUES (@id, 'MC-AS-3', 'ماكينة كشف العداد', @category, @branch, current_date, 1000,
                        true, 'UNITS', 0)
                """, new { id = assetId, category = categoryId, branch });
            await c.ExecuteAsync("UPDATE items SET is_metered = true WHERE id = @id",
                new { id = service.Id });
        }

        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "MC-C-3", NameAr = "عميل كشف العداد" });
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MC-E-3", NameAr = "موظف كشف العداد", IsServiceExecutor = true },
            actor.UserId);

        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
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
        await _db.Executions().ExecuteAsync(actor, new BookingExecutionInput
        { BookingLineId = line.Id, Quantity = 1, MeteredAssetId = assetId, MeterUnits = 3 });
        // القراءة الفعلية يدويًا داخل الشفت = 3 (بلا وحدات استهلاك إضافية).
        await _db.TreasuryService().SetMeterReadingAsync(actor, assetId, 3);

        var statement = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today);
        var row = Assert.Single(statement.Rows);
        Assert.Equal(3m, row.Consumed);       // تنفيذ مسودة لم يُرحَّل بعد
        Assert.Equal(3m, row.Closing);
        Assert.Equal(3m, row.ActualReading);
        Assert.Equal(0m, row.Difference);
        Assert.Contains(statement.Movements, m => m.IsDraft && m.Units == 3m);

        // بعد الاعتماد: الترحيل يُنشئ قراءة عدّاد بنفس الوحدات ⇒ لا احتساب مزدوج.
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        var after = await _db.Assets().MeterStatementAsync(actor, assetId,
            MeterStatementModes.SingleDay, DateTime.Today);
        var afterRow = Assert.Single(after.Rows);
        Assert.Equal(3m, afterRow.Consumed);
        Assert.Equal(3m, afterRow.Closing);
        Assert.Equal(3m, afterRow.ActualReading);
        Assert.Equal(0m, afterRow.Difference);
        Assert.DoesNotContain(after.Movements, m => m.IsDraft);
    }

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
    /// تحميل فرق تسوية العدّاد: على حساب من الشجرة أو على موظف عبر **حساب العلاج** المربوط به،
    /// بسعر وحدة (الإجمالي = |الوحدات| × السعر) وإنشاء قيد «meter_adjustment» مرحّلًا:
    /// مدين حساب التحميل / دائن الإيرادات — 0230.
    /// </summary>
    [Fact]
    public async Task Adjustment_can_be_charged_to_a_chart_account_or_an_employee_treatment_account()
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

        // حساب العلاج لا بد أن يكون بلا طرف (كحساب سلف/عهد) — حسابات الذمم تتطلب عميلًا/موردًا.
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
        Assert.Equal(chart["4100"].Id, lines[1].AccountId);
        Assert.Equal(30m, lines[1].Credit);

        // الوحدات سالبة ⇒ اتجاه القيد ثابت: مدين حساب العلاج / دائن الإيرادات (0231).
        var employeeLines = (await connection.QueryAsync<(Guid AccountId, decimal Debit,
            decimal Credit)>(
            "SELECT account_id, debit, credit FROM journal_entry_lines WHERE entry_id = @id " +
            "ORDER BY line_no", new { id = toEmployee.JournalEntryId })).ToList();
        Assert.Equal(treatmentAccount, employeeLines[0].AccountId);
        Assert.Equal(20m, employeeLines[0].Debit);
        Assert.Equal(chart["4100"].Id, employeeLines[1].AccountId);
        Assert.Equal(20m, employeeLines[1].Credit);

        var status = await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = toAccount.JournalEntryId });
        Assert.Equal("posted", status);
    }

    /// <summary>تحميل الفرق على موظف بلا حساب علاج أو بسعر صفر يُرفض برسالة واضحة — 0230.</summary>
    [Fact]
    public async Task Charged_adjustment_requires_treatment_account_and_unit_price()
    {
        var actor = await _db.AdminActorAsync();
        await _db.SeedAccountingAsync();
        var asset = await CreateAssetAsync("MC-6");

        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        { Code = "MC-E-6", NameAr = "موظف بلا حساب علاج" }, actor.UserId);

        var noAccount = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, Units = 2, UnitPrice = 3m,
                ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
                Note = "بلا حساب علاج"
            }));
        Assert.Equal("validation.employee_treatment_account_missing", noAccount.Code);

        var noPrice = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, Units = 2, UnitPrice = 0m,
                ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
                Note = "بلا سعر وحدة"
            }));
        Assert.Equal("validation.meter_adjustment_price", noPrice.Code);
    }

    /// <summary>
    /// سلوك قيد تسوية العدّاد بالنسبة للشفت (0220/0230): أثناء شفت **مفتوح** (أو مغلق بانتظار
    /// اعتماد المراجعة) يبقى القيد **مسودة** مربوطة بالشفت ولا يظهر في الأستاذ، ثم يُرحَّل تلقائيًا
    /// مع **اعتماد المراجعة**؛ وبلا شفت يُرحَّل فورًا.
    /// </summary>
    [Fact]
    public async Task Adjustment_entry_defers_to_the_open_shift_and_posts_on_review_approval()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("MC-B-7", "فرع تأجيل تسوية العدّاد");
        var asset = await CreateAssetAsync("MC-7", branch);

        // 1) شفت مفتوح ⇒ مسودة على الشفت (لا تدخل الأستاذ).
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var adjustment = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = 3, UnitPrice = 10,
                ChargeType = MeterAdjustmentChargeTypes.Account, AccountId = chart["5100"].Id,
                Note = "تسوية داخل شفت مفتوح"
            });
        Assert.Equal(30m, adjustment.TotalAmount);
        Assert.Equal("draft", adjustment.EntryStatus);

        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var entry = await c.QuerySingleAsync<(string Status, Guid? ShiftId)>(
                "SELECT status, shift_id FROM journal_entries WHERE id = @id",
                new { id = adjustment.JournalEntryId });
            Assert.Equal("draft", entry.Status);
            Assert.Equal(shift.Id, entry.ShiftId);
        }

        // 2) الشفت مغلق بانتظار المراجعة ⇒ يبقى مسودة (لا يُرحَّل قبل الاعتماد).
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var status = await c.ExecuteScalarAsync<string>(
                "SELECT status FROM journal_entries WHERE id = @id",
                new { id = adjustment.JournalEntryId });
            Assert.Equal("draft", status);
        }

        // 3) اعتماد المراجعة ⇒ يُرحَّل القيد تلقائيًا مع قيود الشفت.
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        await using (var c = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await c.OpenAsync();
            var status = await c.ExecuteScalarAsync<string>(
                "SELECT status FROM journal_entries WHERE id = @id",
                new { id = adjustment.JournalEntryId });
            Assert.Equal("posted", status);
        }

        // 4) بلا شفت (بعد اعتماد المراجعة) ⇒ ترحيل فوري.
        var afterApproval = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = -2, UnitPrice = 5,
                ChargeType = MeterAdjustmentChargeTypes.Account, AccountId = chart["5100"].Id,
                Note = "تسوية بعد اعتماد الشفت"
            });
        Assert.Equal("posted", afterApproval.EntryStatus);
    }

    /// <summary>
    /// تسوية فرق عدّاد من **تقرير الشفت** (0231): تُحمَّل على موظف بسعر وحدة، القيد دائمًا
    /// **مدين حساب علاج الموظف / دائن إيرادات تسويات العدادات** مهما كانت إشارة الوحدات، ويبقى
    /// مسودة على الشفت ويُعتمد مع اعتماد المراجعة، والتعديل يُحدِّث نفس التسوية قبل الترحيل
    /// ويُرفض بعده. كذلك تُعرض موظفو دوام يوم الشفت.
    /// </summary>
    [Fact]
    public async Task Shift_meter_adjustment_charges_employee_and_posts_with_shift_review()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.MeterAdjustmentRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("MC-B-9", "فرع تسوية فرق العدّاد");
        var asset = await CreateAssetAsync("MC-9", branch, 2m);
        Assert.Equal(2m, asset.MeterUnitPrice);

        var treatmentAccount = chart.Values.First(a => !a.IsGroup &&
            a.AccountType != AccountTypes.AssetReceivable &&
            a.AccountType != AccountTypes.LiabilityPayable).Id;
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = "MC-E-9", NameAr = "موظف فرق العدّاد",
            TreatmentAccountId = treatmentAccount
        }, actor.UserId);

        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        // موظفو دوام يوم الشفت: بلا بيانات حضور ⇒ كل موظفي الفرع النشطين.
        var onDuty = await _db.Assets().ShiftDayEmployeesAsync(actor, shift.Id);
        Assert.Contains(onDuty, e => e.Id == employeeId);

        var adjustment = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = -10, UnitPrice = 3,
                Note = "فرق عداد الشفت", ShiftId = shift.Id,
                EmployeeId = employeeId, Source = MeterAdjustmentSources.Shift
            });
        Assert.Equal(30m, adjustment.TotalAmount);
        Assert.Equal("draft", adjustment.EntryStatus);
        Assert.Equal(shift.Id, adjustment.ShiftId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var lines = (await connection.QueryAsync<(string Code, decimal Debit, decimal Credit)>("""
            SELECT acc.code, l.debit, l.credit
            FROM journal_entry_lines l
            JOIN accounts acc ON acc.id = l.account_id
            WHERE l.entry_id = @id ORDER BY l.line_no
            """, new { id = adjustment.JournalEntryId })).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(treatmentAccount,
            await connection.ExecuteScalarAsync<Guid>(
                "SELECT account_id FROM journal_entry_lines WHERE entry_id = @id AND line_no = 1",
                new { id = adjustment.JournalEntryId }));
        Assert.Equal(30m, lines[0].Debit);              // مدين الموظف رغم الوحدات السالبة
        Assert.Equal("4100", lines[1].Code.Trim());     // دائن إيرادات تسويات العدادات
        Assert.Equal(30m, lines[1].Credit);

        // تعديل الكمية/السعر قبل الترحيل: نفس التسوية، ويُستبدل القيد المسودة.
        var edited = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = -12, UnitPrice = 3,
                Note = "تعديل فرق العداد", ShiftId = shift.Id,
                EmployeeId = employeeId, Source = MeterAdjustmentSources.Shift
            });
        Assert.Equal(adjustment.Id, edited.Id);
        Assert.Equal(36m, edited.TotalAmount);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM asset_meter_adjustments WHERE shift_id = @id",
            new { id = shift.Id }));
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM journal_entries WHERE shift_id = @id",
            new { id = shift.Id }));

        // اعتماد المراجعة ⇒ يُرحَّل القيد، وبعدها يُرفض التعديل.
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id", new { id = edited.JournalEntryId }));

        var locked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
            {
                AssetId = asset.Id, AdjustedAt = DateTime.Today, Units = -5, UnitPrice = 3,
                Note = "محاولة تعديل بعد الترحيل", ShiftId = shift.Id,
                EmployeeId = employeeId, Source = MeterAdjustmentSources.Shift
            }));
        Assert.Equal("validation.shift_meter_adjustment_posted", locked.Code);
    }

    /// <summary>
    /// تسوية فرق عدّاد الشفت لعدة موظفين (0233): الكمية فقط لكل موظف بسعر وحدة الأصل،
    /// ومجموع الوحدات لا يتجاوز الفرق، وكل قيد مسودة على الشفت يُرحَّل باعتماد المراجعة،
    /// وتظهر في تقرير الشفت مجمَّعة (عدد التسويات + الإجمالي).
    /// </summary>
    [Fact]
    public async Task Shift_meter_difference_can_be_allocated_to_multiple_employees()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.MeterAdjustmentRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("MC-B-12", "فرع توزيع فرق العدّاد");
        var asset = await CreateAssetAsync("MC-12", branch, 2m);
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(first, new EmployeeInput
        {
            Code = "MC-E-12A", NameAr = "موظف توزيع أ", TreatmentAccountId = chart["5200"].Id
        }, actor.UserId);
        await _db.EmployeeRepo.CreateAsync(second, new EmployeeInput
        {
            Code = "MC-E-12B", NameAr = "موظف توزيع ب", TreatmentAccountId = chart["5200"].Id
        }, actor.UserId);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });

        var results = await _db.Assets().SaveShiftAllocationsAsync(actor,
            new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Note = $"{asset.Code} — {asset.NameAr}",
                Allocations =
                {
                    new ShiftMeterAllocation { EmployeeId = first, Units = 6 },
                    new ShiftMeterAllocation { EmployeeId = second, Units = 4 }
                }
            });
        Assert.Equal(2, results.Count);
        Assert.Equal(20m, results.Sum(r => r.TotalAmount));   // (6+4) × 2
        Assert.All(results, r => Assert.Equal("draft", r.EntryStatus));

        // تجاوز الفرق يُرفض.
        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().SaveShiftAllocationsAsync(actor, new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Allocations = { new ShiftMeterAllocation { EmployeeId = first, Units = 11 } }
            }));
        Assert.Equal("validation.meter_allocation_over_difference", over.Code);

        // تكرار الموظف يُرفض.
        var duplicate = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.Assets().SaveShiftAllocationsAsync(actor, new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = 10,
                Allocations =
                {
                    new ShiftMeterAllocation { EmployeeId = first, Units = 3 },
                    new ShiftMeterAllocation { EmployeeId = first, Units = 2 }
                }
            }));
        Assert.Equal("validation.meter_allocation_duplicate", duplicate.Code);

        // تقرير الشفت يعرض التوزيع مجمَّعًا (عدد التسويات + إجمالي المبلغ)، وسعر الوحدة تلقائي.
        var report = await _db.TreasuryService().GetShiftReportAsync(actor, shift.Id);
        var row = Assert.Single(report.Meters.Where(m => m.AssetId == asset.Id));
        Assert.Equal(2, row.AdjustmentCount);
        Assert.Equal(20m, row.AdjustmentTotal);
        Assert.Equal(10m, row.AdjustmentUnits);
        Assert.Equal(2m, row.MeterUnitPrice);
    }
}
