using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// مركز الترحيل والمطابقات — تفاصيل الفروق لكل المطابقات + فلترة الفترة (0229):
/// «الحسابات المرتبطة بالمستندات» تقارن قيود المستندات بالأستاذ خلال الفترة (الفرق = القيود
/// اليدوية)، ومطابقات العملاء/الموردين أرصدة «كما في» نهاية الفترة مع تفصيل المصادر.
/// </summary>
public sealed class PostingCenterReconciliationTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;

    public PostingCenterReconciliationTests(TestDb db) => _db = db;

    private sealed record Fixture(Guid Branch, Dictionary<string, Account> Chart, Guid CustomerId);

    private async Task<Fixture> SetupAsync(string suffix)
    {
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("PCC-B-" + suffix, "فرع مركز المطابقات " + suffix);
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer, new PartnerInput
        { Code = "PCC-C-" + suffix, NameAr = "عميل مركز المطابقات " + suffix });
        return new Fixture(branch, chart, customer.Id);
    }

    /// <summary>الحساب: الفرق = القيود اليدوية داخل الفترة، والتفاصيل تسردها وتُغلق الفرق.</summary>
    [Fact]
    public async Task Account_difference_is_the_manual_entries_of_the_period()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("1");
        var today = DateTime.Today;

        await _db.PostBalancedEntryAsync(f.Branch, today, f.Chart["1101"].Id,
            f.Chart["4100"].Id, 100);

        var rows = await _db.SalesFinance().DocumentAccountsAsync(actor, f.Branch,
            today.AddDays(-7), today);
        var row = Assert.Single(rows.Where(r => r.AccountId == f.Chart["1101"].Id));
        Assert.Equal(0m, row.DocumentsNet);
        Assert.Equal(100m, row.GlNet);
        Assert.Equal(-100m, row.Difference);

        var detail = await _db.SalesFinance().DocumentAccountDetailAsync(actor,
            f.Chart["1101"].Id, f.Branch, today.AddDays(-7), today);
        Assert.Equal(-100m, detail.Difference);
        Assert.Equal(0m, detail.Unexplained);
        Assert.Contains(detail.Components, c => c.Key == "manual_entries" && c.Amount == -100m);
        Assert.Contains(detail.Items, i => i.Kind == "manual_entry" && i.Amount == -100m);

        // خارج الفترة: لا نشاط للحساب ولا صف.
        var outside = await _db.SalesFinance().DocumentAccountsAsync(actor, f.Branch,
            today.AddDays(-30), today.AddDays(-10));
        Assert.DoesNotContain(outside, r => r.AccountId == f.Chart["1101"].Id);
    }

    /// <summary>العملاء: المطابقة «كما في» نهاية الفترة، والقيود اليدوية على حساب العميل تفسّر الفرق.</summary>
    [Fact]
    public async Task Customers_check_is_as_of_period_end_and_explains_manual_entries()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("2");
        var today = DateTime.Today;

        var entry = await _db.JournalEntryService().CreateAsync(actor, new JournalEntryInput
        {
            JournalId = await _db.JournalIdByCodeAsync("GEN"), BranchId = f.Branch,
            EntryDate = today, Description = "قيد يدوي على عميل",
            Lines =
            {
                new JournalEntryLineInput
                { AccountId = f.Chart["1110"].Id, Debit = 200, CustomerId = f.CustomerId },
                new JournalEntryLineInput { AccountId = f.Chart["4100"].Id, Credit = 200 }
            }
        });
        await _db.JournalEntryService().PostAsync(actor, entry.Header.Id);

        var checks = await _db.SalesFinance().ReconcileAsync(actor, f.Branch,
            today.AddDays(-7), today);
        var customers = Assert.Single(checks.Where(c => c.Key == "customers"));
        Assert.Equal(0m, customers.DocumentValue);
        Assert.Equal(200m, customers.GlValue);

        var detail = await _db.SalesFinance().CheckReconciliationDetailAsync(actor, "customers",
            f.Branch, today.AddDays(-7), today);
        Assert.Equal(-200m, detail.Difference);
        Assert.Equal(0m, detail.Unexplained);
        Assert.Contains(detail.Components, c => c.Key == "source_manual" && c.Amount == -200m);
        Assert.Contains(detail.Items, i => i.Kind == "source_manual" && i.Amount == -200m);

        // قبل تاريخ القيد: لا فرق (فلترة الفترة تعمل على جانب الأستاذ).
        var before = await _db.SalesFinance().ReconcileAsync(actor, f.Branch,
            today.AddDays(-30), today.AddDays(-1));
        Assert.Equal(0m, Assert.Single(before.Where(c => c.Key == "customers")).Difference);
    }

    /// <summary>يمكن اعتماد الفرق (بسبب) وإلغاء الاعتماد — والاعتماد يُستبدل لنفس البُعد/الفترة.</summary>
    [Fact]
    public async Task Difference_can_be_acknowledged_updated_and_cleared()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("3");
        var today = DateTime.Today;
        var accountKey = f.Chart["1101"].Id.ToString();

        var input = new DifferenceAckInput
        {
            ScopeKind = "account", ScopeKey = accountKey, BranchId = f.Branch,
            PeriodFrom = new DateTime(today.Year, today.Month, 1), PeriodTo = today,
            Difference = -100m, Note = "فرق مبرَّر: إعادة تصنيف"
        };
        await _db.SalesFinance().AcknowledgeDifferenceAsync(actor, input);

        var acks = await _db.SalesFinance().ListDifferenceAcknowledgementsAsync(actor, f.Branch);
        var ack = Assert.Single(acks.Where(a => a.ScopeKind == "account" && a.ScopeKey == accountKey));
        Assert.Equal(-100m, ack.Difference);
        Assert.Equal("فرق مبرَّر: إعادة تصنيف", ack.Note);
        Assert.False(string.IsNullOrWhiteSpace(ack.AcknowledgedByName));

        // إعادة الاعتماد **بفترة مختلفة** تُحدّث نفس الصف (الاعتماد لم يعد مرتبطًا بالفترة)
        // ولا تُكرّره — فلا يعود الفرق عند تغيير فلتر الفترة.
        input.Difference = -150m;
        input.PeriodFrom = input.PeriodFrom!.Value.AddMonths(-1);
        input.PeriodTo = input.PeriodTo!.Value.AddMonths(-1);
        await _db.SalesFinance().AcknowledgeDifferenceAsync(actor, input);
        var updated = (await _db.SalesFinance().ListDifferenceAcknowledgementsAsync(actor, f.Branch))
            .Where(a => a.ScopeKind == "account" && a.ScopeKey == accountKey).ToList();
        Assert.Single(updated);
        Assert.Equal(-150m, updated[0].Difference);

        Assert.True(await _db.SalesFinance().ClearDifferenceAcknowledgementAsync(actor, "account",
            accountKey, f.Branch, input.PeriodFrom, input.PeriodTo));
        Assert.Empty((await _db.SalesFinance().ListDifferenceAcknowledgementsAsync(actor, f.Branch))
            .Where(a => a.ScopeKind == "account" && a.ScopeKey == accountKey));
    }

    /// <summary>
    /// الخدمات المنفَّذة تُعتبر **مستند إيراد** في مطابقة العملاء (قُيِّد إيرادها عند التنفيذ)،
    /// فلا تُنشئ فرقًا ولا تحتاج فاتورة بيع مكررة (تفادي مضاعفة الإيراد) — 0229.
    /// </summary>
    [Fact]
    public async Task Executed_services_count_as_revenue_documents_and_create_no_difference()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("4");
        var today = DateTime.Today;

        // قيد تنفيذ خدمة: مدين دفعات العميل 300 / دائن إيراد 300 (بلا فاتورة) — يُنشأ كمسودة
        // بمصدر execution ثم يُرحّل (قاعدة البيانات تمنع الإدراج المباشر للقيود المرحّلة).
        var entryInput = new JournalEntryInput
        {
            JournalId = await _db.JournalIdByCodeAsync("GEN"), BranchId = f.Branch,
            EntryDate = today, Description = "تنفيذ خدمة",
            Lines =
            {
                new JournalEntryLineInput
                { AccountId = f.Chart["1110"].Id, Debit = 300, CustomerId = f.CustomerId },
                new JournalEntryLineInput { AccountId = f.Chart["4100"].Id, Credit = 300 }
            }
        };
        var entryId = Guid.CreateVersion7();
        await _db.JournalEntryRepo.CreateDraftAsync(entryId, entryInput, actor.UserId,
            "execution", Guid.CreateVersion7());
        await _db.JournalEntryService().PostAsync(actor, entryId);

        var customers = (await _db.SalesFinance().ReconcileAsync(actor, f.Branch,
            today.AddDays(-7), today)).Single(c => c.Key == "customers");
        Assert.Equal(0m, customers.Difference);

        var detail = await _db.SalesFinance().CheckReconciliationDetailAsync(actor, "customers",
            f.Branch, today.AddDays(-7), today);
        Assert.Equal(0m, detail.Difference);
        Assert.Equal(0m, detail.Unexplained);
        Assert.DoesNotContain(detail.Components, c => c.Key == "source_execution");
        Assert.DoesNotContain(detail.Components, c => c.Key == "gap_execution");
    }

    /// <summary>
    /// متابعة عدادات الأجهزة: أول المدة (آخر قراءة قبل الفترة) + الحركات المسجَّلة مقابل آخر
    /// قراءة فعلية حتى نهاية الفترة، والفرق يُفكَّك بالأيام — 0229.
    /// </summary>
    [Fact]
    public async Task Asset_meter_monitor_shows_opening_actual_and_daily_variance()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5");
        var today = DateTime.Today;
        var assetId = Guid.CreateVersion7();
        var categoryId = Guid.CreateVersion7();

        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
            INSERT INTO asset_categories (id, code, name_ar, depreciation_method, is_metered)
            VALUES (@categoryId, 'PCM-CAT-5', 'تصنيف عداد', 'UNITS', true)
            """, new { categoryId });
        await connection.ExecuteAsync("""
            INSERT INTO fixed_assets (id, code, name_ar, category_id, branch_id, purchase_date,
                cost, is_metered, meter_type, current_meter_value, status)
            VALUES (@assetId, 'PCM-A-5', 'جهاز عداد', @categoryId, @branch,
                    @purchase, 1000, true, 'PAGES', 150, 'ACTIVE')
            """, new { assetId, categoryId, branch = f.Branch, purchase = today.AddMonths(-6) });
        // قراءة افتتاحية قبل الفترة (100) وقراءة فعلية داخل الفترة (150).
        await connection.ExecuteAsync("""
            INSERT INTO asset_meter_readings (id, asset_id, reading_at, value, delta, source,
                created_at)
            VALUES (@id1, @assetId, @at1, 100, 0, 'MANUAL', @at1),
                   (@id2, @assetId, @at2, 150, 50, 'MANUAL', @at2)
            """, new
        {
            id1 = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(), assetId,
            at1 = DateTime.UtcNow.AddDays(-10), at2 = DateTime.UtcNow.AddDays(-2)
        });

        var rows = await _db.TreasuryService().ListAssetMetersAsync(actor, f.Branch,
            today.AddDays(-6), today);
        var row = Assert.Single(rows.Where(r => r.AssetId == assetId));
        // بداية المدة = آخر قراءة قبل الفترة (100)، والمستهلك = حركة القراءة (delta 50)،
        // المتوقع (الرصيد) = 150، والقراءة الفعلية 150 ⇒ لا فرق.
        Assert.Equal(100m, row.Opening);
        Assert.Equal(50m, row.Consumed);
        Assert.Equal(0m, row.Adjustments);
        Assert.Equal(50m, row.Movement);
        Assert.Equal(150m, row.Expected);
        Assert.Equal(150m, row.Actual);
        Assert.Equal(0m, row.Difference);

        var detail = await _db.TreasuryService().GetAssetMeterDetailAsync(actor, assetId, f.Branch,
            today.AddDays(-6), today);
        var day = detail.Days.Single(d => d.Date == today.AddDays(-2));
        Assert.Equal(100m, day.Opening);
        Assert.Equal(50m, day.Consumed);
        Assert.Equal(150m, day.Expected);
        Assert.Equal(150m, day.Actual);
        Assert.Equal(0m, day.Difference);
        Assert.Equal(1, day.Readings);
    }
}
