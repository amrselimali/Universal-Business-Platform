using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// شاشة سلف وقروض الموظفين: التسويات (نقدًا/حساب/مرتب)، خطة التقسيط، والتقاط التسجيلات
/// الجديدة على حساب تحميل الجلسة العلاجية لكل موظف وحساب سلف الموظفين العام — 0226.
/// </summary>
public sealed class EmployeeAdvanceSettlementTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public EmployeeAdvanceSettlementTests(TestDb db) => _db = db;

    [Fact]
    public async Task Cash_settlement_posts_entry_and_reduces_remaining()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S1", "فرع تسوية السلفة");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T1", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E1", "موظف السلفة",
            chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 200,
            DocDate = new DateTime(2026, 4, 10)
        }, actor.UserId);

        var settlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            AdvanceId = advance.Id, Amount = 80,
            Method = EmployeeAdvanceSettlementMethods.Cash, TreasuryId = treasury,
            SettleDate = new DateTime(2026, 4, 20)
        }, actor.UserId);

        Assert.Equal(120m, settlement.RemainingAmount);
        Assert.StartsWith("ADS", settlement.DocNo);
        Assert.NotNull(settlement.JournalEntryId);

        var filter = new EmployeeAdvanceFilter { BranchId = branch, Status = EmployeeAdvanceSettleStatuses.All };
        var row = Assert.Single(await repo.ListDetailedAsync(filter));
        Assert.Equal(80m, row.PaidAmount);
        Assert.Equal(120m, row.RemainingAmount);
        Assert.Equal(EmployeeAdvanceSettleStatuses.Partial, row.SettleStatus);
        Assert.Empty(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, Status = EmployeeAdvanceSettleStatuses.Open
        }));
        Assert.Single(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch, Status = EmployeeAdvanceSettleStatuses.Partial
        }));

        var movement = Assert.Single(await repo.ListMovementsAsync(advance.Id));
        Assert.Equal(80m, movement.Amount);
        Assert.Equal(EmployeeAdvanceSettlementMethods.Cash, movement.Method);

        // القيد مرحّل ومتوازن، ويظهر في الأستاذ باسم الموظف (سطر التسوية) — 0226.
        await using var connection = await _db.Factory.OpenAsync();
        var entry = await connection.QuerySingleAsync<(string Status, decimal Debit, decimal Credit)>(
            "SELECT status AS Status, total_debit AS Debit, total_credit AS Credit " +
            "FROM journal_entries WHERE id = @id",
            new { id = settlement.JournalEntryId!.Value });
        Assert.Equal("posted", entry.Status);
        Assert.Equal(80m, entry.Debit);
        Assert.Equal(80m, entry.Credit);

        var ledger = await _db.AccountingReports().LedgerAsync(actor, new LedgerRequest
        {
            AccountId = chart["5300"].Id, BranchId = branch,
            From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30),
            IncludeChildren = false
        });
        var creditRow = ledger.Rows.Single(r => r.Credit == 80m);
        Assert.Equal("موظف السلفة", creditRow.EmployeeName);
    }


    [Fact]
    public async Task Payroll_settlement_supports_installment_plan()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.PayrollDeductionsPayable,
            chart["2210"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S2", "فرع تقسيط السلفة");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T2", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E2", "موظف التقسيط",
            chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 300,
            DocDate = new DateTime(2026, 5, 1)
        }, actor.UserId);

        var plan = await repo.CreatePlanAsync(new EmployeeAdvancePlanInput
        {
            AdvanceId = advance.Id, Count = 3, FirstDueDate = new DateTime(2026, 6, 1)
        }, actor.UserId);
        Assert.Equal(3, plan.Count);
        Assert.Equal(300m, plan.Sum(p => p.Amount));
        Assert.Equal(new DateTime(2026, 8, 1), plan[2].DueDate);

        var first = plan[0];
        await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            AdvanceId = advance.Id, InstallmentId = first.Id, Amount = first.Amount,
            Method = EmployeeAdvanceSettlementMethods.Payroll, SettleDate = new DateTime(2026, 6, 1)
        }, actor.UserId);

        var installments = await repo.ListInstallmentsAsync(advance.Id);
        Assert.Equal("paid", installments[0].Status);
        Assert.Equal("open", installments[1].Status);
        Assert.Equal(200m, installments.Sum(i => i.RemainingAmount));

        var row = Assert.Single(await repo.ListDetailedAsync(new EmployeeAdvanceFilter
        {
            BranchId = branch
        }));
        Assert.Equal(100m, row.PaidAmount);
        Assert.Equal(1, row.PaidInstallments);
        Assert.Equal(3, row.InstallmentsCount);
    }


    [Fact]
    public async Task Linked_postings_pull_employee_treatment_and_advances_accounts()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5100"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S3", "فرع التسجيلات المربوطة");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E3", "موظف العلاج",
            chart["5410"].Id);

        // تسجيل على حساب تحميل الجلسة العلاجية الخاص بالموظف + تسجيل على حساب السلف العام.
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 5), chart["5410"].Id,
            chart["1101"].Id, 90);
        await _db.PostBalancedEntryAsync(branch, new DateTime(2026, 4, 6), chart["5100"].Id,
            chart["1101"].Id, 70);
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeeAdvances,
            chart["5100"].Id);

        var repo = new EmployeeAdvanceRepository(_db.Factory);
        var filter = new EmployeeAdvanceFilter
        {
            BranchId = branch, From = new DateTime(2026, 4, 1), To = new DateTime(2026, 4, 30)
        };
        var postings = await repo.ListLinkedPostingsAsync(filter);
        Assert.Equal(2, postings.Count);

        var treatment = Assert.Single(postings.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.TreatmentAccount));
        Assert.Equal(employeeId, treatment.EmployeeId);
        Assert.Equal("موظف العلاج", treatment.EmployeeName);
        Assert.Equal(90m, treatment.Debit);
        Assert.Equal(0m, treatment.SettledAmount);

        var advances = Assert.Single(postings.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.AdvancesAccount));
        Assert.Null(advances.EmployeeId);
        Assert.Equal(70m, advances.Debit);

        // تسوية جزئية على تسجيل حساب العلاج تُنقص المتاح وتُبقي السطر ظاهرًا.
        await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = treatment.LineId, Amount = 40,
            Method = EmployeeAdvanceSettlementMethods.Account, OffsetAccountId = chart["1101"].Id,
            SettleDate = new DateTime(2026, 4, 25)
        }, actor.UserId);

        var after = await repo.ListLinkedPostingsAsync(filter);
        var treatmentAfter = Assert.Single(after.Where(p =>
            p.Kind == EmployeeAdvancePostingKinds.TreatmentAccount));
        Assert.Equal(40m, treatmentAfter.SettledAmount);
        Assert.Equal(90m, treatmentAfter.Debit);
    }

    [Fact]
    public async Task Settling_more_than_remaining_is_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("ADS-S4", "فرع تجاوز التسوية");
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T4", chart["1101"].Id);
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E4", "موظف التجاوز",
            chart["5300"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var advance = await repo.CreateAndPostAsync(new EmployeeAdvanceInput
        {
            BranchId = branch, EmployeeId = employeeId, TreasuryId = treasury,
            ChargeAccountId = chart["5300"].Id, Amount = 50,
            DocDate = new DateTime(2026, 4, 10)
        }, actor.UserId);

        await Assert.ThrowsAsync<Ubp.Core.Results.ValidationAppException>(() => repo.SettleAsync(
            new EmployeeAdvanceSettlementInput
            {
                AdvanceId = advance.Id, Amount = 60,
                Method = EmployeeAdvanceSettlementMethods.Cash, TreasuryId = treasury,
                SettleDate = new DateTime(2026, 4, 12)
            }, actor.UserId));
    }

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

        // التسوية بلا تحديد موظف لا تُخمّن الموظف، وبعد التسوية يختفي السطر.
        var settlement = await repo.SettleAsync(new EmployeeAdvanceSettlementInput
        {
            SourceLineId = row.LineId, Amount = 60,
            Method = EmployeeAdvanceSettlementMethods.Account, OffsetAccountId = chart["1101"].Id,
            SettleDate = new DateTime(2026, 4, 8)
        }, actor.UserId);
        Assert.Null(settlement.EmployeeId);
        Assert.Empty(await repo.ListLinkedPostingsAsync(filter));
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
        Assert.Single(await repo.ListLinkedAccountsAsync());

        // فك الربط ⇒ تختفي الحركة من الشاشة.
        await repo.RemoveLinkedAccountAsync(linked.Id);
        Assert.Empty(await repo.ListLinkedPostingsAsync(filter));
        Assert.Empty(await repo.ListLinkedAccountsAsync());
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
        Assert.Equal(EmployeeAdvancePostingKinds.TreatmentAccount, posting.Kind);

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

    /// <summary>
    /// الجزاء: مدين **حساب علاج الموظف** / دائن إيرادات جزاءات الموظفين، وتُسوية عجز الخزينة:
    /// مدين حساب العجز / دائن الخزينة — كلاهما يُرحَّل فورًا — 0232.
    /// </summary>
    [Fact]
    public async Task Penalty_and_treasury_shortage_create_posted_entries()
    {
        var actor = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        await _db.AccountingSettings().SetDefaultAsync(actor, PostingKeys.EmployeePenaltyRevenue,
            chart["4100"].Id);
        var branch = await _db.CreateBranchAsync("ADS-S9", "فرع الجزاءات والعجز");
        var employeeId = await CreateEmployeeAsync(actor.UserId, branch, "ADS-E9", "موظف الجزاء",
            chart["5410"].Id);
        var treasury = await CreateTreasuryAsync(actor.UserId, branch, "ADS-T9", chart["1101"].Id);
        var repo = new EmployeeAdvanceRepository(_db.Factory);

        var penalty = await repo.CreatePenaltyAsync(new EmployeePenaltyInput
        {
            BranchId = branch, EmployeeId = employeeId, Amount = 50,
            DocDate = DateTime.Today, Notes = "تأخير"
        }, actor.UserId);
        Assert.StartsWith("PEN", penalty.DocNo);
        Assert.Equal(chart["5410"].Id, penalty.DebitAccountId);
        Assert.Equal(chart["4100"].Id, penalty.CreditAccountId);

        var shortage = await repo.CreateShortageSettlementAsync(new TreasuryShortageInput
        {
            BranchId = branch, TreasuryId = treasury, Amount = 30,
            DocDate = DateTime.Today, ShortageAccountId = chart["5100"].Id, Notes = "عجز"
        }, actor.UserId);
        Assert.StartsWith("TSH", shortage.DocNo);
        Assert.Equal(chart["5100"].Id, shortage.DebitAccountId);
        Assert.Equal(chart["1101"].Id, shortage.CreditAccountId);

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        foreach (var entryId in new[] { penalty.JournalEntryId, shortage.JournalEntryId })
        {
            Assert.Equal("posted", await connection.ExecuteScalarAsync<string>(
                "SELECT status FROM journal_entries WHERE id = @id", new { id = entryId }));
            Assert.Equal(2, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*)::int FROM journal_entry_lines WHERE entry_id = @id",
                new { id = entryId }));
        }
    }
}
