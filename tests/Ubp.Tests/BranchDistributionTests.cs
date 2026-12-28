using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0371 — توزيع على الفروع: سلفة 3,000 من فرع أ توزع 1,000 على حساب
/// فرع ب و1,000 على مرتب موظف فرع ج ويبقى 1,000، الوسيط يتصفّر شركةً،
/// ورفض فوق المتبقي والتكرار والمسودة والمخزني وغير المربوط، وبلا
/// حركة خزينة أو شفت.
/// </summary>
public sealed class BranchDistributionTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public BranchDistributionTests(TestDb db) => _db = db;

    private BranchDistributionService Service() => new(
        new BranchDistributionRepository(_db.Factory), _db.Permissions(),
        new AuditService(_db.AuditRepo));

    private async Task SqlAsync(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<T> ScalarAsync<T>(string sql, object parameters)
    {
        await using var connection = await _db.Factory.OpenAsync();
        return await connection.ExecuteScalarAsync<T>(sql, parameters);
    }

    private async Task<Guid> AccountAsync(string code, string name, string type = "expense")
    {
        var id = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO accounts (id, code, name_ar, path, level, is_group, account_type)
            VALUES (@id, @code, @name, @path, 1, false, @type)
            """, new { id, code, name, path = $"/{code}/", type });
        return id;
    }

    private async Task<Guid> EmployeeAsync(string code, Guid branch, Guid userId)
    {
        var id = Guid.CreateVersion7();
        await _db.EmployeeRepo.CreateAsync(id, new EmployeeInput
        {
            Code = code, NameAr = code, BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, userId);
        return id;
    }

    [Fact]
    public async Task Distribute_advance_to_account_and_payroll_branches()
    {
        var actor = await _db.AdminActorAsync();
        var branchA = await _db.CreateBranchAsync("BDA", "فرع أ توزيع");
        var branchB = await _db.CreateBranchAsync("BDB", "فرع ب توزيع");
        var branchC = await _db.CreateBranchAsync("BDC", "فرع ج توزيع");
        var sourceEmployee = await EmployeeAsync("BD-SRC", branchA, actor.UserId);
        var targetEmployee = await EmployeeAsync("BD-TGT", branchC, actor.UserId);

        var clearing = await AccountAsync("BDCLR", "وسيط بين الفروع", "asset_current");
        var targetAccount = await AccountAsync("BDTGT", "حساب تحميل فرع ب");
        var advancesAccount = await AccountAsync("BDADV", "سلف موظفين توزيع", "asset_current");
        foreach (var (key, account) in new[]
                 {
                     (PostingKeys.InterBranchClearing, clearing),
                     (PostingKeys.EmployeeAdvances, advancesAccount)
                 })
            await SqlAsync("""
                INSERT INTO posting_defaults (setting_key, account_id) VALUES (@key, @account)
                ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id
                """, new { key, account });

        var advanceId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO employee_advances
                (id, branch_id, doc_no, doc_date, employee_id, credit_account_id,
                 charge_account_id, amount, status, created_by, posted_at, posted_by)
            VALUES (@id, @branch, 'ADV-BD-1', '2026-12-01', @employee, @clearing,
                    @charge, 3000, 'posted', @user, now(), @user)
            """, new { id = advanceId, branch = branchA, employee = sourceEmployee,
                clearing, charge = advancesAccount, user = actor.UserId });

        var service = Service();
        var preview = await service.PreviewAsync(actor,
            BranchDistributionSources.Advance, advanceId);
        Assert.Equal(3000m, preview.AvailableAmount);
        Assert.True(preview.ClearingAccountLinked);

        var result = await service.ExecuteAsync(actor, new BranchDistributionInput
        {
            SourceType = BranchDistributionSources.Advance,
            SourceId = advanceId,
            DistributionDate = new DateTime(2026, 12, 28),
            Lines = new List<BranchDistributionLineInput>
            {
                new() { BranchId = branchB, Amount = 1000,
                    ChargeType = BranchDistributionChargeTypes.Account,
                    AccountId = targetAccount },
                new() { BranchId = branchC, Amount = 1000,
                    ChargeType = BranchDistributionChargeTypes.Payroll,
                    EmployeeId = targetEmployee }
            }
        });
        Assert.Equal(2000m, result.TotalAmount);
        Assert.Equal(1000m, result.RemainingAmount);
        Assert.Single(result.CreatedAdvanceIds);
        Assert.Equal(3, result.JournalEntryIds.Count);

        // الوسيط يتصفّر شركةً ويظهر بينيًا: أ +2000، ب -1000، ج -1000.
        Assert.Equal(0m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.debit - l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id
            WHERE l.account_id = @clearing AND je.status = 'posted'
              AND je.source_type = 'branch_distribution'
            """, new { clearing }));
        foreach (var (branch, expected) in new[]
                 { (branchA, 2000m), (branchB, -1000m), (branchC, -1000m) })
            Assert.Equal(expected, await ScalarAsync<decimal>("""
                SELECT COALESCE(SUM(l.debit - l.credit), 0) FROM journal_entry_lines l
                JOIN journal_entries je ON je.id = l.entry_id
                WHERE l.account_id = @clearing AND l.branch_id = @branch
                  AND je.status = 'posted' AND je.source_type = 'branch_distribution'
                """, new { clearing, branch }));

        // متبقي الأصل 1,000 وسلفة الهدف قسط واحد 1,000.
        Assert.Equal(1000m, await ScalarAsync<decimal>("""
            SELECT amount - COALESCE((SELECT SUM(amount)
                FROM employee_advance_settlements WHERE advance_id = @id), 0)
            FROM employee_advances WHERE id = @id
            """, new { id = advanceId }));
        Assert.Equal(1000m, await ScalarAsync<decimal>(
            "SELECT amount FROM employee_advances WHERE id = @id",
            new { id = result.CreatedAdvanceIds[0] }));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM employee_advance_installments WHERE advance_id = @id",
            new { id = result.CreatedAdvanceIds[0] }));
        // بلا سند صرف ولا شفت.
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM vouchers WHERE branch_id IN (@a, @b, @c)",
            new { a = branchA, b = branchB, c = branchC }));

        // فوق المتبقي مرفوض، وتوزيع الباقي ثم التكرار مرفوض.
        var over = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ExecuteAsync(actor, new BranchDistributionInput
            {
                SourceType = BranchDistributionSources.Advance, SourceId = advanceId,
                DistributionDate = new DateTime(2026, 12, 28),
                Lines = new List<BranchDistributionLineInput>
                {
                    new() { BranchId = branchB, Amount = 1001,
                        ChargeType = BranchDistributionChargeTypes.Account,
                        AccountId = targetAccount }
                }
            }));
        Assert.Equal("validation.branch_distribution_over", over.Code);

        await service.ExecuteAsync(actor, new BranchDistributionInput
        {
            SourceType = BranchDistributionSources.Advance, SourceId = advanceId,
            DistributionDate = new DateTime(2026, 12, 28),
            Lines = new List<BranchDistributionLineInput>
            {
                new() { BranchId = branchB, Amount = 1000,
                    ChargeType = BranchDistributionChargeTypes.Account,
                    AccountId = targetAccount }
            }
        });
        var repeat = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ExecuteAsync(actor, new BranchDistributionInput
            {
                SourceType = BranchDistributionSources.Advance, SourceId = advanceId,
                DistributionDate = new DateTime(2026, 12, 28),
                Lines = new List<BranchDistributionLineInput>
                {
                    new() { BranchId = branchB, Amount = 1,
                        ChargeType = BranchDistributionChargeTypes.Account,
                        AccountId = targetAccount }
                }
            }));
        Assert.Equal("validation.branch_distribution_over", repeat.Code);
    }

    [Fact]
    public async Task Reject_draft_stock_and_unlinked_clearing()
    {
        var actor = await _db.AdminActorAsync();
        var branch = await _db.CreateBranchAsync("BDR", "فرع رفض توزيع");
        var employee = await EmployeeAsync("BD-REJ", branch, actor.UserId);
        var account = await AccountAsync("BDREJ", "حساب رفض توزيع");
        var supplierId = Guid.CreateVersion7();
        await SqlAsync("INSERT INTO suppliers (id, code, name_ar) VALUES (@id, 'BD-SUP', 'مورد توزيع')",
            new { id = supplierId });

        // مسودة مصروف.
        var draftId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO operating_expenses
                (id, branch_id, doc_date, supplier_id, total_amount, status, created_by)
            VALUES (@id, @branch, '2026-12-01', @supplier, 500, 'DRAFT', @user)
            """, new { id = draftId, branch, supplier = supplierId, user = actor.UserId });
        await SqlAsync("""
            INSERT INTO operating_expense_lines
                (id, expense_id, line_no, account_id, quantity, unit_price, amount)
            VALUES (@id, @expense, 1, @account, 1, 500, 500)
            """, new { id = Guid.CreateVersion7(), expense = draftId, account });

        var service = Service();
        BranchDistributionInput Input(string type, Guid source) => new()
        {
            SourceType = type, SourceId = source,
            DistributionDate = new DateTime(2026, 12, 28),
            Lines = new List<BranchDistributionLineInput>
            {
                new() { BranchId = branch, Amount = 100,
                    ChargeType = BranchDistributionChargeTypes.Account, AccountId = account }
            }
        };

        var draft = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ExecuteAsync(actor, Input(BranchDistributionSources.Expense, draftId)));
        Assert.Equal("validation.branch_distribution_draft", draft.Code);

        // مصروف مرحّل كله مخزني.
        var unitId = Guid.CreateVersion7();
        await SqlAsync("INSERT INTO units (id, code, name_ar) VALUES (@id, 'BD-U', 'وحدة توزيع')",
            new { id = unitId });
        var warehouseId = await _db.CreateWarehouseAsync("BDWH", "مخزن توزيع", branch);
        var itemId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO items (id, code, name_ar, base_unit_id, item_type)
            VALUES (@id, 'BD-ITEM', 'صنف توزيع', @unit, 'GOODS')
            """, new { id = itemId, unit = unitId });
        var stockId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO operating_expenses
                (id, branch_id, doc_date, supplier_id, total_amount, status, created_by)
            VALUES (@id, @branch, '2026-12-01', @supplier, 500, 'POSTED', @user)
            """, new { id = stockId, branch, supplier = supplierId, user = actor.UserId });
        await SqlAsync("""
            INSERT INTO operating_expense_lines
                (id, expense_id, line_no, account_id, item_id, unit_id, warehouse_id,
                 quantity, unit_price, amount)
            VALUES (@id, @expense, 1, @account, @item, @unit, @warehouse, 1, 500, 500)
            """, new { id = Guid.CreateVersion7(), expense = stockId, account,
                item = itemId, unit = unitId, warehouse = warehouseId });
        var stock = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ExecuteAsync(actor, Input(BranchDistributionSources.Expense, stockId)));
        Assert.Equal("validation.branch_distribution_stock", stock.Code);

        // وسيط غير مربوط.
        await SqlAsync(
            "UPDATE posting_defaults SET account_id = NULL WHERE setting_key = @key",
            new { key = PostingKeys.InterBranchClearing });
        var advanceId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO employee_advances
                (id, branch_id, doc_date, employee_id, credit_account_id,
                 charge_account_id, amount, status, created_by, posted_at, posted_by)
            VALUES (@id, @branch, '2026-12-01', @employee, @account, @account,
                    500, 'posted', @user, now(), @user)
            """, new { id = advanceId, branch, employee, account, user = actor.UserId });
        var preview = await service.PreviewAsync(actor,
            BranchDistributionSources.Advance, advanceId);
        Assert.False(preview.ClearingAccountLinked);
        var unlinked = await Assert.ThrowsAsync<ValidationAppException>(() =>
            service.ExecuteAsync(actor, Input(BranchDistributionSources.Advance, advanceId)));
        Assert.Equal("validation.posting_account_missing", unlinked.Code);
    }

    [Fact]
    public async Task Distribute_posted_expense_proportionally_and_penalty_line()
    {
        var actor = await _db.AdminActorAsync();
        var branchA = await _db.CreateBranchAsync("BDEA", "فرع مصروف أ");
        var branchB = await _db.CreateBranchAsync("BDEB", "فرع مصروف ب");
        var clearing = await AccountAsync("BDECLR", "وسيط مصروف", "asset_current");
        var expense1 = await AccountAsync("BDEX1", "مصروف أول");
        var expense2 = await AccountAsync("BDEX2", "مصروف ثانٍ");
        var target = await AccountAsync("BDETGT", "هدف مصروف");
        await SqlAsync("""
            INSERT INTO posting_defaults (setting_key, account_id) VALUES (@key, @account)
            ON CONFLICT (setting_key) DO UPDATE SET account_id = EXCLUDED.account_id
            """, new { key = PostingKeys.InterBranchClearing, account = clearing });

        var supplierId = Guid.CreateVersion7();
        await SqlAsync("INSERT INTO suppliers (id, code, name_ar) VALUES (@id, 'BDE-SUP', 'مورد')",
            new { id = supplierId });
        var treasuryAccount = await AccountAsync("BDETRY", "خزينة مصروف حساب", "asset_cash");
        var treasuryId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO treasuries (id, branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@id, @branch, 'BDE-T', 'خزينة مصروف', 'cash', @account)
            """, new { id = treasuryId, branch = branchA, account = treasuryAccount });
        var methodId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO treasury_methods (id, treasury_id, code, name_ar, method_type)
            VALUES (@id, @treasury, 'CASH', 'نقدي', 'cash')
            """, new { id = methodId, treasury = treasuryId });

        var expenseId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO operating_expenses
                (id, branch_id, doc_date, supplier_id, treasury_id, treasury_method_id,
                 total_amount, status, created_by, posted_at, posted_by)
            VALUES (@id, @branch, '2026-12-01', @supplier, @treasury, @method,
                    3000, 'POSTED', @user, now(), @user)
            """, new { id = expenseId, branch = branchA, supplier = supplierId,
                treasury = treasuryId, method = methodId, user = actor.UserId });
        foreach (var (account, amount, no) in new[] { (expense1, 2000m, 1), (expense2, 1000m, 2) })
            await SqlAsync("""
                INSERT INTO operating_expense_lines
                    (id, expense_id, line_no, account_id, quantity, unit_price, amount)
                VALUES (@id, @expense, @no, @account, 1, @amount, @amount)
                """, new { id = Guid.CreateVersion7(), expense = expenseId, no, account, amount });

        var service = Service();
        var result = await service.ExecuteAsync(actor, new BranchDistributionInput
        {
            SourceType = BranchDistributionSources.Expense, SourceId = expenseId,
            DistributionDate = new DateTime(2026, 12, 28),
            Lines = new List<BranchDistributionLineInput>
            {
                new() { BranchId = branchB, Amount = 2000,
                    ChargeType = BranchDistributionChargeTypes.Account, AccountId = target }
            }
        });
        Assert.Equal(1000m, result.RemainingAmount);
        // دائن سطور المصروف بنسبها: 2000/1000 من أصل 3000 على موزع 2000.
        Assert.Equal(1333.33m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id
            WHERE l.account_id = @account AND je.source_type = 'branch_distribution'
            """, new { account = expense1 }));
        Assert.Equal(666.67m, await ScalarAsync<decimal>("""
            SELECT COALESCE(SUM(l.credit), 0) FROM journal_entry_lines l
            JOIN journal_entries je ON je.id = l.entry_id
            WHERE l.account_id = @account AND je.source_type = 'branch_distribution'
            """, new { account = expense2 }));

        // جزاء: سطر قيد تحميل مرحّل 500 يوزع 200.
        var journalId = await ScalarAsync<Guid>(
            "SELECT id FROM journals WHERE journal_type = 'general' AND is_active ORDER BY sort_order LIMIT 1",
            new { });
        var entryId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO journal_entries
                (id, journal_id, branch_id, entry_date, reference, description, status,
                 source_type, total_debit, total_credit, created_by, posted_at, posted_by)
            VALUES (@id, @journal, @branch, '2026-12-01', 'PEN-BD', 'جزاء', 'draft',
                    'employee_penalty', 500, 500, @user, NULL, NULL)
            """, new { id = entryId, journal = journalId, branch = branchA, user = actor.UserId });
        var lineId = Guid.CreateVersion7();
        await SqlAsync("""
            INSERT INTO journal_entry_lines
                (id, entry_id, line_no, account_id, description, debit, credit, branch_id, entry_date)
            VALUES (@id, @entry, 1, @account, 'جزاء', 500, 0, @branch, '2026-12-01'),
                   (@id2, @entry, 2, @target, 'جزاء', 0, 500, @branch, '2026-12-01')
            """, new { id = lineId, id2 = Guid.CreateVersion7(), entry = entryId,
                account = expense1, target, branch = branchA });
        await SqlAsync("SELECT fn_gl_post_entry(@entry, @user)",
            new { entry = entryId, user = actor.UserId });
        var penalty = await service.ExecuteAsync(actor, new BranchDistributionInput
        {
            SourceType = BranchDistributionSources.Penalty, SourceId = lineId,
            DistributionDate = new DateTime(2026, 12, 28),
            Lines = new List<BranchDistributionLineInput>
            {
                new() { BranchId = branchB, Amount = 200,
                    ChargeType = BranchDistributionChargeTypes.Account, AccountId = target }
            }
        });
        Assert.Equal(300m, penalty.RemainingAmount);
    }
}
