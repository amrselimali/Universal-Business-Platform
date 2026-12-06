using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;

namespace Ubp.Infrastructure.Repositories;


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
            // بلا صف محفوظ: ساعات يوم العمل «غير مضبوطة» (صفر) فيفشل الحساب بصوت
            // عالٍ بدل استعمال 8 افتراضياً — والـ 8 تظهر في الشاشة فقط كقيمة أولية للحقل.
            ?? new PayrollAttendanceSettings { HoursPerDay = 0m };
    }

    private static async Task<PayrollAttendanceSettings?> GetAttendanceSettingsCoreAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? tx, CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<PayrollAttendanceSettings>(new CommandDefinition("""
            SELECT absence_enabled AS AbsenceDeductionEnabled, absence_basis AS AbsenceBasis,
                hours_per_day AS HoursPerDay, overtime_multiplier AS OvertimeMultiplier,
                proration_method AS ProrationMethod, weekend_days AS WeekendDays,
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
                proration_method = @ProrationMethod, weekend_days = @WeekendDays,
                updated_by = @userId, updated_at = now()
            WHERE id = (SELECT id FROM payroll_attendance_settings ORDER BY updated_at, id LIMIT 1)
            """, new
        {
            settings.AbsenceDeductionEnabled,
            AbsenceBasis = PayrollAttendanceBases.Normalize(settings.AbsenceBasis),
            settings.HoursPerDay, settings.OvertimeMultiplier,
            ProrationMethod = PayrollProrationMethods.Normalize(settings.ProrationMethod),
            WeekendDays = NormalizeWeekendDays(settings.WeekendDays), userId
        }, tx, cancellationToken: ct));
        if (updated == 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_attendance_settings
                    (id, absence_enabled, absence_basis, hours_per_day, overtime_multiplier,
                     proration_method, weekend_days, updated_by)
                VALUES (@id, @AbsenceDeductionEnabled, @AbsenceBasis, @HoursPerDay,
                    @OvertimeMultiplier, @ProrationMethod, @WeekendDays, @userId)
                """, new
            {
                id = Guid.CreateVersion7(),
                settings.AbsenceDeductionEnabled,
                AbsenceBasis = PayrollAttendanceBases.Normalize(settings.AbsenceBasis),
                settings.HoursPerDay, settings.OvertimeMultiplier,
                ProrationMethod = PayrollProrationMethods.Normalize(settings.ProrationMethod),
                WeekendDays = NormalizeWeekendDays(settings.WeekendDays), userId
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
        if (!PayrollProrationMethods.IsValid(settings.ProrationMethod))
            throw new ValidationAppException("validation.payroll_attendance_proration_method");
        if (!PayrollWeekendDays.IsValid(settings.WeekendDays))
            throw new ValidationAppException("validation.payroll_attendance_weekend_days");
    }

    /// <summary>توحيد أيام العطلة إلى الصيغة القانونية ("Friday,Saturday")، أو null إن لم تُضبط.</summary>
    private static string? NormalizeWeekendDays(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : PayrollWeekendDays.Format(PayrollWeekendDays.Parse(value));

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
