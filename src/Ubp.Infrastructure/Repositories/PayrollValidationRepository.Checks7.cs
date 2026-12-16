using System.Data.Common;
using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تحقق 0307/0308 — كمية التنفيذ الواحد لتصنيفات أصناف مختارة عدّت
/// الرقم المحدد، لا مجموع تنفيذات الموظف في الفترة: قراءة فقط على
/// سطور تنفيذ مرحَّلة غير معكوسة داخل فترة متغيرات الدورة (مقصوصة
/// عند القطع في الخدمة) وفرع الموظف كما بقية الفحوصات. كل تصنيف
/// مختار يُفحص على حدة شاملاً فرعياته، وكل سطر تنفيذ واحد متجاوز
/// صف دليل بذاته بكميته وتاريخه ومستنده وصنفه.
/// </summary>
public sealed partial class PayrollValidationRepository
{
    public async Task<IReadOnlyList<PayrollCheckEvidenceRow>>
        ExecutedQuantityCategoryOverLimitAsync(PayrollRun run,
            IReadOnlyCollection<Guid> categoryIds, decimal limit,
            bool executorsOnly, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollCheckEvidenceRow>(
            new CommandDefinition("""
            WITH RECURSIVE category_tree AS (
                SELECT id AS root_id, id, name_ar, name_en
                FROM item_categories WHERE id = ANY(@categoryIds)
                UNION
                SELECT t.root_id, c.id, c.name_ar, c.name_en
                FROM item_categories c
                JOIN category_tree t ON c.parent_id = t.id
            )
            SELECT e.id AS EmployeeId, e.code AS EmployeeCode,
                   e.name_ar AS EmployeeNameAr, e.name_en AS EmployeeNameEn,
                   1 AS Count, el.quantity AS Amount,
                   @limit AS Amount2,
                   root.name_ar AS Sample,
                   COALESCE(root.name_en, root.name_ar) AS SampleEn,
                   be.execution_date AS ExecutionDate,
                   COALESCE(be.doc_no, b.doc_no) AS DocumentNo,
                   i.name_ar AS ItemNameAr, i.name_en AS ItemNameEn
            FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            JOIN bookings b ON b.id = be.booking_id
            JOIN items i ON i.id = el.item_id
            JOIN employees e ON e.id = el.employee_id
            JOIN category_tree t ON t.id = i.category_id
            JOIN item_categories root ON root.id = t.root_id
            WHERE be.status = 'posted' AND NOT be.is_reversed
              AND be.execution_date BETWEEN @from AND @to
              AND el.quantity > @limit
              AND (@branchId::uuid IS NULL OR e.branch_id = @branchId
                   OR e.branch_id IS NULL)
              AND (NOT @executorsOnly OR e.is_service_executor)
            ORDER BY e.code, be.execution_date, root.name_ar LIMIT 200
            """, new
            {
                categoryIds = categoryIds.ToArray(), limit,
                branchId = run.BranchId, from = run.VariablesFrom,
                to = run.VariablesTo, executorsOnly
            }, cancellationToken: ct))).ToList();
    }

    /// <summary>
    /// تصنيفات كل قاعدة من جدول الربط (0308) بترتيب اختيارها؛ قاعدة
    /// بلا صفوف ربط ولها تصنيف واحد قديم (0307) تُقرأ به وحده.
    /// </summary>
    private static async Task AttachRuleCategoriesAsync(
        NpgsqlConnection connection, List<PayrollCheckRule> rules,
        CancellationToken ct)
    {
        var rows = await connection.QueryAsync<(string CheckCode, Guid CategoryId)>(
            new CommandDefinition("""
                SELECT check_code, item_category_id
                FROM payroll_check_rule_item_categories
                ORDER BY check_code, sort_order, item_category_id
                """, cancellationToken: ct));
        var byCode = rows.GroupBy(r => r.CheckCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.CategoryId).ToList());
        foreach (var rule in rules)
        {
            rule.ItemCategoryIds = byCode.TryGetValue(rule.CheckCode, out var ids)
                ? ids : rule.EffectiveItemCategoryIds();
            rule.ItemCategoryId = rule.ItemCategoryIds.FirstOrDefault()
                is var first && first != Guid.Empty ? first : null;
        }
    }

    /// <summary>حفظ اختيار التصنيفات كاملاً داخل معاملة حفظ القاعدة نفسها.</summary>
    private static async Task SaveRuleCategoriesAsync(
        NpgsqlConnection connection, DbTransaction tx, string checkCode,
        List<Guid> categoryIds, CancellationToken ct)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_check_rule_item_categories " +
            "WHERE check_code = @checkCode",
            new { checkCode }, tx, cancellationToken: ct));
        for (var i = 0; i < categoryIds.Count; i++)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_check_rule_item_categories
                    (check_code, item_category_id, sort_order)
                VALUES (@checkCode, @categoryId, @sortOrder)
                ON CONFLICT DO NOTHING
                """, new { checkCode, categoryId = categoryIds[i], sortOrder = i },
                tx, cancellationToken: ct));
    }
}
