using System.Text.Json;
using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من AssetMeterStatementTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class AssetMeterStatementTests
{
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
    /// ويُرفض بعده. كذلك تُعرض قائمة الخاضعين لإدارة الوقت.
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

        // قائمة فرق العدّاد: الخاضعون لإدارة الوقت فقط، بلا شرط حضور/وردية.
        await new PayrollFoundationRepository(_db.Factory).SaveProfileAsync(employeeId,
            new PayrollEmployeeProfileInput { TimeManagementEnabled = true });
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
        // 12.2: التحميل على موظف يرحَّل على الافتراضي employee_penalties (1150)
        // لا على حساب علاجه المربوط به.
        Assert.Equal(chart["1150"].Id,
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
        await _db.TreasuryService().SetMeterReadingAsync(actor, asset.Id, 10m);
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = branch });
        await _db.TreasuryService().SetMeterReadingAsync(actor, asset.Id, 0m);

        var results = await _db.Assets().SaveShiftAllocationsAsync(actor,
            new ShiftMeterAllocationInput
            {
                ShiftId = shift.Id, AssetId = asset.Id, UnitPrice = 2m,
                AdjustedAt = DateTime.Today, Difference = -10,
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
        Assert.Equal(-10m, row.PhysicalVariance);
        Assert.Equal(0m, row.Variance);   // البلصات المسوّاة دخلت حسبة عمود الفرق
        Assert.Equal(2m, row.MeterUnitPrice);

        // لقطة مجمدة قديمة: قيمة الفرق المحفوظة لا يعاد حسابها بالمعادلة الجديدة.
        var frozen = JsonSerializer.Deserialize<ShiftMeterMovementRow>(
            "{\"Closing\":293825,\"Actual\":293706,\"AdjustmentUnits\":119,\"Variance\":-119}");
        Assert.Equal(-119m, frozen!.Variance);
    }
}
