using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IPayrollConfigurationRepository
{
    Task<IReadOnlyList<PayrollItem>> ListItemsAsync(bool includeInactive = false, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollItemVersion>> ListItemVersionsAsync(Guid itemId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollDataSource>> ListDataSourcesAsync(bool includeInactive = false,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollFormula>> ListFormulasAsync(CancellationToken ct = default);
    /// <summary>سياسات المرتبات (payroll_policies) كلها — يحلّها PayrollPolicyResolver لكل موظف أثناء الحساب.</summary>
    Task<IReadOnlyList<PayrollPolicy>> ListPoliciesAsync(CancellationToken ct = default);
    /// <summary>قاعدة خصم الغياب والإضافي — الصف الواحد، أو الافتراضيات عند غيابه.</summary>
    Task<PayrollAttendanceSettings> GetAttendanceSettingsAsync(CancellationToken ct = default);
    /// <summary>حفظ قاعدة خصم الغياب والإضافي (الصف الواحد: تحديث أو إدراج).</summary>
    Task<PayrollAttendanceSettings> SaveAttendanceSettingsAsync(PayrollAttendanceSettings settings,
        Guid userId, CancellationToken ct = default);
    Task<Guid> CreateItemAsync(PayrollItem item, CancellationToken ct = default);
    /// <summary>تعديل طبيعة البند وحسابه المربوط من شجرة الحسابات — 0236.</summary>
    Task UpdateItemAccountingAsync(Guid itemId, string nature, Guid? accountId,
        CancellationToken ct = default);
    /// <summary>
    /// مزامنة حسابات بنود المرتبات المزروعة مع افتراضيات الترحيل الحية عند ضبطها
    /// من شاشة الإعدادات (فخ 0260: بذر 0239/0240 بلا افتراضيات يترك الحساب NULL
    /// إلى الأبد). تتبع البنودُ الحسابَ الحي: بنود الخصم المزروعة (LOAN / PENALTY /
    /// ABSENCE) تتبع COALESCE(payroll_deductions_payable, payroll_payable)،
    /// وOVERTIME يتبع payroll_salary_expense — لكن فقط حيث كان المخزّن NULL أو
    /// مساوياً للحساب الحي السابق، فربط يدوي مختلف لا يُمسّ. تعيد عدد الصفوف المحدَّثة.
    /// </summary>
    Task<int> SyncSeededItemAccountsAsync(Guid? previousLiveDeduction, Guid? liveDeduction,
        Guid? previousSalaryExpense, Guid? salaryExpense, CancellationToken ct = default);
    Task<Guid> AddItemVersionAsync(PayrollItemVersion version, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollGroup>> ListGroupsAsync(CancellationToken ct = default);
    Task<Guid> CreateGroupAsync(PayrollGroup group, CancellationToken ct = default);
    Task<Guid> CreateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default);
    /// <summary>تعديل مصدر (الاسم/المزود/التجميع/تضمين الملغي) — الكود ثابت بعد الإنشاء.</summary>
    Task UpdateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default);
    /// <summary>تعطيل/تفعيل مصدر بدل حذفه (لا DELETE) — مصدر معطَّل لا يغذي أي دورة.</summary>
    Task SetDataSourceActiveAsync(Guid sourceId, bool isActive, CancellationToken ct = default);
    /// <summary>حذف مصدر فعلياً فقط إن لم تُنشأ له أي لقطة/تخصيصات أبداً؛
    /// وإلا يُرفض برسالة تقترح التعطيل (لا تحذف بيانات مستخدمة).</summary>
    Task DeleteDataSourceAsync(Guid sourceId, CancellationToken ct = default);
    Task<Guid> CreateFormulaAsync(PayrollFormula formula, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollSourceAllocation>> ListSourceAllocationsAsync(Guid? snapshotId = null,
        CancellationToken ct = default);

    /// <summary>لقطة مصدر موجودة لدورة وفترة (لإعادة الحساب دون تكرار اللقطة).</summary>
    Task<PayrollSourceSnapshot?> FindSourceSnapshotAsync(Guid dataSourceId, DateOnly periodFrom,
        DateOnly periodTo, string? sourceReference, CancellationToken ct = default);
    /// <summary>إنشاء لقطة مصدر جديدة.</summary>
    Task<Guid> CreateSourceSnapshotAsync(PayrollSourceSnapshot snapshot, CancellationToken ct = default);
    /// <summary>عدد صفوف التوزيع على لقطة (لحماية إعادة الحساب من التكرار).</summary>
    Task<int> CountSourceAllocationsAsync(Guid snapshotId, CancellationToken ct = default);
    /// <summary>إدراج صفوف توزيع لقطة دفعة واحدة (بلا حذف).</summary>
    Task CreateSourceAllocationsAsync(Guid snapshotId,
        IReadOnlyList<PayrollSourceAllocation> allocations, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollDistributionRule>> ListDistributionRulesAsync(CancellationToken ct = default);
    Task<Guid> CreateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default);
    /// <summary>تعديل قاعدة (الاسم/الطريقة/البارامترات/الحالة) مع رفع الإصدار +1 — الكود ثابت بعد الإنشاء.</summary>
    Task UpdateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default);
    /// <summary>تعطيل/تفعيل قاعدة بدل حذفها (لا DELETE إطلاقاً) مع رفع الإصدار +1.</summary>
    Task SetDistributionRuleActiveAsync(Guid ruleId, bool isActive, Guid? updatedBy = null,
        CancellationToken ct = default);
}

public sealed partial class PayrollConfigurationRepository : IPayrollConfigurationRepository
{
    private readonly IDbConnectionFactory _factory;

    public PayrollConfigurationRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<IReadOnlyList<PayrollItem>> ListItemsAsync(bool includeInactive = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollItem>(new CommandDefinition("""
            SELECT pi.id AS Id, pi.code AS Code, pi.name_ar AS NameAr, pi.name_en AS NameEn,
                pi.category_code AS CategoryCode, pi.nature AS Nature, pi.account_id AS AccountId,
                acc.name_ar AS AccountName, pi.is_variable AS IsVariable,
                pi.affects_net_salary AS AffectsNetSalary, pi.is_taxable AS IsTaxable,
                pi.is_insurable AS IsInsurable, pi.employer_borne AS EmployerBorne,
                pi.allow_negative AS AllowNegative, pi.version AS Version
            FROM payroll_items pi
            LEFT JOIN accounts acc ON acc.id = pi.account_id
            WHERE (@includeInactive OR pi.is_active)
            ORDER BY pi.code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollFormula>> ListFormulasAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollFormula>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, expression AS Expression, version AS Version
            FROM payroll_formulas WHERE is_active ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollPolicy>> ListPoliciesAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, scope_type AS ScopeType, scope_id AS ScopeId,
                priority AS Priority, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                effect_type AS EffectType, value_expression AS ValueExpression,
                is_approved AS IsApproved, version AS Version
            FROM payroll_policies ORDER BY code, effective_from DESC
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollAttendanceSettings> GetAttendanceSettingsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await GetAttendanceSettingsCoreAsync(connection, null, ct)
            ?? PayrollAttendanceSettings.Defaults();
    }

    private static async Task<PayrollAttendanceSettings?> GetAttendanceSettingsCoreAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<PayrollAttendanceSettings>(new CommandDefinition("""
            SELECT absence_enabled AS AbsenceDeductionEnabled, absence_basis AS AbsenceBasis,
                hours_per_day AS HoursPerDay, overtime_multiplier AS OvertimeMultiplier,
                updated_by AS UpdatedBy, updated_at AS UpdatedAt
            FROM payroll_attendance_settings ORDER BY updated_at, id LIMIT 1
            """, tx, cancellationToken: ct));

    public async Task<PayrollAttendanceSettings> SaveAttendanceSettingsAsync(
        PayrollAttendanceSettings settings, Guid userId, CancellationToken ct = default)
    {
        ValidateAttendanceSettings(settings);
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // الصف الواحد: تحديثه إن وُجد، وإلا إدراجه.
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_attendance_settings
            SET absence_enabled = @AbsenceDeductionEnabled, absence_basis = @AbsenceBasis,
                hours_per_day = @HoursPerDay, overtime_multiplier = @OvertimeMultiplier,
                updated_by = @userId, updated_at = now()
            WHERE id = (SELECT id FROM payroll_attendance_settings ORDER BY updated_at, id LIMIT 1)
            """, new
        {
            settings.AbsenceDeductionEnabled,
            AbsenceBasis = PayrollAttendanceBases.Normalize(settings.AbsenceBasis),
            settings.HoursPerDay, settings.OvertimeMultiplier, userId
        }, tx, cancellationToken: ct));
        if (updated == 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_attendance_settings
                    (id, absence_enabled, absence_basis, hours_per_day, overtime_multiplier, updated_by)
                VALUES (@id, @AbsenceDeductionEnabled, @AbsenceBasis, @HoursPerDay,
                    @OvertimeMultiplier, @userId)
                """, new
            {
                id = Guid.CreateVersion7(),
                settings.AbsenceDeductionEnabled,
                AbsenceBasis = PayrollAttendanceBases.Normalize(settings.AbsenceBasis),
                settings.HoursPerDay, settings.OvertimeMultiplier, userId
            }, tx, cancellationToken: ct));

        var saved = await GetAttendanceSettingsCoreAsync(connection, tx, ct)
            ?? PayrollAttendanceSettings.Defaults();
        await tx.CommitAsync(ct);
        return saved;
    }

    private static void ValidateAttendanceSettings(PayrollAttendanceSettings settings)
    {
        if (settings.HoursPerDay <= 0 || settings.HoursPerDay > 24)
            throw new ValidationAppException("validation.payroll_attendance_hours_per_day");
        if (settings.OvertimeMultiplier < 0 || settings.OvertimeMultiplier > 10)
            throw new ValidationAppException("validation.payroll_attendance_overtime_multiplier");
    }

    public async Task<IReadOnlyList<PayrollItemVersion>> ListItemVersionsAsync(Guid itemId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollItemVersion>(new CommandDefinition("""
            SELECT id AS Id, payroll_item_id AS PayrollItemId, effective_from AS EffectiveFrom,
                effective_to AS EffectiveTo, calculation_type AS CalculationType,
                formula_code AS FormulaCode, minimum_value AS MinimumValue,
                maximum_value AS MaximumValue, rounding_mode AS RoundingMode,
                version AS Version, is_approved AS IsApproved
            FROM payroll_item_versions WHERE payroll_item_id = @itemId
            ORDER BY effective_from DESC
            """, new { itemId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollDataSource>> ListDataSourcesAsync(bool includeInactive = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollDataSource>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, provider_code AS ProviderCode,
                aggregation_code AS AggregationCode, include_cancelled AS IncludeCancelled,
                is_active AS IsActive, version AS Version
            FROM payroll_data_sources WHERE (@includeInactive OR is_active) ORDER BY code
            """, new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateItemAsync(PayrollItem item, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.Code) || string.IsNullOrWhiteSpace(item.NameAr))
            throw new ArgumentException("Payroll item code and Arabic name are required.", nameof(item));
        if (!PayrollItemNatures.IsValid(item.Nature))
            item.Nature = PayrollItemNatures.Addition;
        // بند خصم بلا حساب مرفوض من المستودع نفسه — لا من الشاشة/القالب فقط
        // (الفجوة 1أ ممتدة إلى الإنشاء: مسار مباشر كان ينشئ بند خصم بـ NULL).
        if (string.Equals(item.Nature, PayrollItemNatures.Deduction, StringComparison.OrdinalIgnoreCase)
            && (item.AccountId is null || item.AccountId == Guid.Empty))
            throw new ValidationAppException("validation.payroll_item_account_required",
                new Dictionary<string, string> { ["item"] = item.Code });
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_items
                (id, code, name_ar, name_en, category_code, nature, account_id, is_variable,
                 affects_net_salary, is_taxable, is_insurable, employer_borne, allow_negative)
            VALUES (@Id, @Code, @NameAr, @NameEn, @CategoryCode, @Nature, @AccountId, @IsVariable,
                @AffectsNetSalary, @IsTaxable, @IsInsurable, @EmployerBorne, @AllowNegative)
            RETURNING id
            """, item, cancellationToken: ct));
    }

    /// <summary>بنود الخصم التي لا يجوز أن تبقى بلا حساب مربوط (الفجوة 1أ):
    /// مسح حساب أحدها مرفوض من المستودع نفسه — لا من الشاشة فقط.</summary>
    private static readonly HashSet<string> DeductionAccountRequiredCodes = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "LOAN_DEDUCTION", "PENALTY_DEDUCTION", "ABSENCE_DEDUCTION", "OVERTIME"
    };

    public async Task UpdateItemAccountingAsync(Guid itemId, string nature, Guid? accountId,
        CancellationToken ct = default)
    {
        if (!PayrollItemNatures.IsValid(nature))
            throw new ValidationAppException("validation.payroll_item_required");
        await using var connection = await _factory.OpenAsync(ct);
        if (accountId is null || accountId == Guid.Empty)
        {
            // الفجوة 1أ — حارس منع مسح حساب بند الخصم: الحساب الفارغ مرفوض
            // لبنود الخصم الأربعة (الفشل الصريح وقت الحساب 1ب والتوحيد 1ج لا
            // يغنيان عن المنع من المصدر)؛ وبند غير الخصم يُمسح كما قبل.
            // ويمتد الحارس إلى أي بند خصم آخر (طبيعته الحالية أو الجديدة
            // خصم)، لا الأكواد الأربعة فقط. بند غير موجود يُترك لتحديث
            // الصفر أدناه ليرمي not_found كقبل.
            var row = await connection.QuerySingleOrDefaultAsync<(string? Code, string? Nature)>(
                new CommandDefinition("""
                    SELECT code AS Code, nature AS Nature FROM payroll_items WHERE id = @itemId
                    """, new { itemId }, cancellationToken: ct));
            if (row.Code is not null
                && (DeductionAccountRequiredCodes.Contains(row.Code)
                    || string.Equals(row.Nature, PayrollItemNatures.Deduction,
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nature, PayrollItemNatures.Deduction,
                        StringComparison.OrdinalIgnoreCase)))
                throw new ValidationAppException("validation.payroll_item_account_required",
                    new Dictionary<string, string> { ["item"] = row.Code });
        }
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_items SET nature = @nature, account_id = @accountId
            WHERE id = @itemId
            """, new { itemId, nature, accountId }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }
}
