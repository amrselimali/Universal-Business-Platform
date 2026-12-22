using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0347 — الأولويات الباقية: نفس النتائج والأرقام والشكل تماماً.
/// كل اختبار يقارن المسار الجديد بالمسار القديم نفسه على نفس البيانات.
/// </summary>
public sealed class PerformancePrioritiesTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PerformancePrioritiesTests(TestDb db) => _db = db;

    [Fact]
    public async Task Performance_indexes_exist()
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var expected = new[]
        {
            "ix_vouchers_branch_type_created", "ix_customers_custom_fields_trgm",
            "ix_suppliers_custom_fields_trgm", "ix_customers_code",
            "ix_suppliers_code", "ix_journal_lines_account_branch_date",
            "ix_journal_entries_branch_status_date",
            "ix_operating_expenses_branch_date_created",
            "ix_purchase_returns_branch_date_created",
            "ix_operating_expense_payments_expense_status",
            "ix_purchase_return_lines_return"
        };
        var found = (await connection.QueryAsync<string>(
            "SELECT indexname FROM pg_indexes WHERE indexname = ANY(@expected)",
            new { expected })).ToHashSet();
        Assert.Equal(expected.ToHashSet(), found);
    }

    [Fact]
    public async Task Customer_search_matches_old_condition_for_every_corpus_term()
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var marker = "PP" + Guid.NewGuid().ToString("N")[..8];
        await connection.ExecuteAsync("""
            INSERT INTO customers (code, name_ar, phone, custom_fields) VALUES
            (@m || '1', 'أحمد محمود', '01001234567',
             jsonb_build_object('paper_code', 'ورقي-777', 'note', 'قيمة "مقتبسة"')),
            (@m || '2', 'سارة علي', '01009876543',
             jsonb_build_object('paper_code', 'A_B%C', 'num', 12345, 'flag', true)),
            (@m || '3', 'منى حسن', NULL,
             jsonb_build_object('paper_code', 'مسار\\عكسي', 'empty', ''))
            """, new { m = marker });

        string[] corpus =
        [
            marker, "أحمد", "احمد", "ورقي-777", "777", "A_B", "A%B", "%", "_",
            "12345", "true", "\"مقتبسة\"", "مسار\\عكسي", "\\", "paper_code",
            "0100123", "سارة", "غير موجود إطلاقاً", "ا", "أح"
        ];
        foreach (var term in corpus)
        {
            var expected = (await connection.QueryAsync<Guid>("""
                SELECT p.id FROM customers p
                WHERE p.is_active
                  AND (p.search_text LIKE '%' || normalize_search(@term) || '%'
                       OR EXISTS (SELECT 1 FROM jsonb_each_text(p.custom_fields) cf
                                  WHERE cf.value ILIKE '%' || @term || '%'))
                """, new { term })).ToHashSet();
            var actual = await _db.PartnerRepo.ListAsync(PartnerKind.Customer,
                new PageRequest { Search = term, PageSize = 25 }, null, null);
            Assert.Equal(expected.Count, actual.Total);
            Assert.True(actual.Items.All(p => expected.Contains(p.Id)),
                $"term={term}");
        }
    }

    [Fact]
    public async Task Expenses_page_matches_old_merge_and_filters()
    {
        var branch = await _db.CreateBranchAsync(
            "PP-E" + Guid.NewGuid().ToString("N")[..6], "فرع مصروفات الأداء");
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var supplier = await connection.QuerySingleAsync<Guid>("""
            INSERT INTO suppliers (code, name_ar) VALUES (@code, 'مورد الأداء')
            RETURNING id
            """, new { code = "PP-S" + Guid.NewGuid().ToString("N")[..6] });
        var account = await connection.QuerySingleAsync<Guid>("""
            INSERT INTO accounts (code, name_ar, path, account_type)
            VALUES (@code, 'حساب الأداء', '/' || @code || '/', 'expense') RETURNING id
            """, new { code = "PP" + Guid.NewGuid().ToString("N")[..8] });
        for (var i = 0; i < 60; i++)
        {
            var expense = await connection.QuerySingleAsync<Guid>("""
                INSERT INTO operating_expenses
                    (branch_id, doc_no, doc_date, supplier_id, notes,
                     total_amount, status, created_at)
                VALUES (@branch, @docNo, date '2026-12-01' + @i, @supplier,
                        @notes, 100 + @i, @status,
                        timestamptz '2026-12-01 10:00+02' + (@i || ' minutes')::interval)
                RETURNING id
                """, new
            {
                branch, supplier, i, docNo = "PP-" + i,
                notes = i % 3 == 0 ? "ملاحظة خاصة " + i : "عادية",
                status = i % 2 == 0 ? "POSTED" : "DRAFT"
            });
            await connection.ExecuteAsync("""
                INSERT INTO operating_expense_lines
                    (expense_id, line_no, account_id, description, quantity,
                     unit_price, amount)
                VALUES (@expense, 1, @account, @description, 1, 100, 100)
                """, new
            {
                expense, account,
                description = i % 4 == 0 ? "بيان مميز " + i : "بيان"
            });
        }

        var oldExpenses = await _db.OperatingExpensesRepo.ListAsync(
            branch, [branch], null, null, null, null, 200);
        var oldRows = oldExpenses
            .OrderByDescending(e => e.DocDate).ThenByDescending(e => e.CreatedAt)
            .ToList();
        foreach (var (type, dueMin, dueMax, search) in new (string?, decimal?,
                     decimal?, string?)[]
                 {
                     (null, null, null, null), ("expense", null, null, null),
                     (null, 120m, 140m, null), (null, null, null, "خاصة"),
                     (null, null, null, "مميز"), (null, null, null, "بيان — ملاحظة"),
                     ("purchase_return", null, null, null),
                     ("cash_handover", null, null, null)
                 })
        {
            var expected = oldRows.Where(e =>
                    (type is null || type == "expense")
                    && (dueMin is null || Math.Max(0, e.TotalAmount - e.PaidAmount) >= dueMin)
                    && (dueMax is null || Math.Max(0, e.TotalAmount - e.PaidAmount) <= dueMax)
                    && (search is null
                        || ((e.Description ?? "") + " — " + (e.Notes ?? ""))
                            .Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var page1 = await _db.OperatingExpensesRepo.ListPageAsync(
                [branch], null, null, type, dueMin, dueMax, search, 1, 25);
            var page2 = await _db.OperatingExpensesRepo.ListPageAsync(
                [branch], null, null, type, dueMin, dueMax, search, 2, 25);
            Assert.Equal(expected.Count, page1.Total);
            Assert.Equal(expected.Take(25).Select(e => e.Id),
                page1.Items.Select(r => r.Expense!.Id));
            Assert.Equal(expected.Skip(25).Take(25).Select(e => e.Id),
                page2.Items.Select(r => r.Expense!.Id));
        }
    }

    [Fact]
    public async Task Receipts_page_matches_old_capped_list()
    {
        var branch = await _db.CreateBranchAsync(
            "PP-R" + Guid.NewGuid().ToString("N")[..6], "فرع إيصالات الأداء");
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var customer = await connection.QuerySingleAsync<Guid>("""
            INSERT INTO customers (code, name_ar) VALUES (@code, 'عميل الإيصالات')
            RETURNING id
            """, new { code = "PP-C" + Guid.NewGuid().ToString("N")[..6] });
        var account = await connection.QuerySingleAsync<Guid>("""
            INSERT INTO accounts (code, name_ar, path, account_type)
            VALUES (@code, 'حساب الأداء', '/' || @code || '/', 'expense') RETURNING id
            """, new { code = "PP" + Guid.NewGuid().ToString("N")[..8] });
        var treasury = await connection.QuerySingleAsync<Guid>("""
            INSERT INTO treasuries (branch_id, code, name_ar, treasury_type, account_id)
            VALUES (@branch, @code, 'خزينة الإيصالات', 'cash', @account)
            RETURNING id
            """, new
        {
            branch, account, code = "PP-T" + Guid.NewGuid().ToString("N")[..6]
        });
        for (var i = 0; i < 60; i++)
            await connection.ExecuteAsync("""
                INSERT INTO vouchers
                    (branch_id, doc_no, doc_date, status, voucher_type, party_type,
                     party_id, party_name, treasury_id, total_amount, receipt_type)
                VALUES (@branch, @docNo, date '2026-12-01' + (@i % 20), 'posted',
                        'receipt', 'C', @customer, 'عميل الإيصالات', @treasury,
                        50 + @i, 'ADVANCE')
                """, new { branch, customer, treasury, i, docNo = "PPR-" + i });

        var old = await _db.PosRepo.ListReceiptsAsync(branch, null, null, 500, null);
        var page1 = await _db.PosRepo.ListReceiptsPageAsync(
            branch, null, null, null, 1, 25);
        var page2 = await _db.PosRepo.ListReceiptsPageAsync(
            branch, null, null, null, 2, 25);
        Assert.Equal(old.Count, page1.Total);
        Assert.Equal(old.Take(25).Select(r => r.Id), page1.Items.Select(r => r.Id));
        Assert.Equal(old.Skip(25).Take(25).Select(r => r.Id),
            page2.Items.Select(r => r.Id));
        Assert.Equal(old.Take(25).Select(r => r.Description),
            page1.Items.Select(r => r.Description));
    }

    [Fact]
    public async Task Shifts_list_details_match_single_shift_materialize()
    {
        var list = await _db.TreasuryRepo.ListShiftsAsync(null, null, null, 50);
        foreach (var shift in list.Take(10))
        {
            var single = await _db.TreasuryRepo.GetShiftAsync(shift.Id);
            Assert.NotNull(single);
            Assert.Equal(single!.Denominations.Select(d => (d.Denomination, d.Count)),
                shift.Denominations.Select(d => (d.Denomination, d.Count)));
            Assert.Equal(single.TreasuryBalances.Select(t => (t.TreasuryId, t.Balance)),
                shift.TreasuryBalances.Select(t => (t.TreasuryId, t.Balance)));
            Assert.Equal(single.MeterBalances.Select(m => (m.AssetId, m.Value)),
                shift.MeterBalances.Select(m => (m.AssetId, m.Value)));
            Assert.Equal(single.ReceiptsTotal, shift.ReceiptsTotal);
        }
    }

    [Fact]
    public async Task Ledger_balance_formula_matches_full_history_sum()
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var mismatches = await connection.QuerySingleAsync<int>("""
            SELECT count(*)::int FROM (
                SELECT t.id,
                    COALESCE((SELECT SUM(l.debit - l.credit)
                              FROM journal_entry_lines l
                              JOIN journal_entries e ON e.id = l.entry_id
                              WHERE e.status = 'posted'
                                AND l.account_id = t.account_id
                                AND e.branch_id = b.id
                                AND e.entry_date <= CURRENT_DATE), 0) AS old_value,
                    COALESCE((SELECT SUM(g.debit - g.credit) FROM gl_balances g
                              WHERE g.account_id = t.account_id
                                AND g.branch_id = b.id
                                AND g.period_month
                                    < date_trunc('month', CURRENT_DATE)::date), 0)
                    + COALESCE((SELECT SUM(l.debit - l.credit)
                                FROM journal_entry_lines l
                                JOIN journal_entries e ON e.id = l.entry_id
                                WHERE e.status = 'posted'
                                  AND l.account_id = t.account_id
                                  AND e.branch_id = b.id
                                  AND e.entry_date
                                      >= date_trunc('month', CURRENT_DATE)::date
                                  AND e.entry_date <= CURRENT_DATE), 0) AS new_value
                FROM treasuries t CROSS JOIN branches b
            ) x WHERE old_value <> new_value
            """);
        Assert.Equal(0, mismatches);
    }
}
