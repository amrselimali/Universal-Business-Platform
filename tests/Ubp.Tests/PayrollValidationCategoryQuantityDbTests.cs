using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحقق 0307: تنبيه لو الكمية المنفذة لتصنيف أصناف محدد أكبر من
/// رقم محدد — التصنيف والرقم من القاعدة كما تُضبط من الشاشة،
/// والتصنيفات الفرعية داخلة، والمسودة وتصنيف آخر خارجان،
/// والمساواة للرقم لا تنبيه، والتفعيل بلا ضبط مرفوض.
/// </summary>
public sealed partial class PayrollValidationChecks2DbTests
{
    [Fact]
    public async Task Executed_quantity_category_over_limit_warns()
    {
        try
        {
            var seed = await SeedAsync("V7A");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            var categoryId = await SqlGuidAsync("""
                INSERT INTO item_categories (id, code, name_ar, name_en)
                VALUES (@id, 'V7A-CAT', 'تصنيف مضبوط', 'Set category')
                RETURNING id
                """, new { id = Guid.CreateVersion7() });
            var childId = await SqlGuidAsync("""
                INSERT INTO item_categories (id, code, name_ar, name_en, parent_id)
                VALUES (@id, 'V7A-SUB', 'تصنيف فرعي', 'Subcategory', @parent)
                RETURNING id
                """, new { id = Guid.CreateVersion7(), parent = categoryId });
            var otherId = await SqlGuidAsync("""
                INSERT INTO item_categories (id, code, name_ar, name_en)
                VALUES (@id, 'V7A-OTHER', 'تصنيف آخر', 'Other category')
                RETURNING id
                """, new { id = Guid.CreateVersion7() });

            // مرحّل داخل التصنيف الفرعي 7 + داخل التصنيف نفسه 5 = 12.
            var sub = await ExecutionAsync(seed, "V7A-SUB-ITEM",
                new DateOnly(2026, 3, 5), 100, childId);
            var own = await ExecutionAsync(seed, "V7A-OWN-ITEM",
                new DateOnly(2026, 3, 6), 100, categoryId);
            await SqlAsync("""
                UPDATE booking_execution_lines SET quantity = 7 WHERE id = @sub;
                UPDATE booking_execution_lines SET quantity = 5 WHERE id = @own
                """, new { sub = sub.LineId, own = own.LineId });
            // تصنيف آخر 100 ومسودة داخل التصنيف 100: لا يدخلان.
            var other = await ExecutionAsync(seed, "V7A-OTHER-ITEM",
                new DateOnly(2026, 3, 7), 100, otherId);
            var draft = await ExecutionAsync(seed, "V7A-DRAFT-ITEM",
                new DateOnly(2026, 3, 8), 100, categoryId);
            await SqlAsync("""
                UPDATE booking_execution_lines SET quantity = 100
                WHERE id IN (@other, @draft);
                UPDATE booking_executions SET status = 'draft'
                WHERE id = (SELECT execution_id FROM booking_execution_lines
                            WHERE id = @draft)
                """, new { other = other.LineId, draft = draft.LineId });

            var actor = await _db.AdminActorAsync();
            var rule = (await Repo().ListRulesAsync()).Single(r =>
                r.CheckCode
                    == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit);
            Assert.False(rule.IsEnabled);

            // تفعيل بلا تصنيف أو رقم مرفوض، لا صمت.
            rule.IsEnabled = true;
            await Assert.ThrowsAsync<ValidationAppException>(
                () => Service().SaveRuleAsync(rule, actor));

            // الرقم 12 والكمية 12: مساواة لا تنبيه.
            rule.ItemCategoryId = categoryId;
            rule.ThresholdValue = 12m;
            rule.AppliesTo = PayrollCheckAppliesTo.AllActive;
            await Service().SaveRuleAsync(rule, actor);
            var atLimit = await Service().RunPreApprovalChecksAsync(run);
            Assert.DoesNotContain(atLimit, f =>
                f.CheckCode
                    == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit);

            // الرقم 10 والكمية 12: تنبيه واحد بالاسم والتصنيف والرقمين.
            rule.ThresholdValue = 10m;
            await Service().SaveRuleAsync(rule, actor);
            var findings = await Service().RunPreApprovalChecksAsync(run);
            var finding = Assert.Single(findings, f =>
                f.CheckCode
                    == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit);
            Assert.Equal(seed.EmployeeId, finding.EmployeeId);
            Assert.Contains("تصنيف مضبوط", finding.Message);
            Assert.Contains("12", finding.Message);
            Assert.Contains("10", finding.Message);
            Assert.Contains("Set category", finding.MessageEn);
            Assert.Contains("above the set number", finding.MessageEn);
        }
        finally { await DisableAllAsync(); }
    }
}
