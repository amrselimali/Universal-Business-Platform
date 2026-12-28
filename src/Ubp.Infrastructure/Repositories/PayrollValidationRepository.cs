using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>صف دليل فحص واحد من الاستعلامات (موظف + أرقام + عيّنة مرجعية).</summary>
public sealed class PayrollCheckEvidenceRow
{
    public Guid? EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeNameAr { get; set; }
    public string? EmployeeNameEn { get; set; }
    public int Count { get; set; }
    public decimal Amount { get; set; }
    public decimal Amount2 { get; set; }
    public decimal Amount3 { get; set; }
    public decimal Amount4 { get; set; }
    /// <summary>عيّنة الدليل بالعربية (أسماء/تواريخ/سبب) كما تُعرض في الرسالة.</summary>
    public string? Sample { get; set; }
    /// <summary>عيّنة الدليل بالإنجليزية؛ فارغة تعني استعمال العربية كما هي.</summary>
    public string? SampleEn { get; set; }
    /// <summary>مفتاح سبب/نوع داخلي تترجمه الخدمة في نص الرسالة، لا يُعرض خاماً.</summary>
    public string? Reason { get; set; }
    /// <summary>تفاصيل تنفيذ واحد متجاوز (0308): تاريخه ومستنده وصنفه.</summary>
    public DateOnly? ExecutionDate { get; set; }
    public string? DocumentNo { get; set; }
    public string? ItemNameAr { get; set; }
    public string? ItemNameEn { get; set; }
}

/// <summary>
/// مستودع المرحلة 3 (0288): قواعد الفحوصات والبوابات، نطاقات أسعار
/// الأصناف، إعدادات المخرجات، الفئات النقدية، خطة تقسيم السداد،
/// واستعلامات أدلة الفحوصات (جزء Checks).
/// </summary>
public interface IPayrollValidationRepository
{
    Task<IReadOnlyList<PayrollCheckRule>> ListRulesAsync(CancellationToken ct = default);
    Task SaveRuleAsync(PayrollCheckRule rule, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollItemPriceRange>> ListPriceRangesAsync(CancellationToken ct = default);
    Task SavePriceRangeAsync(PayrollItemPriceRange range, Guid? userId, CancellationToken ct = default);
    Task DeletePriceRangeAsync(Guid itemId, CancellationToken ct = default);
    Task<PayrollOutputSettings> GetOutputSettingsAsync(CancellationToken ct = default);
    Task SaveOutputSettingsAsync(PayrollOutputSettings settings, Guid? userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> ListGroupItemIdsAsync(CancellationToken ct = default);
    Task SaveGroupItemIdsAsync(IReadOnlyCollection<Guid> itemIds, Guid? userId,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCashDenomination>> ListDenominationsAsync(
        CancellationToken ct = default);
    Task SaveDenominationAsync(PayrollCashDenomination denomination, Guid? userId,
        CancellationToken ct = default);
    Task DeleteDenominationAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollPaymentPlanLine>> ListPlanLinesAsync(Guid runId,
        CancellationToken ct = default);
    Task<Guid> SavePlanLineAsync(PayrollPaymentPlanLine line, Guid? userId,
        CancellationToken ct = default);
    Task DeletePlanLineAsync(Guid id, CancellationToken ct = default);
    /// <summary>استبدال ملاحظات VAL_ للدورة بنتائج جديدة مع حفظ التجاوزات الموثقة.</summary>
    Task ReplaceValidationIssuesAsync(Guid runId,
        IReadOnlyList<PayrollCheckFinding> findings, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionWithoutRevenueAsync(
        Guid? branchId, DateOnly from, DateOnly to, decimal ceiling, bool executorsOnly,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> AttendanceWithoutExecutionAsync(
        Guid? branchId, DateOnly from, DateOnly to, int minDays,
        decimal daysPerExecution, bool executorsOnly,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionWithoutAttendanceAsync(
        Guid? branchId, DateOnly from, DateOnly to, int minExecutions, int maxDays,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnitPriceOutOfRangeAsync(
        Guid? branchId, DateOnly from, DateOnly to, decimal? generalMin, decimal? generalMax,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> SuspectDeductionsAsync(
        Guid runId, decimal percentOfGross, decimal amountLimit,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> IncompletePunchesAsync(
        Guid? branchId, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> HeldCommissionsAsync(
        Guid? branchId, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> MissingEmployeeDataAsync(
        Guid? branchId, CancellationToken ct = default);

    // تحققات 0304 — قراءة فقط على بيانات الدورة وفترتها وفرعها.
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> NetChangeVsPreviousAsync(PayrollRun run,
        decimal percentLimit, decimal amountLimit, bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ZeroPayWithActivityAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> AbnormalDayHoursAsync(PayrollRun run,
        decimal maxHours, bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutedWithoutCommissionAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> TwoCommissionItemsSameCategoryAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> DuplicateEmployeeRecordsAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ApprovedAdjustmentWithoutItemAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> AdjustmentInMultipleRunsAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> CommissionOnUncollectedAsync(PayrollRun run,
        decimal tolerance, bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> CommissionOverCapAsync(PayrollRun run,
        decimal minExcess, bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> DueInstallmentNotInRunAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> HourlyMissingRateOrHoursAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ResultLinesMismatchAsync(PayrollRun run,
        decimal tolerance, bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnapprovedDraftsAsync(PayrollRun run,
        CancellationToken ct = default);
    // ثقوب 0305 — نفس نطاق الحساب: فترة المتغيرات مقصوصة عند القطع،
    // وفرع الموظف، وبلا قصر على النشطين وحدهم.
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnapprovedAttendanceDaysAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ApprovedAdjustmentNotAppliedAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> UnpostedMeterUnitsAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutionRuleWithoutEntryAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> RecordsWithoutCoveringRunAsync(PayrollRun run,
        bool executorsOnly, CancellationToken ct = default);
    /// <summary>تنفيذ واحد لتصنيفات مختارة كميته عدّت الرقم المحدد (0307/0308).</summary>
    Task<IReadOnlyList<PayrollCheckEvidenceRow>> ExecutedQuantityCategoryOverLimitAsync(
        PayrollRun run, IReadOnlyCollection<Guid> categoryIds, decimal limit,
        bool executorsOnly, CancellationToken ct = default);
    /// <summary>موظفو مجموعة الدورة — لتوحيد نطاق الفحص مع نطاق الحساب.</summary>
    Task<IReadOnlyList<Guid>> RunGroupEmployeeIdsAsync(Guid groupId,
        CancellationToken ct = default);
    /// <summary>سماح تحصيل العمولات من إعدادات المحرك (لتحقق 9 عند حد صفر).</summary>
    Task<decimal> CommissionCollectionToleranceAsync(CancellationToken ct = default);
}

public sealed partial class PayrollValidationRepository : IPayrollValidationRepository
{
    private readonly IDbConnectionFactory _factory;
    public PayrollValidationRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<PayrollCheckRule>> ListRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rules = (await connection.QueryAsync<PayrollCheckRule>(
            new CommandDefinition("""
            SELECT check_code AS CheckCode, phase AS Phase, is_enabled AS IsEnabled,
                   severity AS Severity, threshold_value AS ThresholdValue,
                   threshold_value2 AS ThresholdValue2, applies_to AS AppliesTo,
                   item_category_id AS ItemCategoryId
            FROM payroll_check_rules ORDER BY phase, check_code
            """, cancellationToken: ct))).ToList();
        await AttachRuleCategoriesAsync(connection, rules, ct);
        return rules;
    }

    public async Task SaveRuleAsync(PayrollCheckRule rule, Guid? userId,
        CancellationToken ct = default)
    {
        var categoryIds = rule.EffectiveItemCategoryIds();
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_check_rules SET is_enabled = @IsEnabled, severity = @Severity,
                   threshold_value = @ThresholdValue, threshold_value2 = @ThresholdValue2,
                   applies_to = @AppliesTo,
                   item_category_id = @firstCategoryId,
                   updated_by = @userId, updated_at = now()
            WHERE check_code = @CheckCode
            """, new
        {
            rule.CheckCode, rule.IsEnabled, rule.Severity, rule.ThresholdValue,
            rule.ThresholdValue2, rule.AppliesTo,
            firstCategoryId = categoryIds.FirstOrDefault() is var first
                && first != Guid.Empty ? first : (Guid?)null,
            userId
        }, tx, cancellationToken: ct));
        await SaveRuleCategoriesAsync(connection, tx, rule.CheckCode,
            categoryIds, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PayrollItemPriceRange>> ListPriceRangesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<PayrollItemPriceRange>(new CommandDefinition("""
            SELECT r.item_id AS ItemId, i.code AS ItemCode, i.name_ar AS ItemNameAr,
                   r.min_price AS MinPrice, r.max_price AS MaxPrice, r.is_enabled AS IsEnabled
            FROM payroll_item_price_ranges r JOIN items i ON i.id = r.item_id
            ORDER BY i.code
            """, cancellationToken: ct))).ToList();
    }

    public async Task SavePriceRangeAsync(PayrollItemPriceRange range, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_item_price_ranges
                (item_id, min_price, max_price, is_enabled, updated_by)
            VALUES (@ItemId, @MinPrice, @MaxPrice, @IsEnabled, @userId)
            ON CONFLICT (item_id) DO UPDATE SET min_price = EXCLUDED.min_price,
                max_price = EXCLUDED.max_price, is_enabled = EXCLUDED.is_enabled,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new { range.ItemId, range.MinPrice, range.MaxPrice, range.IsEnabled, userId },
            cancellationToken: ct));
    }

    public async Task DeletePriceRangeAsync(Guid itemId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_item_price_ranges WHERE item_id = @itemId",
            new { itemId }, cancellationToken: ct));
    }

    public async Task<PayrollOutputSettings> GetOutputSettingsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollOutputSettings>(
            new CommandDefinition("""
                SELECT show_register_totals AS ShowRegisterTotals,
                       group_attendance_items AS GroupAttendanceItems,
                       attendance_group_label_ar AS AttendanceGroupLabelAr,
                       attendance_group_label_en AS AttendanceGroupLabelEn,
                       transfer_fee_account_id AS TransferFeeAccountId,
                       net_rounding_enabled AS NetRoundingEnabled,
                       net_rounding_step AS NetRoundingStep,
                       hide_zero_employees AS HideZeroEmployees
                FROM payroll_output_settings WHERE id = 1
                """, cancellationToken: ct)) ?? new PayrollOutputSettings();
    }

    public async Task SaveOutputSettingsAsync(PayrollOutputSettings settings, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_output_settings
                (id, show_register_totals, group_attendance_items,
                 attendance_group_label_ar, attendance_group_label_en,
                 transfer_fee_account_id, net_rounding_enabled,
                 net_rounding_step, hide_zero_employees, updated_by)
            VALUES (1, @ShowRegisterTotals, @GroupAttendanceItems,
                    @AttendanceGroupLabelAr, @AttendanceGroupLabelEn,
                    @TransferFeeAccountId, @NetRoundingEnabled,
                    @NetRoundingStep, @HideZeroEmployees, @userId)
            ON CONFLICT (id) DO UPDATE SET
                show_register_totals = EXCLUDED.show_register_totals,
                group_attendance_items = EXCLUDED.group_attendance_items,
                attendance_group_label_ar = EXCLUDED.attendance_group_label_ar,
                attendance_group_label_en = EXCLUDED.attendance_group_label_en,
                transfer_fee_account_id = EXCLUDED.transfer_fee_account_id,
                net_rounding_enabled = EXCLUDED.net_rounding_enabled,
                net_rounding_step = EXCLUDED.net_rounding_step,
                hide_zero_employees = EXCLUDED.hide_zero_employees,
                updated_by = EXCLUDED.updated_by, updated_at = now()
            """, new
        {
            settings.ShowRegisterTotals, settings.GroupAttendanceItems,
            settings.AttendanceGroupLabelAr, settings.AttendanceGroupLabelEn,
            settings.TransferFeeAccountId, settings.NetRoundingEnabled,
            settings.NetRoundingStep, settings.HideZeroEmployees, userId
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Guid>> ListGroupItemIdsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT payroll_item_id FROM payroll_payslip_group_items",
            cancellationToken: ct))).ToList();
    }

    public async Task SaveGroupItemIdsAsync(IReadOnlyCollection<Guid> itemIds, Guid? userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_payslip_group_items", transaction: tx,
            cancellationToken: ct));
        foreach (var itemId in itemIds.Distinct())
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_payslip_group_items (payroll_item_id, created_by)
                VALUES (@itemId, @userId) ON CONFLICT DO NOTHING
                """, new { itemId, userId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }
}
