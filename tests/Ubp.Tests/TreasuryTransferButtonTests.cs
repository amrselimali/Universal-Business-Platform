using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// زر «تحويل بين الخزائن» في مصروفات التشغيل (0363): صلاحية مستقلة
/// وحدها مع عرض الشاشة تحفظ سند تحويل مسودة مرتبطًا بالشفت المفتوح،
/// يظهر سطرين صافي صفر في تقرير الشفت، وحارس النقدية يرفض ما فوق
/// متاح المرسلة، واعتماد مراجعة الشفت يرحّله مرة واحدة بلا تكرار
/// عند إعادة الفتح والاعتماد.
/// </summary>
public sealed class TreasuryTransferButtonTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public TreasuryTransferButtonTests(TestDb db) => _db = db;

    private Task<ActorContext> ActorAsync(Guid branch, string suffix,
        params (string Screen, string Action)[] grants) =>
        ActorAsync(new[] { branch }, branch, suffix, grants);

    private async Task<ActorContext> ActorAsync(Guid[] branches, Guid current,
        string suffix, params (string Screen, string Action)[] grants)
    {
        var userId = await _db.CreateUserAsync("tt-perm-" + suffix, "Test-User!2026",
            branches);
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES (@code, @code) RETURNING id",
            new { code = "TT-PERM-R-" + suffix });
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        foreach (var (screen, action) in grants)
            await connection.ExecuteAsync("""
                INSERT INTO role_permissions
                    (role_id, screen_code, action_code, is_allowed, scope)
                VALUES (@roleId, @screen, @action, true, 1)
                """, new { roleId, screen, action });
        return new ActorContext
        {
            UserId = userId, Username = "tt-perm-" + suffix,
            IsAdmin = false, IsSuperAdmin = false,
            CurrentBranchId = current, AllowedBranchIds = branches,
            AllBranchIds = branches
        };
    }

    [Fact]
    public async Task Transfer_button_draft_posts_with_shift_approval_once()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var branch = await _db.CreateBranchAsync("TT-B-63", "فرع تحويل الخزائن");
        var sourceId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(sourceId, new TreasuryInput
        {
            BranchId = branch, Code = "TT-T-1", NameAr = "خزينة نقدية التحويل",
            TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
            FollowInShift = true
        }, admin.UserId);
        var destId = Guid.CreateVersion7();
        await _db.TreasuryRepo.CreateTreasuryAsync(destId, new TreasuryInput
        {
            BranchId = branch, Code = "TT-T-2", NameAr = "بنك التحويل",
            TreasuryType = TreasuryTypes.Bank, AccountId = chart["1102"].Id,
            FollowInShift = true
        }, admin.UserId);
        await _db.PostBalancedEntryAsync(branch, DateTime.Today, chart["1101"].Id,
            chart["4100"].Id, 1000);
        var shifts = _db.TreasuryService();
        var shift = await shifts.OpenShiftAsync(admin,
            new ShiftInput { NormalShift = true, BranchId = branch });
        // وارد الشفت 1000 بإيصال قبض حتى يكون متاح المرسلة معلومًا للحارس.
        var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
            new PartnerInput { Code = "TT-C-63", NameAr = "عميلة تحويل الخزائن" });
        await using (var methodConnection = await _db.Factory.OpenAsync())
        {
            var methodId = await methodConnection.ExecuteScalarAsync<Guid>("""
                SELECT id FROM treasury_methods
                WHERE treasury_id = @sourceId AND is_active ORDER BY code LIMIT 1
                """, new { sourceId });
            await shifts.CreateVoucherAsync(admin, new VoucherInput
            {
                VoucherType = VoucherTypes.Receipt, BranchId = branch,
                DocDate = DateTime.Today, PartyId = customer.Id,
                PartyName = customer.NameAr, TreasuryId = sourceId,
                Lines = { new VoucherLineInput
                    { TreasuryMethodId = methodId, Amount = 1000, FeeAmount = 0 } }
            });
        }

        TreasuryTransferInput Input(decimal amount) => new()
        {
            BranchId = branch, FromTreasuryId = sourceId, ToTreasuryId = destId,
            Amount = amount, Notes = "تحويل اختبار"
        };

        // الصلاحية المستقلة مع عرض الشاشة فقط، بلا إضافة مصروفات.
        var transferOnly = await ActorAsync(branch, "63T",
            (ScreenCodes.OperatingExpenses, ActionCodes.View),
            (ScreenCodes.OperatingExpenses, ActionCodes.TreasuryTransfer));
        Assert.False(await _db.Permissions().HasAsync(transferOnly,
            ScreenCodes.OperatingExpenses, ActionCodes.Create));
        var voucherId = await shifts.CreateTreasuryTransferAsync(transferOnly, Input(400));

        var draft = await _db.TreasuryRepo.GetVoucherAsync(voucherId);
        Assert.Equal(VoucherStatuses.Draft, draft!.Status);
        Assert.Equal(shift.Id, draft.ShiftId);

        // سطرا التقرير: خارج 400 من المرسلة وداخل −400 للمستلمة.
        var report = await shifts.GetShiftReportAsync(admin, shift.Id);
        var outRow = Assert.Single(report.Expenses,
            r => r.Amount == 400m && r.Description!.Contains("إلى بنك التحويل"));
        var inRow = Assert.Single(report.Expenses,
            r => r.Amount == -400m && r.Description!.Contains("من خزينة نقدية التحويل"));
        Assert.Equal(400m, outRow.Amount);
        Assert.Equal(-400m, inRow.Amount);
        Assert.Contains("بنك التحويل", outRow.Description);
        Assert.Contains("خزينة نقدية التحويل", inRow.Description);

        // فوق متاح المرسلة (بقي 600) يرفضه حارس النقدية.
        var guardError = await Assert.ThrowsAsync<ValidationAppException>(() =>
            shifts.CreateTreasuryTransferAsync(transferOnly, Input(700)));
        Assert.Equal("validation.expense_treasury_balance", guardError.Code);

        // عرض الشاشة وحده: لا حفظ.
        var viewOnly = await ActorAsync(branch, "63V",
            (ScreenCodes.OperatingExpenses, ActionCodes.View));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            shifts.CreateTreasuryTransferAsync(viewOnly, Input(10)));

        // إقفال واعتماد المراجعة يرحّل المسودة مرة واحدة برقم سند وقيد.
        await shifts.CloseShiftAsync(admin, shift.Id);
        await shifts.PostShiftToAccountsAsync(admin, shift.Id);
        await shifts.ReviewShiftAsync(admin, shift.Id);
        var posted = await _db.TreasuryRepo.GetVoucherAsync(voucherId);
        Assert.Equal(VoucherStatuses.Posted, posted!.Status);
        Assert.StartsWith("TRF-", posted.DocNo);
        Assert.NotNull(posted.JournalEntryId);

        // إعادة فتح وإقفال واعتماد بلا قيد ثانٍ.
        await shifts.ReopenShiftAsync(admin, shift.Id, "تصحيح");
        await shifts.CloseShiftAsync(admin, shift.Id);
        await shifts.PostShiftToAccountsAsync(admin, shift.Id);
        await shifts.ReviewShiftAsync(admin, shift.Id);
        await using var connection = await _db.Factory.OpenAsync();
        var journalCount = await connection.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM journal_entries
            WHERE source_type = 'voucher' AND source_id = @voucherId
            """, new { voucherId });
        Assert.Equal(1, journalCount);
    }

    /// <summary>خلية الفرع في سطر التحويل: يوزر مربوط بفرعين وشفتاهما
    /// مفتوحان، فالتحويل يتحمل على الفرع المختار في الخلية وشفته فقط،
    /// وفرع خارج المصرح بها مرفوض.</summary>
    [Fact]
    public async Task Transfer_branch_cell_charges_chosen_branch_and_its_shift_only()
    {
        var admin = await _db.AdminActorAsync();
        var chart = await _db.SeedAccountingAsync();
        var shifts = _db.TreasuryService();

        async Task<(Guid Branch, Guid Source, Guid Dest, Guid Shift)> SetupAsync(
            string code, string name)
        {
            var branch = await _db.CreateBranchAsync(code, name);
            var source = Guid.CreateVersion7();
            await _db.TreasuryRepo.CreateTreasuryAsync(source, new TreasuryInput
            {
                BranchId = branch, Code = code + "-T1", NameAr = "نقدي " + name,
                TreasuryType = TreasuryTypes.Cash, AccountId = chart["1101"].Id,
                FollowInShift = true
            }, admin.UserId);
            var dest = Guid.CreateVersion7();
            await _db.TreasuryRepo.CreateTreasuryAsync(dest, new TreasuryInput
            {
                BranchId = branch, Code = code + "-T2", NameAr = "محفظة " + name,
                TreasuryType = TreasuryTypes.Bank, AccountId = chart["1102"].Id,
                FollowInShift = true
            }, admin.UserId);
            var shift = await shifts.OpenShiftAsync(admin,
                new ShiftInput { NormalShift = true, BranchId = branch });
            var customer = await _db.PartnerRepo.CreateAsync(PartnerKind.Customer,
                new PartnerInput { Code = code + "-C", NameAr = "عميلة " + name });
            await using var connection = await _db.Factory.OpenAsync();
            var methodId = await connection.ExecuteScalarAsync<Guid>("""
                SELECT id FROM treasury_methods
                WHERE treasury_id = @source AND is_active ORDER BY code LIMIT 1
                """, new { source });
            await shifts.CreateVoucherAsync(admin, new VoucherInput
            {
                VoucherType = VoucherTypes.Receipt, BranchId = branch,
                DocDate = DateTime.Today, PartyId = customer.Id,
                PartyName = customer.NameAr, TreasuryId = source,
                Lines = { new VoucherLineInput
                    { TreasuryMethodId = methodId, Amount = 1000, FeeAmount = 0 } }
            });
            return (branch, source, dest, shift.Id);
        }

        var first = await SetupAsync("TT-BR-1", "فرع التحويل الأول");
        var second = await SetupAsync("TT-BR-2", "فرع التحويل الثاني");
        var outside = await _db.CreateBranchAsync("TT-BR-3", "فرع خارج التحويل");

        // جلسته الحالية على الفرع الأول، وخلية الفرع اختارت الثاني.
        var actor = await ActorAsync(new[] { first.Branch, second.Branch },
            first.Branch, "BR",
            (ScreenCodes.OperatingExpenses, ActionCodes.View),
            (ScreenCodes.OperatingExpenses, ActionCodes.TreasuryTransfer));
        var voucherId = await shifts.CreateTreasuryTransferAsync(actor,
            new TreasuryTransferInput
            {
                BranchId = second.Branch, FromTreasuryId = second.Source,
                ToTreasuryId = second.Dest, Amount = 300, Notes = "تحويل فرع مختار"
            });
        var voucher = await _db.TreasuryRepo.GetVoucherAsync(voucherId);
        Assert.Equal(second.Branch, voucher!.BranchId);
        Assert.Equal(second.Shift, voucher.ShiftId);

        var firstReport = await shifts.GetShiftReportAsync(admin, first.Shift);
        Assert.DoesNotContain(firstReport.Expenses,
            r => Math.Abs(r.Amount) == 300m);
        var secondReport = await shifts.GetShiftReportAsync(admin, second.Shift);
        Assert.Contains(secondReport.Expenses, r => r.Amount == 300m);
        Assert.Contains(secondReport.Expenses, r => r.Amount == -300m);

        // فرع خارج المصرح بها لليوزر: مرفوض ولو خزائنته موجودة.
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            shifts.CreateTreasuryTransferAsync(actor, new TreasuryTransferInput
            {
                BranchId = outside, FromTreasuryId = second.Source,
                ToTreasuryId = second.Dest, Amount = 10
            }));
    }
}
