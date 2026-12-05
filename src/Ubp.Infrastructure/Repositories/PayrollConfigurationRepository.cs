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

public sealed class PayrollConfigurationRepository : IPayrollConfigurationRepository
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

    public async Task<int> SyncSeededItemAccountsAsync(Guid? previousLiveDeduction,
        Guid? liveDeduction, Guid? previousSalaryExpense, Guid? salaryExpense,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var updated = 0;
        if (liveDeduction is not null)
            updated += await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_items SET account_id = @liveDeduction
                WHERE code IN ('LOAN_DEDUCTION', 'PENALTY_DEDUCTION', 'ABSENCE_DEDUCTION')
                  AND (account_id IS NULL OR account_id = @previousLiveDeduction)
                """, new { liveDeduction, previousLiveDeduction }, cancellationToken: ct));
        if (salaryExpense is not null)
            updated += await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_items SET account_id = @salaryExpense
                WHERE code = 'OVERTIME'
                  AND (account_id IS NULL OR account_id = @previousSalaryExpense)
                """, new { salaryExpense, previousSalaryExpense }, cancellationToken: ct));
        return updated;
    }

    public async Task<Guid> AddItemVersionAsync(PayrollItemVersion version, CancellationToken ct = default)
    {
        if (version.EffectiveTo is not null && version.EffectiveTo < version.EffectiveFrom)
            throw new ArgumentException("Payroll item version effective range is invalid.", nameof(version));
        if (version.MinimumValue is not null && version.MaximumValue is not null &&
            version.MaximumValue < version.MinimumValue)
            throw new ArgumentException("Payroll item version limits are invalid.", nameof(version));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_item_versions
                (id, payroll_item_id, effective_from, effective_to, calculation_type, formula_code,
                 minimum_value, maximum_value, rounding_mode, is_approved)
            VALUES (@Id, @PayrollItemId, @EffectiveFrom, @EffectiveTo, @CalculationType, @FormulaCode,
                @MinimumValue, @MaximumValue, @RoundingMode, @IsApproved)
            RETURNING id
            """, version, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollGroup>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_active AS IsActive, version AS Version
            FROM payroll_groups ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateGroupAsync(PayrollGroup group, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(group.Code) || string.IsNullOrWhiteSpace(group.NameAr))
            throw new ArgumentException("Payroll group code and Arabic name are required.", nameof(group));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_groups (id, code, name_ar, name_en, is_active)
            VALUES (@Id, @Code, @NameAr, @NameEn, @IsActive)
            ON CONFLICT (code) DO UPDATE SET name_ar = EXCLUDED.name_ar, name_en = EXCLUDED.name_en,
                is_active = EXCLUDED.is_active, version = payroll_groups.version + 1
            RETURNING id
            """, new
        {
            Id = group.Id == Guid.Empty ? Guid.NewGuid() : group.Id, group.Code, group.NameAr,
            group.NameEn, group.IsActive
        }, cancellationToken: ct));
    }

    public async Task<Guid> CreateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source.Code) || string.IsNullOrWhiteSpace(source.NameAr))
            throw new ArgumentException("Payroll data source code and Arabic name are required.", nameof(source));
        ValidateDataSourceProvider(source);
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_data_sources (id, code, name_ar, provider_code, aggregation_code, include_cancelled)
            VALUES (@Id, @Code, @NameAr, @ProviderCode, @AggregationCode, @IncludeCancelled)
            RETURNING id
            """, new
        {
            Id = source.Id == Guid.Empty ? Guid.NewGuid() : source.Id, source.Code, source.NameAr,
            source.ProviderCode, source.AggregationCode, source.IncludeCancelled
        }, cancellationToken: ct));
    }

    /// <summary>تحقق مشترك للإنشاء والتعديل: المزود مسجل في الكتالوج والتجميع من الستة المعتمدة.
    /// مزود غير مسجل كان ينشئ مصدراً مانعاً لكل دورة — يُرفض هنا قبل الحفظ.</summary>
    private static void ValidateDataSourceProvider(PayrollDataSource source)
    {
        if (!PayrollProviderCatalog.IsRegistered(source.ProviderCode))
            throw new ValidationAppException("validation.payroll_source_provider_unknown",
                new Dictionary<string, string> { ["provider"] = source.ProviderCode ?? "" });
        if (!PayrollDataProviderAggregations.IsValid(source.AggregationCode))
            throw new ValidationAppException("validation.payroll_source_aggregation_unknown",
                new Dictionary<string, string> { ["aggregation"] = source.AggregationCode ?? "" });
    }

    public async Task UpdateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default)
    {
        if (source.Id == Guid.Empty)
            throw new ArgumentException("Payroll data source id is required.", nameof(source));
        if (string.IsNullOrWhiteSpace(source.NameAr))
            throw new ArgumentException("Payroll data source Arabic name is required.", nameof(source));
        ValidateDataSourceProvider(source);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_data_sources
            SET name_ar = @NameAr, provider_code = @ProviderCode,
                aggregation_code = @AggregationCode, include_cancelled = @IncludeCancelled,
                version = version + 1
            WHERE id = @Id
            """, new
        {
            source.Id, source.NameAr, source.ProviderCode, source.AggregationCode,
            source.IncludeCancelled
        }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task SetDataSourceActiveAsync(Guid sourceId, bool isActive, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_data_sources
            SET is_active = @isActive, version = version + 1
            WHERE id = @sourceId
            """, new { sourceId, isActive }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task DeleteDataSourceAsync(Guid sourceId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        // لقطة واحدة تكفي للمنع: التخصيصات معلقة باللقطات، فاللقطة دليل استخدام.
        var used = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_source_snapshots WHERE data_source_id = @sourceId
            """, new { sourceId }, cancellationToken: ct));
        if (used > 0)
            throw new ValidationAppException("validation.payroll_source_in_use");
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM payroll_data_sources WHERE id = @sourceId
            """, new { sourceId }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task<Guid> CreateFormulaAsync(PayrollFormula formula, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(formula.Code) || string.IsNullOrWhiteSpace(formula.Expression))
            throw new ArgumentException("Formula code and expression are required.", nameof(formula));
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_formulas (id, code, name_ar, expression)
            VALUES (@Id, @Code, @NameAr, @Expression)
            ON CONFLICT (code) DO UPDATE SET name_ar = EXCLUDED.name_ar,
                expression = EXCLUDED.expression, version = payroll_formulas.version + 1
            RETURNING id
            """, new
        {
            Id = formula.Id == Guid.Empty ? Guid.NewGuid() : formula.Id,
            formula.Code, formula.NameAr, formula.Expression
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PayrollDistributionRule>> ListDistributionRulesAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollDistributionRule>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   method AS Method, params::text AS Params, is_active AS IsActive,
                   version AS Version, created_by AS CreatedBy, created_at AS CreatedAt,
                   updated_by AS UpdatedBy, updated_at AS UpdatedAt
            FROM payroll_distribution_rules ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Guid> CreateDistributionRuleAsync(PayrollDistributionRule rule,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.Code) || string.IsNullOrWhiteSpace(rule.NameAr))
            throw new ArgumentException("Distribution rule code and Arabic name are required.", nameof(rule));
        if (!PayrollDistributionMethods.IsValid(rule.Method))
            throw new ArgumentException($"Distribution rule method '{rule.Method}' is not valid.", nameof(rule));
        await using var connection = await _factory.OpenAsync(ct);
        var existing = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_distribution_rules WHERE code = @Code
            """, new { rule.Code }, cancellationToken: ct));
        if (existing > 0)
            throw new ArgumentException($"Distribution rule code '{rule.Code}' already exists.", nameof(rule));
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_distribution_rules
                (id, code, name_ar, name_en, method, params, is_active, created_by, updated_by)
            VALUES (@Id, @Code, @NameAr, @NameEn, @Method, CAST(@Params AS jsonb), @IsActive,
                @CreatedBy, @CreatedBy)
            RETURNING id
            """, new
        {
            Id = rule.Id == Guid.Empty ? Guid.NewGuid() : rule.Id, rule.Code, rule.NameAr,
            rule.NameEn, rule.Method,
            Params = string.IsNullOrWhiteSpace(rule.Params) ? "{}" : rule.Params,
            rule.IsActive, rule.CreatedBy
        }, cancellationToken: ct));
    }

    public async Task UpdateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default)
    {
        if (rule.Id == Guid.Empty)
            throw new ArgumentException("Distribution rule id is required.", nameof(rule));
        if (string.IsNullOrWhiteSpace(rule.NameAr))
            throw new ArgumentException("Distribution rule Arabic name is required.", nameof(rule));
        if (!PayrollDistributionMethods.IsValid(rule.Method))
            throw new ArgumentException($"Distribution rule method '{rule.Method}' is not valid.", nameof(rule));
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_distribution_rules
            SET name_ar = @NameAr, name_en = @NameEn, method = @Method,
                params = CAST(@Params AS jsonb), is_active = @IsActive,
                version = version + 1, updated_by = @UpdatedBy, updated_at = now()
            WHERE id = @Id
            """, new
        {
            rule.Id, rule.NameAr, rule.NameEn, rule.Method,
            Params = string.IsNullOrWhiteSpace(rule.Params) ? "{}" : rule.Params,
            rule.IsActive, rule.UpdatedBy
        }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task SetDistributionRuleActiveAsync(Guid ruleId, bool isActive, Guid? updatedBy = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_distribution_rules
            SET is_active = @isActive, version = version + 1,
                updated_by = @updatedBy, updated_at = now()
            WHERE id = @ruleId
            """, new { ruleId, isActive, updatedBy }, cancellationToken: ct));
        if (rows == 0)
            throw new ValidationAppException("validation.not_found");
    }

    public async Task<PayrollSourceSnapshot?> FindSourceSnapshotAsync(Guid dataSourceId,
        DateOnly periodFrom, DateOnly periodTo, string? sourceReference, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PayrollSourceSnapshot>(new CommandDefinition("""
            SELECT id AS Id, data_source_id AS DataSourceId, cutoff_at AS CutoffAt,
                   period_from AS PeriodFrom, period_to AS PeriodTo,
                   source_reference AS SourceReference, created_at AS CreatedAt
            FROM payroll_source_snapshots
            WHERE data_source_id = @dataSourceId AND period_from = @periodFrom
              AND period_to = @periodTo
              AND (@sourceReference IS NULL OR source_reference = @sourceReference)
            ORDER BY created_at DESC LIMIT 1
            """, new { dataSourceId, periodFrom, periodTo, sourceReference }, cancellationToken: ct));
    }

    public async Task<Guid> CreateSourceSnapshotAsync(PayrollSourceSnapshot snapshot,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_source_snapshots
                (id, data_source_id, cutoff_at, period_from, period_to, source_reference)
            VALUES (@Id, @DataSourceId, @CutoffAt, @PeriodFrom, @PeriodTo, @SourceReference)
            RETURNING id
            """, new
        {
            Id = snapshot.Id == Guid.Empty ? Guid.NewGuid() : snapshot.Id, snapshot.DataSourceId,
            snapshot.CutoffAt, snapshot.PeriodFrom, snapshot.PeriodTo, snapshot.SourceReference
        }, cancellationToken: ct));
    }

    public async Task<int> CountSourceAllocationsAsync(Guid snapshotId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM payroll_source_allocations WHERE source_snapshot_id = @snapshotId
            """, new { snapshotId }, cancellationToken: ct));
    }

    public async Task CreateSourceAllocationsAsync(Guid snapshotId,
        IReadOnlyList<PayrollSourceAllocation> allocations, CancellationToken ct = default)
    {
        if (allocations.Count == 0) return;
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        foreach (var allocation in allocations)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_source_allocations
                    (id, source_snapshot_id, employee_id, allocation_method, source_value,
                     allocated_value, allocation_percent, rule_version)
                VALUES (@Id, @snapshotId, @EmployeeId, @AllocationMethod, @SourceValue,
                    @AllocatedValue, @AllocationPercent, @RuleVersion)
                """, new
            {
                Id = allocation.Id == Guid.Empty ? Guid.NewGuid() : allocation.Id, snapshotId,
                allocation.EmployeeId, allocation.AllocationMethod, allocation.SourceValue,
                allocation.AllocatedValue, allocation.AllocationPercent, allocation.RuleVersion
            }, tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PayrollSourceAllocation>> ListSourceAllocationsAsync(Guid? snapshotId = null,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollSourceAllocation>(new CommandDefinition("""
            SELECT id AS Id, source_snapshot_id AS SourceSnapshotId, employee_id AS EmployeeId,
                   allocation_method AS AllocationMethod, source_value AS SourceValue,
                   allocated_value AS AllocatedValue, allocation_percent AS AllocationPercent,
                   rule_version AS RuleVersion, created_at AS CreatedAt
            FROM payroll_source_allocations
            WHERE (@snapshotId IS NULL OR source_snapshot_id = @snapshotId)
            ORDER BY created_at DESC
            LIMIT 500
            """, new { snapshotId }, cancellationToken: ct));
        return rows.ToList();
    }
}
