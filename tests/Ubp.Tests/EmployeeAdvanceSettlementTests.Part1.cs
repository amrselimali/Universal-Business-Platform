using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من EmployeeAdvanceSettlementTests — تقسيم لسقف 300 سطر (نفس الاختبارات، بلا تغيير).</summary>
public sealed partial class EmployeeAdvanceSettlementTests
{
    [Fact]
    public async Task Shared_treatment_account_rows_are_flagged_and_need_employee()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S5", "فرع حساب علاج مشترك");

        // موظفان مربوطان بنفس حساب تحميل الجلسة العلاجية ⇒ لا يمكن الجزم بموظف واحد.
        await CreateEmployeeAsync(actor.UserId, branch, "ADS-E5A", "موظف مشترك أ", chart["5420"].Id);
        await CreateEmployeeAsync(actor.UserId, branch, "ADS-E5B", "موظف مشترك ب", chart["5420"].Id);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 7), chart["5420"].Id,
            chart["1101"].Id, 60);

        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var filter = new EmployeeAdvanceFilter
        {
            BranchId = branch, From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        };
        var row = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.Null(row.EmployeeId);
        Assert.Null(row.EmployeeName);
        Assert.Equal(EmployeeAdvancePostingKinds.TreatmentAccountShared, row.Kind);
        Assert.Equal(60m, row.Debit);

        // التسوية بلا تحديد موظف لا تُخمّن الموظف، ويبقى السطر ظاهرًا بعد التسوية
        // بمتبقٍّ صفر (المسوَّى لا يختفي من الشاشة) — 0235.
        var settlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = row.LineId, Amount = 60,
            Method = EmployeeAdvanceSettlementMethods.Account, OffsetAccountId = chart["1101"].Id,
            SettleDate = new DateTime(2026, 4, 8)
        }, actor.UserId);
        Assert.Null(settlement.EmployeeId);
        var settledRow = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.Equal(60m, settledRow.SettledAmount);
        Assert.Equal(0m, settledRow.Debit - settledRow.SettledAmount);
    }


    [Fact]
    public async Task Manually_linked_account_pulls_postings_with_its_employee()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S6", "فرع ربط حساب إضافي");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E6", "موظف حساب إضافي",
            chart["5490"].Id);

        // حركة على حساب ليس حساب سلف الموظفين العام ولا حساب علاج في ملف الموظف.
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 9), chart["5430"].Id,
            chart["1101"].Id, 45);

        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var filter = new EmployeeAdvanceFilter
        {
            BranchId = branch, From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        };
        Assert.Empty(await repo.ListLinkedPostingsAsync(filter));

        // ربط الحساب بالموظف من تبويب «الحسابات المربوطة» ⇒ تظهر الحركة باسمه.
        var linked = await repo.AddLinkedAccountAsync(new EmployeeAdvanceLinkedAccountInput
        {
            AccountId = chart["5430"].Id, EmployeeId = employeeId, Kind = "advance"
        }, actor.UserId);
        Assert.Equal("موظف حساب إضافي", linked.EmployeeName);

        var posting = Assert.Single(await repo.ListLinkedPostingsAsync(filter));
        Assert.Equal(employeeId, posting.EmployeeId);
        Assert.Equal("موظف حساب إضافي", posting.EmployeeName);
        Assert.Equal(45m, posting.Debit);
        // الربط اليدوي يظهر بجانب الحسابات التلقائية (سلف/جزاءات/علاج) — 0234.
        Assert.Contains(await repo.ListLinkedAccountsAsync(),
            a => a.AccountId == chart["5430"].Id && !a.IsAutomatic);

        // فك الربط ⇒ تختفي الحركة من الشاشة.
        await repo.RemoveLinkedAccountAsync(linked.Id);
        Assert.Empty(await repo.ListLinkedPostingsAsync(filter));
        Assert.DoesNotContain(await repo.ListLinkedAccountsAsync(), a => !a.IsAutomatic);
    }


    private async Task<Guid> CreateTreasuryAsync(Guid userId, Guid branchId, string code,
        Guid accountId)
    {
        var treasuryId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(treasuryId, new TreasuryInput
        {
            BranchId = branchId, Code = code, NameAr = "خزينة " + code,
            TreasuryType = TreasuryTypes.Cash, AccountId = accountId
        }, userId);
        return treasuryId;
    }

    private async Task<Guid> CreateEmployeeAsync(Guid userId, Guid branchId, string code,
        string nameAr, Guid treatmentAccountId)
    {
        var employeeId = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(employeeId, new EmployeeInput
        {
            Code = code, NameAr = nameAr, BranchId = branchId,
            TreatmentAccountId = treatmentAccountId
        }, userId);
        return employeeId;
    }

    /// <summary>أصل بعدّاد في فرع (تصنيف + أصل) لاختبار تسويات العدّاد — 0230.</summary>
    private static async Task<Guid> CreateMeteredAssetAsync(Guid branchId, string code)
    {
        var categoryId = Guid.CreateVersion7();
        var assetId = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO asset_categories (id, code, name_ar, depreciation_method,
                useful_life_months, is_metered)
            VALUES (@id, @code, 'تصنيف تسوية العدّاد', 'LINEAR', 60, true)
            """, new { id = categoryId, code = "AC-" + code });
        await connection.ExecuteAsync("""
            INSERT INTO fixed_assets (id, code, name_ar, category_id, branch_id, purchase_date,
                cost, is_metered, meter_type, current_meter_value)
            VALUES (@id, @code, 'ماكينة تسوية العدّاد', @category, @branch, current_date, 1000,
                    true, 'UNITS', 0)
            """, new { id = assetId, code, category = categoryId, branch = branchId });
        return assetId;
    }

    /// <summary>
    /// تسوية عدّاد محمَّلة على موظف تظهر في تبويب «التسجيلات المربوطة» باسمه وبالمصدر
    /// «تسوية عدّاد»، حتى لو كان حساب علاجه مشتركًا بين أكثر من موظف (الموظف يُؤخذ من مستند
    /// التسوية نفسه) — 0230.
    /// </summary>
    [Fact]
    public async Task Meter_adjustment_charged_to_employee_shows_in_linked_postings()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.SalesRevenue,
            chart["4100"].Id);
        // 2026-12-05: تحميل فرق العدّاد على موظف يتطلب الحساب الافتراضي employee_penalties
        // مربوطاً وقت التسجيل (حارس إدخال) — ويُرحَّل عليه فعلاً (12.2). يُزال في النهاية
        // حتى لا تتأثر اختبارات الصنف الأخرى (قاعدة مشتركة).
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenalties,
            chart["5490"].Id);
        try
        {
            await MeterAdjustmentChargedToEmployeeAsync(actor, chart);
        }
        finally
        {
            await using var connection = await _db.Factory.OpenAsync();
            await connection.ExecuteAsync(
                "UPDATE posting_defaults SET account_id = NULL WHERE setting_key = @key",
                new { key = PostingKeys.EmployeePenalties });
        }
    }

    private async Task MeterAdjustmentChargedToEmployeeAsync(ActorContext actor,
        Dictionary<string, Account> chart)
    {
        var branch = await _db.CreateBranchAsync("ADS-S7", "فرع تسوية العدّاد");
        // حساب علاج مشترك بين موظفين: الاسم لا يُستنتج من الحساب بل من مستند التسوية.
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E7A",
            "موظف تسوية أ", chart["5490"].Id);
        await CreateEmployeeAsync(actor.UserId, branch, "ADS-E7B", "موظف تسوية ب",
            chart["5490"].Id);
        var assetId = await CreateMeteredAssetAsync(branch, "ADS-AS-7");

        var adjustment = await _db.Assets().AddMeterAdjustmentAsync(actor,
            new AssetMeterAdjustmentInput
            {
                AssetId = assetId, AdjustedAt = new DateTime(2026, 4, 12), Units = 10,
                UnitPrice = 3, ChargeType = MeterAdjustmentChargeTypes.Employee,
                EmployeeId = employeeId, Note = "فرق عدّاد محمّل"
            });
        Assert.Equal(30m, adjustment.TotalAmount);
        Assert.NotNull(adjustment.JournalEntryId);

        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var posting = Assert.Single(await repo.ListLinkedPostingsAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, EmployeeId = employeeId,
            From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        }));
        Assert.Equal(employeeId, posting.EmployeeId);
        Assert.Equal("موظف تسوية أ", posting.EmployeeName);
        Assert.Equal(30m, posting.Debit);
        Assert.Equal(0m, posting.SettledAmount);
        Assert.Equal("meter_adjustment", posting.SourceType);
        // 2026-12-05: التحميل على موظف يرحَّل على حساب employee_penalties (12.2)،
        // فالتصنيف «penalty» لا «treatment_account» — والموظف يبقى من مستند التسوية.
        Assert.Equal(EmployeeAdvancePostingKinds.PenaltyAccount, posting.Kind);

        // وحدات سالبة ⇒ القيد يبقى **مدينًا** على حساب الموظف (اتجاه ثابت) — 0231.
        await _db.Assets().AddMeterAdjustmentAsync(actor, new AssetMeterAdjustmentInput
        {
            AssetId = assetId, AdjustedAt = new DateTime(2026, 4, 13), Units = -4, UnitPrice = 3,
            ChargeType = MeterAdjustmentChargeTypes.Employee, EmployeeId = employeeId,
            Note = "عكس جزء من الفرق"
        });

        var all = await repo.ListLinkedPostingsAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, EmployeeId = employeeId,
            From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        });
        Assert.Equal(2, all.Count);
        Assert.All(all, posting => Assert.Equal(employeeId, posting.EmployeeId));
        Assert.Equal(42m, all.Sum(posting => posting.Debit));
        Assert.Equal(0m, all.Sum(posting => posting.Credit));
    }

    /// <summary>
    /// السلفة تُرحَّل **فورًا** حتى مع شفت مفتوح (0232)، ويمكن صرفها من **حساب في الشجرة**
    /// بدل الخزينة (دائن = الحساب المختار، وبلا خزينة على المستند).
    /// </summary>
    [Fact]
    public async Task Advance_posts_immediately_with_open_shift_and_can_be_paid_from_a_chart_account()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5100"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S8", "فرع سلفة فورية");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E8",
            "موظف سلفة فورية", chart["5410"].Id);
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T8", chart["1101"].Id);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        // 1) سلفة من الخزينة أثناء شفت مفتوح **من شاشة السلف** ⇒ القيد **مرحّل** فورًا.
        var cashAdvance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury, Amount = 100,
            DocDate = DateTime.Today, PostImmediately = true
        }, actor.UserId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var cashEntry = await connection.QuerySingleAsync<(string Status, Guid? ShiftId)>(
            "SELECT status, shift_id FROM journal_entries WHERE id = @id",
            new { id = cashAdvance.JournalEntryId });
        Assert.Equal("posted", cashEntry.Status);
        Assert.Null(cashEntry.ShiftId);

        // 1ب) نفس السلفة **من شاشة المصروفات التشغيلية** (بلا PostImmediately) تبقى مسودة
        // مرتبطة بالشفت المفتوح — لم يتغيّر سلوكها — 0232.
        var deferredAdvance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury, Amount = 40,
            DocDate = DateTime.Today
        }, actor.UserId);
        var deferredEntry = await connection.QuerySingleAsync<(string Status, Guid? ShiftId)>(
            "SELECT status, shift_id FROM journal_entries WHERE id = @id",
            new { id = deferredAdvance.JournalEntryId });
        Assert.Equal("draft", deferredEntry.Status);
        Assert.Equal(shift.Id, deferredEntry.ShiftId);

        // 2) سلفة من **حساب شجرة** بدل الخزينة ⇒ دائن = الحساب المختار وبلا خزينة.
        var accountAdvance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = Guid.Empty,
            CreditAccountId = chart["1101"].Id, Amount = 75, DocDate = DateTime.Today,
            PostImmediately = true
        }, actor.UserId);
        Assert.Null(accountAdvance.TreasuryId);
        Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM journal_entries WHERE id = @id",
            new { id = accountAdvance.JournalEntryId }));
        Assert.Equal(chart["1101"].Id, await connection.ExecuteScalarAsync<Guid>(
            "SELECT account_id FROM journal_entry_lines WHERE entry_id = @id AND line_no = 2",
            new { id = accountAdvance.JournalEntryId }));
    }

}
