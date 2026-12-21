using System.Security.Cryptography;
using System.Text;
using Dapper;
using Ubp.Core.Models;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;
using Ubp.Core.Security;

namespace Ubp.Infrastructure.Repositories;

public sealed record PayrollTaxPeriodKey(Guid CompanyId, Guid TaxPeriodId, string TaxYearCode,
    string PeriodCode, DateOnly From, DateOnly To);



public sealed partial class PayrollStatutoryRepository : IPayrollStatutoryRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollStatutoryRepository(IDbConnectionFactory factory,
        SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    public async Task<Guid> GetCompanyIdAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var id = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM app_settings LIMIT 1", cancellationToken: ct));
        return id ?? throw new InvalidOperationException("PAYROLL_COMPANY_NOT_CONFIGURED");
    }

    /// <summary>
    /// الفترة الضريبية ليست كياناً مستقلاً في هذا المخطط؛ لذلك يُشتق مُعرّف ثابت (Deterministic)
    /// من السنة الضريبية حتى تبقى الأرصدة قابلة للتجميع دون جدول فترات ضريبية.
    /// التراكم سنوي (المادة 10؛ دليل المصلحة مارس 2026، س5): كل حركات السنة
    /// الضريبية تتجمع تحت معرّف السنة نفسه، فيقرأ GetTaxYearToDateAsync تراكمي
    /// السنة كلها لا شهر واحد.
    /// توافقية: صفوف الأرصدة والحركات الشهرية القديمة (معرّفات YYYY-MM) تبقى
    /// كما هي للتاريخ ولا تُقرأ بعد الترقية ولا تُحذف؛ والتراكم السنوي يبدأ من
    /// أول دورة بعد الترقية.
    /// </summary>
    public static Guid TaxPeriodId(DateOnly date)
    {
        var key = $"PAYROLL-TAX-{date.Year:D4}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash);
    }

    public static PayrollTaxPeriodKey PeriodKey(Guid companyId, DateOnly date)
    {
        var from = new DateOnly(date.Year, 1, 1);
        var to = new DateOnly(date.Year, 12, 31);
        return new PayrollTaxPeriodKey(companyId, TaxPeriodId(date), $"{date.Year:D4}",
            $"{date.Year:D4}", from, to);
    }

    public async Task<PayrollTaxPolicy?> GetTaxPolicyAsync(DateOnly asOf, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var policy = await connection.QuerySingleOrDefaultAsync<PayrollTaxPolicy>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, effective_from AS EffectiveFrom, effective_to AS EffectiveTo,
                   cumulative AS Cumulative, round_down_to_10 AS RoundDownTo10,
                   is_approved AS IsApproved, version AS Version
            FROM payroll_tax_policies
            WHERE effective_from <= @asOf AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY is_approved DESC, effective_from DESC
            LIMIT 1
            """, new { asOf }, cancellationToken: ct));
        if (policy is null) return null;
        policy.Brackets = await ListTaxBracketsAsync(policy.Id, ct);
        return policy.Brackets.Count > 0 ? policy : null;
    }

    public async Task<IReadOnlyList<PayrollTaxBracket>> ListTaxBracketsAsync(Guid policyId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxBracket>(new CommandDefinition("""
            SELECT id AS Id, policy_id AS PolicyId, upper_limit AS UpperLimit,
                   rate AS Rate, bracket_order AS BracketOrder,
                   income_band_upper_limit AS IncomeBandUpperLimit
            FROM payroll_tax_brackets WHERE policy_id = @policyId
            ORDER BY bracket_order, upper_limit
            """, new { policyId }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(DateOnly asOf,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxExemption>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   exemption_type AS ExemptionType, amount AS Amount, percentage AS Percentage,
                   cap_amount AS CapAmount, cap_percentage AS CapPercentage,
                   condition_expression AS ConditionExpression, effective_from AS EffectiveFrom,
                   effective_to AS EffectiveTo, is_active AS IsActive,
                   is_personal_exemption AS IsPersonalExemption
            FROM payroll_tax_exemptions
            WHERE is_active AND effective_from <= @asOf
              AND (effective_to IS NULL OR effective_to >= @asOf)
            ORDER BY code
            """, new { asOf }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// كل الإعفاءات بلا فلترة (نشطة وغير نشطة، سارية ومنتهية) — لجدول إدارة
    /// الإعفاءات في الشاشة (إعادة التفعيل تتطلب رؤية الصفوف غير النشطة).
    /// </summary>
    public async Task<IReadOnlyList<PayrollTaxExemption>> ListTaxExemptionsAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxExemption>(new CommandDefinition("""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   exemption_type AS ExemptionType, amount AS Amount, percentage AS Percentage,
                   cap_amount AS CapAmount, cap_percentage AS CapPercentage,
                   condition_expression AS ConditionExpression, effective_from AS EffectiveFrom,
                   effective_to AS EffectiveTo, is_active AS IsActive,
                   is_personal_exemption AS IsPersonalExemption
            FROM payroll_tax_exemptions
            ORDER BY code
            """, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PayrollTaxExemption> CreateTaxExemptionAsync(PayrollTaxExemption exemption,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(exemption.Code))
            throw new ArgumentException("Tax exemption code is required.", nameof(exemption));
        if (string.IsNullOrWhiteSpace(exemption.NameAr))
            throw new ArgumentException("Tax exemption name is required.", nameof(exemption));
        var id = exemption.Id == Guid.Empty ? Guid.NewGuid() : exemption.Id;
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO payroll_tax_exemptions
                (id, code, name_ar, name_en, exemption_type, amount, percentage,
                 cap_amount, cap_percentage, condition_expression,
                 effective_from, effective_to, is_active, is_personal_exemption)
            VALUES (@Id, @Code, @NameAr, @NameEn, @ExemptionType, @Amount, @Percentage,
                    @CapAmount, @CapPercentage, @ConditionExpression,
                    @EffectiveFrom, @EffectiveTo, @IsActive, @IsPersonalExemption)
            """, new
        {
            Id = id, exemption.Code, exemption.NameAr, exemption.NameEn, exemption.ExemptionType,
            exemption.Amount, exemption.Percentage, exemption.CapAmount, exemption.CapPercentage,
            exemption.ConditionExpression, exemption.EffectiveFrom, exemption.EffectiveTo,
            exemption.IsActive, exemption.IsPersonalExemption
        }, cancellationToken: ct));
        exemption.Id = id;
        return exemption;
    }

    public async Task UpdateTaxExemptionAsync(PayrollTaxExemption exemption, CancellationToken ct = default)
    {
        if (exemption.Id == Guid.Empty)
            throw new ArgumentException("Tax exemption id is required.", nameof(exemption));
        if (string.IsNullOrWhiteSpace(exemption.Code))
            throw new ArgumentException("Tax exemption code is required.", nameof(exemption));
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_tax_exemptions SET
                code = @Code, name_ar = @NameAr, name_en = @NameEn,
                exemption_type = @ExemptionType, amount = @Amount, percentage = @Percentage,
                cap_amount = @CapAmount, cap_percentage = @CapPercentage,
                condition_expression = @ConditionExpression,
                effective_from = @EffectiveFrom, effective_to = @EffectiveTo,
                is_active = @IsActive, is_personal_exemption = @IsPersonalExemption
            WHERE id = @Id
            """, new
        {
            exemption.Id, exemption.Code, exemption.NameAr, exemption.NameEn, exemption.ExemptionType,
            exemption.Amount, exemption.Percentage, exemption.CapAmount, exemption.CapPercentage,
            exemption.ConditionExpression, exemption.EffectiveFrom, exemption.EffectiveTo,
            exemption.IsActive, exemption.IsPersonalExemption
        }, cancellationToken: ct));
    }

    /// <summary>معادلة الوعاء الضريبي لسياسة (0264) بالترتيب المخزن — فارغة إن لم تُعرَّف بعد.</summary>
    public async Task<IReadOnlyList<PayrollTaxBaseComponent>> GetTaxBaseComponentsAsync(string policyCode,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxBaseComponent>(new CommandDefinition("""
            SELECT policy_code AS PolicyCode, component_code AS ComponentCode,
                   is_included AS IsIncluded, sign AS Sign, sort_order AS SortOrder
            FROM payroll_tax_base_components
            WHERE policy_code = @policyCode
            ORDER BY sort_order, component_code
            """, new { policyCode }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>
    /// حفظ معادلة الوعاء الضريبي كاملة لسياسة: استبدال صفوف المعادلة الخاصة
    /// بالسياسة فقط (داخل معاملة واحدة) — بلا مساس بأي بيانات مرتبات.
    /// </summary>
    public async Task SaveTaxBaseComponentsAsync(string policyCode,
        IReadOnlyList<PayrollTaxBaseComponent> components, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(policyCode))
            throw new ArgumentException("Tax policy code is required.", nameof(policyCode));
        foreach (var component in components)
        {
            if (!PayrollTaxBaseComponents.IsKnown(component.ComponentCode))
                throw new ArgumentException(
                    $"Unknown tax base component '{component.ComponentCode}'.", nameof(components));
            if (component.Sign is not (1 or -1))
                throw new ArgumentException(
                    $"Tax base component '{component.ComponentCode}' sign must be +1 or -1.",
                    nameof(components));
        }
        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_tax_base_components WHERE policy_code = @policyCode",
            new { policyCode }, transaction, cancellationToken: ct));
        foreach (var component in components)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_tax_base_components
                    (policy_code, component_code, is_included, sign, sort_order)
                VALUES (@PolicyCode, @ComponentCode, @IsIncluded, @Sign, @SortOrder)
                """, new
            {
                PolicyCode = policyCode, component.ComponentCode, component.IsIncluded,
                component.Sign, component.SortOrder
            }, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
    }

    /// <summary>شرائح التأمين المتدرجة لسياسة (0126) — فارغة إن لم تُعرَّف بعد؛ النشطة فقط إلا عند الطلب.</summary>
    public async Task<IReadOnlyList<PayrollInsuranceBracket>> ListInsuranceBracketsAsync(Guid policyId,
        CancellationToken ct = default, bool includeInactive = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollInsuranceBracket>(new CommandDefinition("""
            SELECT id AS Id, policy_id AS PolicyId, upper_limit AS UpperLimit,
                   lower_limit AS LowerLimit, rate AS Rate, side AS Side, version AS Version,
                   is_active AS IsActive
            FROM payroll_insurance_brackets
            WHERE policy_id = @policyId AND (@includeInactive OR is_active)
            ORDER BY side, lower_limit NULLS FIRST, upper_limit NULLS LAST
            """, new { policyId, includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    /// <summary>إنشاء شريحة تأمين متدرجة لسياسة (0267) — بلا حذف؛ التعطيل عبر IsActive.</summary>
    public async Task<PayrollInsuranceBracket> CreateInsuranceBracketAsync(PayrollInsuranceBracket bracket,
        CancellationToken ct = default)
    {
        ValidateInsuranceBracket(bracket);
        await using var connection = await _factory.OpenAsync(ct);
        var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO payroll_insurance_brackets
                (id, policy_id, lower_limit, upper_limit, rate, side, version, is_active)
            VALUES (@Id, @PolicyId, @LowerLimit, @UpperLimit, @Rate, @Side, 1, true)
            RETURNING id
            """, new
        {
            Id = bracket.Id == Guid.Empty ? Guid.NewGuid() : bracket.Id,
            bracket.PolicyId, bracket.LowerLimit, bracket.UpperLimit, bracket.Rate,
            Side = bracket.Side.Trim().ToUpperInvariant()
        }, cancellationToken: ct));
        bracket.Id = id;
        bracket.IsActive = true;
        bracket.Version = 1;
        return bracket;
    }

    /// <summary>تحديث شريحة تأمين متدرجة (بما فيها التعطيل/التفعيل عبر IsActive) — بلا حذف.</summary>
    public async Task UpdateInsuranceBracketAsync(PayrollInsuranceBracket bracket,
        CancellationToken ct = default)
    {
        ValidateInsuranceBracket(bracket);
        if (bracket.Id == Guid.Empty)
            throw new ArgumentException("Insurance bracket id is required.", nameof(bracket));
        await using var connection = await _factory.OpenAsync(ct);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE payroll_insurance_brackets SET
                lower_limit = @LowerLimit, upper_limit = @UpperLimit, rate = @Rate,
                side = @Side, is_active = @IsActive, version = version + 1
            WHERE id = @Id
            """, new
        {
            bracket.Id, bracket.LowerLimit, bracket.UpperLimit, bracket.Rate,
            Side = bracket.Side.Trim().ToUpperInvariant(), bracket.IsActive
        }, cancellationToken: ct));
        if (affected == 0)
            throw new InvalidOperationException($"Insurance bracket '{bracket.Id}' was not found.");
    }

    private static void ValidateInsuranceBracket(PayrollInsuranceBracket bracket)
    {
        if (bracket.PolicyId == Guid.Empty)
            throw new ArgumentException("Insurance bracket policy is required.", nameof(bracket));
        if (!string.Equals(bracket.Side, "EMPLOYEE", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(bracket.Side, "EMPLOYER", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Insurance bracket side must be EMPLOYEE or EMPLOYER.",
                nameof(bracket));
        if (bracket.Rate is null or < 0m or > 1m)
            throw new ArgumentException("Insurance bracket rate is required and must be between 0 and 1.",
                nameof(bracket));
        if (bracket.LowerLimit is < 0m)
            throw new ArgumentException("Insurance bracket lower limit cannot be negative.",
                nameof(bracket));
        if (bracket is { UpperLimit: not null, LowerLimit: not null }
            && bracket.UpperLimit <= bracket.LowerLimit)
            throw new ArgumentException("Insurance bracket upper limit must be greater than the lower limit.",
                nameof(bracket));
    }

    /// <summary>
    /// علم تقريب الوعاء لسياسة بالمعرف — لسياسات المعاملات (GetTaxPolicyByCodeAsync
    /// في ملف المعاملات لا يقرأ العمود بعد) حتى يصل العلم للمحرك في كل المسارات.
    /// </summary>
    public async Task<bool> GetTaxPolicyRoundDownTo10Async(Guid policyId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT COALESCE(round_down_to_10, false) FROM payroll_tax_policies WHERE id = @policyId",
            new { policyId }, cancellationToken: ct));
    }

    /// <summary>تطبيع الرقم القومي: فراغات زائدة تُحذف، وفارغ يُعامل كغياب (0269).</summary>
    private static string? NormNationalId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// حلّ الرصيد التراكمي (0269): بالرقم القومي أولاً عند تمريره فيشترك سجلا نفس
    /// الشخص في رصيد واحد؛ وإن لم يوجد رصيد قومي يُقع على رصيد السجل نفسه
    /// (انتقال من تتبع قديم لكل سجل بعد إضافة الرقم القومي لاحقاً)؛ وبلا رقم
    /// قومي يبقى الحلّ بمعرّف السجل كما قبل تماماً.
    /// </summary>
    public async Task<PayrollTaxBalance?> GetTaxBalanceAsync(Guid employeeId, Guid taxPeriodId,
        string scopeType, Guid? branchId, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, CancellationToken ct = default)
    {
        var nid = NormNationalId(nationalId);
        await using var connection = await _factory.OpenAsync(ct);
        if (nid is not null)
        {
            var byNational = await QueryBalanceAsync(connection, nid, null, taxPeriodId, scopeType,
                branchId, policyId, treatmentId, ct);
            if (byNational is not null) return byNational;
        }
        return await QueryBalanceAsync(connection, null, employeeId, taxPeriodId, scopeType,
            branchId, policyId, treatmentId, ct);
    }

    private static async Task<PayrollTaxBalance?> QueryBalanceAsync(Npgsql.NpgsqlConnection connection,
        string? nationalId, Guid? employeeId, Guid taxPeriodId, string scopeType, Guid? branchId,
        Guid? policyId, Guid? treatmentId, CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<PayrollTaxBalance>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, tax_period_id AS TaxPeriodId,
                   employee_id AS EmployeeId, national_id AS NationalId, scope_type AS ScopeType,
                   branch_id AS BranchId,
                   policy_id AS PolicyId, treatment_id AS TreatmentId,
                   taxable_income_ytd AS TaxableIncomeYtd, tax_due_ytd AS TaxDueYtd,
                   tax_withheld_ytd AS TaxWithheldYtd, credit_balance AS CreditBalance,
                   last_run_id AS LastRunId, row_version AS RowVersion
            FROM payroll_tax_balances
            WHERE tax_period_id = @taxPeriodId
              AND scope_type = @scopeType AND branch_id IS NOT DISTINCT FROM @branchId
              AND policy_id IS NOT DISTINCT FROM @policyId
              AND treatment_id IS NOT DISTINCT FROM @treatmentId
              AND ((@nationalId IS NOT NULL AND national_id = @nationalId)
                   OR (@nationalId IS NULL AND employee_id = @employeeId))
            LIMIT 1
            """, new { nationalId, employeeId, taxPeriodId, scopeType, branchId, policyId, treatmentId },
            cancellationToken: ct));

    public async Task<PayrollTaxBalance> SaveTaxBalanceAsync(PayrollTaxBalance balance,
        CancellationToken ct = default)
    {
        if (!PayrollTaxScopes.IsValid(balance.ScopeType))
            throw new ArgumentException("Invalid payroll tax scope.", nameof(balance));
        if (string.Equals(balance.ScopeType, PayrollTaxScopes.Company, StringComparison.OrdinalIgnoreCase)
            && balance.BranchId is not null)
            throw new ArgumentException("Company tax scope cannot carry a branch id.", nameof(balance));

        await using var connection = await _factory.OpenAsync(ct);
        var existing = await GetTaxBalanceAsync(balance.EmployeeId, balance.TaxPeriodId,
            balance.ScopeType, balance.BranchId, balance.PolicyId, balance.TreatmentId,
            balance.NationalId, ct);
        var nid = NormNationalId(balance.NationalId);
        if (existing is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO payroll_tax_balances
                    (id, company_id, tax_period_id, employee_id, national_id, scope_type, branch_id,
                     policy_id, treatment_id,
                     taxable_income_ytd, tax_due_ytd, tax_withheld_ytd, credit_balance,
                     last_run_id, row_version)
                VALUES (@Id, @CompanyId, @TaxPeriodId, @EmployeeId, @NationalId, @ScopeType, @BranchId,
                        @PolicyId, @TreatmentId,
                        @TaxableIncomeYtd, @TaxDueYtd, @TaxWithheldYtd, @CreditBalance,
                        @LastRunId, 1)
                """, new
            {
                Id = balance.Id == Guid.Empty ? Guid.NewGuid() : balance.Id,
                balance.CompanyId, balance.TaxPeriodId, balance.EmployeeId, NationalId = nid,
                balance.ScopeType,
                balance.BranchId, balance.PolicyId, balance.TreatmentId, balance.TaxableIncomeYtd,
                balance.TaxDueYtd, balance.TaxWithheldYtd, balance.CreditBalance, balance.LastRunId
            }, cancellationToken: ct));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE payroll_tax_balances SET
                    national_id = COALESCE(national_id, @NationalId),
                    taxable_income_ytd = @TaxableIncomeYtd, tax_due_ytd = @TaxDueYtd,
                    tax_withheld_ytd = @TaxWithheldYtd, credit_balance = @CreditBalance,
                    last_run_id = @LastRunId, row_version = row_version + 1
                WHERE id = @Id
                """, new
            {
                Id = existing.Id, NationalId = nid, balance.TaxableIncomeYtd, balance.TaxDueYtd,
                balance.TaxWithheldYtd, balance.CreditBalance, balance.LastRunId
            }, cancellationToken: ct));
        }
        return balance;
    }

    /// <summary>
    /// يسجّل حركات الضريبة للدورة بشكل Idempotent: تُحذف حركات نفس (الدورة/الموظف) أولاً
    /// ثم تُدرج القيمة الحالية حتى لا تتضاعف الأرصدة عند إعادة الحساب.
    /// </summary>
    public async Task ReplaceTaxTransactionsAsync(Guid runId, Guid employeeId, Guid taxPeriodId,
        string scopeType, Guid? branchId, decimal taxableIncome, decimal taxDue, decimal taxWithheld,
        string? taxYearCode = null, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, CancellationToken ct = default)
    {
        var balance = await GetTaxBalanceAsync(employeeId, taxPeriodId, scopeType, branchId,
            policyId, treatmentId, nationalId, ct);
        if (balance is null) return;

        await using var connection = await _factory.OpenAsync(ct);
        using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_tax_transactions WHERE run_id = @runId AND employee_id = @employeeId",
            new { runId, employeeId }, transaction, cancellationToken: ct));

        if (taxableIncome != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "TAXABLE", taxableIncome, taxYearCode, ct);
        if (taxDue != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "DUE", taxDue, taxYearCode, ct);
        if (taxWithheld != 0)
            await InsertTaxTransactionAsync(connection, transaction, balance, runId, employeeId, branchId,
                "WITHHELD", taxWithheld, taxYearCode, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// مجموع حركات السنة الضريبية للموظف (قبل أي حركة جديدة) — أساس الحساب التراكمي.
    /// (0269) يُحلّ الرصيد أولاً بالرقم القومي عند تمريره فيُجمع حركات الرصيد
    /// المشترك بين سجلي نفس الشخص؛ وبلا رقم قومي كما قبل.
    /// </summary>
    public async Task<(decimal Taxable, decimal Due, decimal Withheld)> GetTaxYearToDateAsync(Guid employeeId,
        Guid taxPeriodId, string scopeType, Guid? branchId, Guid? policyId = null,
        Guid? treatmentId = null, string? nationalId = null, Guid? excludeRunId = null,
        CancellationToken ct = default)
    {
        var balance = await GetTaxBalanceAsync(employeeId, taxPeriodId, scopeType, branchId,
            policyId, treatmentId, nationalId, ct);
        if (balance is null) return (0m, 0m, 0m);
        await using var connection = await _factory.OpenAsync(ct);
        return await SumTaxTransactionsAsync(connection, new[] { balance.Id }, excludeRunId, ct);
    }

    /// <summary>مجموع حركات أرصدة معينة (برصيد واحد أو أكثر) — يجمع TAXABLE/DUE/WITHHELD.</summary>
    private static async Task<(decimal Taxable, decimal Due, decimal Withheld)> SumTaxTransactionsAsync(
        Npgsql.NpgsqlConnection connection, IEnumerable<Guid> balanceIds, Guid? excludeRunId,
        CancellationToken ct)
    {
        var ids = balanceIds.ToArray();
        if (ids.Length == 0) return (0m, 0m, 0m);
        var row = await connection.QuerySingleAsync<TaxYtdRow>(new CommandDefinition("""
            SELECT
                COALESCE(SUM(amount) FILTER (WHERE transaction_type = 'TAXABLE'), 0) AS Taxable,
                COALESCE(SUM(amount) FILTER (WHERE transaction_type = 'DUE'), 0) AS Due,
                COALESCE(SUM(amount) FILTER (WHERE transaction_type = 'WITHHELD'), 0) AS Withheld
            FROM payroll_tax_transactions
            WHERE tax_balance_id = ANY(@ids)
              AND (@excludeRunId IS NULL OR run_id IS DISTINCT FROM @excludeRunId)
            """, new { ids, excludeRunId }, cancellationToken: ct));
        return (row.Taxable, row.Due, row.Withheld);
    }

    /// <summary>
    /// مجموع حركات السنة الضريبية للموظف عبر كل النطاقات والفروع (قبل أي حركة
    /// جديدة) — أساس سياسة نقل الرصيد CARRY_FORWARD عند الانتقال بين الفروع:
    /// التراكمي السنوي للموظف يتبعه لا فرعه السابق.
    /// </summary>
    public async Task<(decimal Taxable, decimal Withheld)> GetTaxYearToDateAcrossScopesAsync(
        Guid employeeId, Guid taxPeriodId, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, Guid? excludeRunId = null, CancellationToken ct = default)
    {
        // (0269) أرصدة الشخص (بالرقم القومي عند تمريره) ثم حركاتها كلها.
        var balances = await ListTaxBalancesForYearAsync(employeeId, taxPeriodId, policyId,
            treatmentId, nationalId, ct);
        if (balances.Count == 0) return (0m, 0m);
        await using var connection = await _factory.OpenAsync(ct);
        var (taxable, _, withheld) = await SumTaxTransactionsAsync(connection,
            balances.Select(b => b.Id), excludeRunId, ct);
        return (taxable, withheld);
    }

    /// <summary>كل أرصدة الموظف في السنة الضريبية (كل النطاقات والفروع) — لمصدر رصيد النقل. (0269) بالرقم القومي عند تمريره.</summary>
    public async Task<IReadOnlyList<PayrollTaxBalance>> ListTaxBalancesForYearAsync(Guid employeeId,
        Guid taxPeriodId, Guid? policyId = null, Guid? treatmentId = null,
        string? nationalId = null, CancellationToken ct = default)
    {
        var nid = NormNationalId(nationalId);
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PayrollTaxBalance>(new CommandDefinition("""
            SELECT id AS Id, company_id AS CompanyId, tax_period_id AS TaxPeriodId,
                   employee_id AS EmployeeId, national_id AS NationalId, scope_type AS ScopeType,
                   branch_id AS BranchId,
                   policy_id AS PolicyId, treatment_id AS TreatmentId,
                   taxable_income_ytd AS TaxableIncomeYtd, tax_due_ytd AS TaxDueYtd,
                   tax_withheld_ytd AS TaxWithheldYtd, credit_balance AS CreditBalance,
                   last_run_id AS LastRunId, row_version AS RowVersion
            FROM payroll_tax_balances
            WHERE tax_period_id = @taxPeriodId
              AND policy_id IS NOT DISTINCT FROM @policyId
              AND treatment_id IS NOT DISTINCT FROM @treatmentId
              AND ((@nid IS NOT NULL AND national_id = @nid)
                   OR (@nid IS NULL AND employee_id = @employeeId))
            ORDER BY scope_type, branch_id
            """, new { employeeId, taxPeriodId, policyId, treatmentId, nid }, cancellationToken: ct));
        return rows.ToList();
    }

    private sealed class TaxYtdRow
    {
        public decimal Taxable { get; set; }
        public decimal Due { get; set; }
        public decimal Withheld { get; set; }
    }

}
