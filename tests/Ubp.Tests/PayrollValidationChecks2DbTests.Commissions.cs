using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>تحققات العمولات في 0304: 4 و5 و9 و10.</summary>
public sealed partial class PayrollValidationChecks2DbTests
{
    private async Task<Guid> PayrollItemAsync(string code, string nameAr)
    {
        return await SqlGuidAsync("""
            INSERT INTO payroll_items (id, code, name_ar, name_en, category_code)
            VALUES (@id, @code, @nameAr, @code, 'earning')
            ON CONFLICT (code) DO UPDATE SET name_ar = EXCLUDED.name_ar
            RETURNING id
            """, new { id = Guid.CreateVersion7(), code, nameAr });
    }

    [Fact]
    public async Task Commission_checks_report_reason_category_uncollected_and_cap()
    {
        try
        {
            var seed = await SeedAsync("V2B");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            var categoryId = await SqlGuidAsync("""
                INSERT INTO item_categories (id, code, name_ar, name_en)
                VALUES (@id, 'V2B-CAT', 'تصنيف تجريبي', 'Test category')
                RETURNING id
                """, new { id = Guid.CreateVersion7() });
            var itemA = await PayrollItemAsync("V2B_COMM_A", "عمولة أ");
            var itemB = await PayrollItemAsync("V2B_COMM_B", "عمولة ب");
            // قاعدة تصنيف لبند أ وقاعدة صنف داخل التصنيف لبند ب، وكلاهما
            // مفعّل للموظف: تحقق 5.
            var first = await ExecutionAsync(seed, "V2B-IT1",
                new DateOnly(2026, 3, 10), 1000m, categoryId);
            await SqlAsync("""
                INSERT INTO payroll_commission_category_rules
                    (id, category_id, method, employee_percent, effective_from,
                     payroll_item_id)
                VALUES (@id, @category, 'revenue', 10, '2026-01-01', @itemA)
                """, new
            {
                id = Guid.CreateVersion7(), category = categoryId, itemA
            });
            await SqlAsync("""
                INSERT INTO payroll_commission_item_rules
                    (id, item_id, method, employee_percent, payroll_item_id)
                VALUES (@id, @item, 'revenue', 10, @itemB)
                """, new { id = Guid.CreateVersion7(), item = first.ItemId, itemB });
            await SqlAsync("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount)
                VALUES (@id, @employee, @itemA, true, 0),
                       (@id2, @employee, @itemB, true, 0)
                """, new
            {
                id = Guid.CreateVersion7(), id2 = Guid.CreateVersion7(),
                employee = seed.EmployeeId, itemA, itemB
            });
            // محرك مفعّل ببند عام أ: سطر بلا دفتر = لم تُحسب بعد (تحقق 4).
            await SqlAsync("""
                UPDATE payroll_commission_settings
                SET is_enabled = true, payroll_item_id = @itemA,
                    collection_tolerance = 0 WHERE id = 1
                """, new { itemA });
            // سطر ثانٍ بدفتر معلّق بلا قاعدة: سبب آخر في تحقق 4.
            var second = await ExecutionAsync(seed, "V2B-IT2",
                new DateOnly(2026, 3, 11), 500m);
            await SqlAsync("""
                INSERT INTO payroll_commission_entries
                    (id, execution_line_id, employee_id, item_id, booking_id,
                     branch_id, execution_date, quantity, revenue, amount, status)
                VALUES (@id, @line, @employee, @item, @booking, @branch,
                        '2026-03-11', 1, 500, 0, 'held_unlisted')
                """, new
            {
                id = Guid.CreateVersion7(), line = second.LineId,
                employee = seed.EmployeeId, item = second.ItemId,
                booking = second.BookingId, branch = seed.BranchId
            });
            // سطر ثالث عمولته محسوبة في الدورة على حجز غير محصّل وعدّت
            // حدها: تحققا 9 و10 معاً.
            var third = await ExecutionAsync(seed, "V2B-IT3",
                new DateOnly(2026, 3, 12), 2000m);
            await SqlAsync("""
                INSERT INTO payroll_commission_entries
                    (id, execution_line_id, employee_id, item_id, booking_id,
                     branch_id, execution_date, quantity, revenue, amount,
                     uncapped_amount, max_amount, max_percent_of_revenue,
                     status, payroll_run_id, payroll_item_id)
                VALUES (@id, @line, @employee, @item, @booking, @branch,
                        '2026-03-12', 1, 2000, 120, 150, 120, 6,
                        'included', @run, @itemA)
                """, new
            {
                id = Guid.CreateVersion7(), line = third.LineId,
                employee = seed.EmployeeId, item = third.ItemId,
                booking = third.BookingId, branch = seed.BranchId,
                run = run.Id, itemA
            });

            await EnableAsync(
                PayrollCheckCodes.ExecutedSessionWithoutCommission,
                appliesTo: PayrollCheckAppliesTo.Executors);
            await EnableAsync(PayrollCheckCodes.TwoCommissionItemsSameCategory,
                appliesTo: PayrollCheckAppliesTo.Executors);
            await EnableAsync(PayrollCheckCodes.CommissionOnUncollectedRevenue, 0m,
                appliesTo: PayrollCheckAppliesTo.Executors);
            await EnableAsync(PayrollCheckCodes.CommissionOverCap, 0m,
                appliesTo: PayrollCheckAppliesTo.Executors);
            var findings = await Service().RunPreApprovalChecksAsync(run);

            var noCommission = findings.Where(f =>
                f.CheckCode == PayrollCheckCodes.ExecutedSessionWithoutCommission)
                .ToList();
            Assert.Contains(noCommission, f =>
                f.Message.Contains("لم تُحسب العمولة بعد"));
            Assert.Contains(noCommission, f =>
                f.Message.Contains("لا توجد قاعدة عمولة"));
            var twoItems = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.TwoCommissionItemsSameCategory);
            Assert.Contains("تصنيف تجريبي", twoItems.Message);
            Assert.Contains("عمولة أ", twoItems.Message);
            var uncollected = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.CommissionOnUncollectedRevenue);
            Assert.Contains("120.00", uncollected.Message);
            Assert.Contains("2,000.00", uncollected.Message);
            var overCap = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.CommissionOverCap);
            Assert.Contains("150.00", overCap.Message);
            Assert.Contains("120.00", overCap.Message);
            Assert.Contains("6٪", overCap.Message);
        }
        finally
        {
            await DisableAllAsync();
            await SqlAsync("""
                UPDATE payroll_commission_settings
                SET is_enabled = false, payroll_item_id = NULL WHERE id = 1
                """, new { });
        }
    }

    [Fact]
    public async Task Pulse_paid_metered_sessions_are_not_revenue_commission_notes()
    {
        try
        {
            var seed = await SeedAsync("V2P");
            var run = Run(seed.BranchId, 4);
            await InsertRunAsync(run);
            // بند بلصات مفعّل للموظف بمعادلة وحدات العدّاد، وبند عمولة
            // الإيراد غير مفعّل: جلسة البلصات ليست ملحوظة.
            await SqlAsync("""
                INSERT INTO payroll_formulas (id, code, name_ar, expression)
                VALUES (@id, 'V2P_PULSE_F', 'عمولة بلصات',
                        'METER_UNITS_TOTAL * 0.03')
                ON CONFLICT (code) DO UPDATE
                    SET expression = EXCLUDED.expression, is_active = true
                """, new { id = Guid.CreateVersion7() });
            var pulseItem = await PayrollItemAsync("V2P_PULSE", "عمولة بلصات ليزر");
            await SqlAsync("""
                INSERT INTO payroll_item_policies
                    (id, payroll_item_id, method, formula_code, effective_from)
                VALUES (@id, @pulseItem, 'formula', 'V2P_PULSE_F', '2026-01-01')
                ON CONFLICT (payroll_item_id, effective_from) DO UPDATE
                    SET method = 'formula', formula_code = 'V2P_PULSE_F',
                        is_active = true
                """, new { id = Guid.CreateVersion7(), pulseItem });
            await SqlAsync("""
                INSERT INTO payroll_employee_items
                    (id, employee_id, payroll_item_id, is_active, amount)
                VALUES (@id, @employee, @pulseItem, true, 0)
                """, new
            {
                id = Guid.CreateVersion7(), employee = seed.EmployeeId, pulseItem
            });
            var revenueItem = await PayrollItemAsync("V2P_COMM", "عمولة إيراد");
            await SqlAsync("""
                UPDATE payroll_commission_settings
                SET is_enabled = true, payroll_item_id = @revenueItem,
                    collection_tolerance = 0 WHERE id = 1
                """, new { revenueItem });

            var metered = await ExecutionAsync(seed, "V2P-IT1",
                new DateOnly(2026, 4, 10), 1000m);
            await SqlAsync(
                "UPDATE booking_execution_lines SET meter_units = 500 WHERE id = @id",
                new { id = metered.LineId });

            await EnableAsync(
                PayrollCheckCodes.ExecutedSessionWithoutCommission,
                appliesTo: PayrollCheckAppliesTo.Executors);
            var findings = await Service().RunPreApprovalChecksAsync(run);
            Assert.DoesNotContain(findings, f =>
                f.CheckCode == PayrollCheckCodes.ExecutedSessionWithoutCommission
                && f.EmployeeId == seed.EmployeeId);

            // جلسة بلا وحدات عدّاد لنفس الموظف تبقى ملحوظة عمولة إيراد.
            await ExecutionAsync(seed, "V2P-IT2", new DateOnly(2026, 4, 11), 700m);
            findings = await Service().RunPreApprovalChecksAsync(run);
            var note = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ExecutedSessionWithoutCommission
                && f.EmployeeId == seed.EmployeeId);
            Assert.Contains("نفّذ 1 جلسة", note.Message);
            Assert.Contains("700.00", note.Message);
        }
        finally
        {
            await DisableAllAsync();
            await SqlAsync("""
                UPDATE payroll_commission_settings
                SET is_enabled = false, payroll_item_id = NULL WHERE id = 1
                """, new { });
        }
    }
}
