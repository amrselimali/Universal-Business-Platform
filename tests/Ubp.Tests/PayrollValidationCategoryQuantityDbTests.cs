using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// تحقق 0307/0308: تنبيه لو كمية التنفيذ الواحد في تصنيف أصناف
/// مختار أكبر من رقم محدد — لا مجموع تنفيذات الموظف في الفترة.
/// التصنيفات (واحد أو أكثر) والرقم من القاعدة كما تُضبط من
/// الشاشة، والفرعيات داخلة، والمسودة وغير المختار خارجان،
/// والمساواة للرقم لا تنبيه، والتفعيل بلا ضبط مرفوض، والإعداد
/// القديم بتصنيف واحد يبقى يعمل.
/// </summary>
public sealed partial class PayrollValidationChecks2DbTests
{
    private async Task<PayrollCheckRule> QuantityRuleAsync() =>
        (await Repo().ListRulesAsync()).Single(r => r.CheckCode
            == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit);

    private async Task<List<PayrollCheckFinding>> QuantityFindingsAsync(
        PayrollRun run) =>
        (await Service().RunPreApprovalChecksAsync(run)).Where(f =>
            f.CheckCode
                == PayrollCheckCodes.ExecutedQuantityCategoryOverLimit)
            .ToList();

    private async Task<Guid> CategoryAsync(string code, string ar, string en,
        Guid? parent = null) => await SqlGuidAsync("""
        INSERT INTO item_categories (id, code, name_ar, name_en, parent_id)
        VALUES (@id, @code, @ar, @en, @parent) RETURNING id
        """, new { id = Guid.CreateVersion7(), code, ar, en, parent });

    [Fact]
    public async Task Single_execution_quantity_over_limit_warns_not_total()
    {
        try
        {
            var seed = await SeedAsync("V7A");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            var categoryId = await CategoryAsync("V7A-CAT", "تصنيف مضبوط",
                "Set category");
            var childId = await CategoryAsync("V7A-SUB", "تصنيف فرعي",
                "Subcategory", categoryId);
            var otherId = await CategoryAsync("V7A-OTHER", "تصنيف آخر",
                "Other category");

            // تنفيذان صغيران: فرعي 7 + نفسه 5 = مجموع 12.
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
            var rule = await QuantityRuleAsync();
            Assert.False(rule.IsEnabled);

            // تفعيل بلا تصنيف أو رقم مرفوض، لا صمت.
            rule.IsEnabled = true;
            rule.ItemCategoryIds = new List<Guid>();
            rule.ItemCategoryId = null;
            rule.ThresholdValue = null;
            await Assert.ThrowsAsync<ValidationAppException>(
                () => Service().SaveRuleAsync(rule, actor));

            // الرقم 10: المجموع 12 يتجاوزه لكن كل تنفيذ وحده أصغر،
            // فلا تنبيه — الفحص على التنفيذ الواحد لا مجموع الشهر.
            rule.ItemCategoryId = categoryId;
            rule.ThresholdValue = 10m;
            rule.AppliesTo = PayrollCheckAppliesTo.AllActive;
            await Service().SaveRuleAsync(rule, actor);
            Assert.Empty(await QuantityFindingsAsync(run));

            // الرقم 7: أكبر تنفيذ يساويه، مساواة لا تنبيه.
            rule.ThresholdValue = 7m;
            await Service().SaveRuleAsync(rule, actor);
            Assert.Empty(await QuantityFindingsAsync(run));

            // الرقم 6: تنفيذ الفرعي وحده 7 أكبر، تنبيه واحد باسمه
            // وكمية التنفيذ الواحد والرقم وتاريخه ومستنده.
            rule.ThresholdValue = 6m;
            await Service().SaveRuleAsync(rule, actor);
            var finding = Assert.Single(await QuantityFindingsAsync(run));
            Assert.Equal(seed.EmployeeId, finding.EmployeeId);
            Assert.Contains("تنفيذ واحد", finding.Message);
            Assert.Contains("تصنيف مضبوط", finding.Message);
            Assert.Contains("كميته 7", finding.Message);
            Assert.Contains("الرقم المحدد 6", finding.Message);
            Assert.Contains("2026-03-05", finding.Message);
            Assert.Contains("V7A-SUB-ITEM-B", finding.Message);
            Assert.Contains("Set category", finding.MessageEn);
            Assert.Contains("single execution", finding.MessageEn);
        }
        finally { await DisableAllAsync(); }
    }

    [Fact]
    public async Task Single_execution_multiple_categories_warn_each()
    {
        try
        {
            var seed = await SeedAsync("V7B");
            var run = Run(seed.BranchId, 3);
            await InsertRunAsync(run);
            var firstId = await CategoryAsync("V7B-CAT1", "تصنيف أول",
                "First category");
            var childId = await CategoryAsync("V7B-SUB", "فرعي الأول",
                "First subcategory", firstId);
            var secondId = await CategoryAsync("V7B-CAT2", "تصنيف ثانٍ",
                "Second category");
            var unchosenId = await CategoryAsync("V7B-OTHER", "غير مختار",
                "Unchosen category");

            // الأول: تنفيذان 7 و5 (مجموع 12). الثاني: تنفيذان 15
            // و11. غير المختار: تنفيذ 100.
            var sub = await ExecutionAsync(seed, "V7B-SUB-ITEM",
                new DateOnly(2026, 3, 5), 100, childId);
            var own = await ExecutionAsync(seed, "V7B-OWN-ITEM",
                new DateOnly(2026, 3, 6), 100, firstId);
            var second = await ExecutionAsync(seed, "V7B-SECOND-ITEM",
                new DateOnly(2026, 3, 7), 100, secondId);
            var secondB = await ExecutionAsync(seed, "V7B-SECOND2-ITEM",
                new DateOnly(2026, 3, 8), 100, secondId);
            var unchosen = await ExecutionAsync(seed, "V7B-OTHER-ITEM",
                new DateOnly(2026, 3, 9), 100, unchosenId);
            await SqlAsync("""
                UPDATE booking_execution_lines SET quantity = 7 WHERE id = @sub;
                UPDATE booking_execution_lines SET quantity = 5 WHERE id = @own;
                UPDATE booking_execution_lines SET quantity = 15 WHERE id = @second;
                UPDATE booking_execution_lines SET quantity = 11 WHERE id = @secondB;
                UPDATE booking_execution_lines SET quantity = 100 WHERE id = @unchosen
                """, new
            {
                sub = sub.LineId, own = own.LineId, second = second.LineId,
                secondB = secondB.LineId, unchosen = unchosen.LineId
            });

            var actor = await _db.AdminActorAsync();
            var rule = await QuantityRuleAsync();

            // تفعيل بلا اختيار مرفوض بوضوح، وباختيار بلا رقم مرفوض.
            rule.IsEnabled = true;
            rule.ItemCategoryIds = new List<Guid>();
            rule.ItemCategoryId = null;
            rule.ThresholdValue = 10m;
            var noCategory = await Assert.ThrowsAsync<ValidationAppException>(
                () => Service().SaveRuleAsync(rule, actor));
            Assert.Equal("validation.payroll_executed_quantity_check",
                noCategory.Code);
            rule.ItemCategoryIds = new List<Guid> { firstId, secondId };
            rule.ThresholdValue = null;
            await Assert.ThrowsAsync<ValidationAppException>(
                () => Service().SaveRuleAsync(rule, actor));

            // الرقم 10: تنفيذَا الثاني وحدهما يتجاوزان، تنبيه لكل
            // تنفيذ واحد؛ الأول مجموعه 12 بلا تنفيذ متجاوز فلا تنبيه،
            // وغير المختار لا ينبّه رغم 100.
            rule.ThresholdValue = 10m;
            rule.AppliesTo = PayrollCheckAppliesTo.AllActive;
            await Service().SaveRuleAsync(rule, actor);
            Assert.Equal(new[] { firstId, secondId },
                (await QuantityRuleAsync()).ItemCategoryIds);
            var findings = await QuantityFindingsAsync(run);
            Assert.Equal(2, findings.Count);
            Assert.All(findings, f =>
                Assert.Contains("تصنيف ثانٍ", f.Message));
            Assert.Contains(findings, f => f.Message.Contains("كميته 15")
                && f.Message.Contains("2026-03-07")
                && f.Message.Contains("V7B-SECOND-ITEM-B"));
            Assert.Contains(findings, f => f.Message.Contains("كميته 11"));
            Assert.DoesNotContain(findings,
                f => f.Message.Contains("غير مختار"));

            // الرقم 6: ينضم تنفيذ فرعي الأول 7، فثلاثة تنبيهات
            // لتصنيفين مختارين، كل تنفيذ متجاوز بذاته.
            rule.ThresholdValue = 6m;
            await Service().SaveRuleAsync(rule, actor);
            findings = await QuantityFindingsAsync(run);
            Assert.Equal(3, findings.Count);
            Assert.Single(findings, f => f.Message.Contains("تصنيف أول")
                && f.Message.Contains("كميته 7"));

            // الرقم 15: أكبر تنفيذ يساويه، مساواة لا تنبيه إطلاقاً.
            rule.ThresholdValue = 15m;
            await Service().SaveRuleAsync(rule, actor);
            Assert.Empty(await QuantityFindingsAsync(run));

            // إعداد قديم بتصنيف واحد فقط (عمود 0307، بلا صفوف ربط):
            // يُقرأ اختياراً واحداً ويعمل كما كان.
            await SqlAsync("""
                DELETE FROM payroll_check_rule_item_categories
                WHERE check_code = @code;
                UPDATE payroll_check_rules
                SET item_category_id = @category, threshold_value = 6
                WHERE check_code = @code
                """, new
            {
                code = PayrollCheckCodes.ExecutedQuantityCategoryOverLimit,
                category = firstId
            });
            Assert.Equal(new[] { firstId },
                (await QuantityRuleAsync()).ItemCategoryIds);
            var legacy = Assert.Single(await QuantityFindingsAsync(run));
            Assert.Contains("تصنيف أول", legacy.Message);
            Assert.Contains("كميته 7", legacy.Message);
        }
        finally { await DisableAllAsync(); }
    }
}
