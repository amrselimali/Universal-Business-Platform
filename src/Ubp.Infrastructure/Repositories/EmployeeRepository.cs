using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Infrastructure.Data;
using Ubp.Core.Contracts;

namespace Ubp.Infrastructure.Repositories;

public interface IEmployeeRepository
{
    Task<PagedResult<Employee>> ListAsync(PageRequest request, bool includeInactive, CancellationToken ct = default,
        bool includeSeniorManagement = false);
    /// <summary>قائمة الموظفين مع فلتر فروع (موظفو الشركة يظهرون دائمًا) — 0095.</summary>
    Task<PagedResult<Employee>> ListAsync(PageRequest request, bool includeInactive,
        IReadOnlyCollection<Guid> branchIds, CancellationToken ct = default,
        bool includeSeniorManagement = false);
    Task<IReadOnlyList<Employee>> ListOptionsAsync(CancellationToken ct = default,
        bool includeSeniorManagement = false);
    /// <summary>موظفو الفروع المحددة + موظفو الشركة (branch_id IS NULL) — 0094.</summary>
    Task<IReadOnlyList<Employee>> ListOptionsAsync(IReadOnlyCollection<Guid> branchIds,
        bool allBranches, CancellationToken ct = default, bool includeSeniorManagement = false);
    /// <summary>كل الموظفين النشطين في الفروع المحددة (بلا شرط منفّذ الخدمة) — 0093.
    /// timeManagedOnly يقصرها على الخاضعين لإدارة الوقت في ملفهم المرتبي.</summary>
    Task<IReadOnlyList<Employee>> ListActiveOptionsAsync(IReadOnlyCollection<Guid> branchIds,
        bool allBranches, CancellationToken ct = default, bool timeManagedOnly = false,
        bool includeSeniorManagement = false);
    /// <summary>
    /// مرشحو دورة المرتبات: النشطون + المنتهية خدمتهم (ملف Terminated) ليدخلوا
    /// SkipReasonAsync فيُسجَّل تخطيهم PAYROLL_EMPLOYEE_TERMINATED — بلا تغيير لباقي المرشحين.
    /// </summary>
    Task<IReadOnlyList<Employee>> ListRunCandidatesAsync(IReadOnlyCollection<Guid> branchIds,
        bool allBranches, CancellationToken ct = default);
    Task<IReadOnlyList<Employee>> ListAllActiveAsync(CancellationToken ct = default,
        bool includeSeniorManagement = false);
    Task<Employee?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>موظفو الإدارة العليا المحجوبون — لتقنيع الأسماء التاريخية — 0326.</summary>
    Task<IReadOnlyList<Employee>> ListSeniorManagementAsync(CancellationToken ct = default);
    /// <summary>غير المحجوبين — لاستثناء الاسم المشترك مع محجوب من تقنيع النص الحر.</summary>
    Task<IReadOnlyList<Employee>> ListNonSeniorManagementAsync(CancellationToken ct = default);
    Task<Employee?> GetByCodeAsync(string code, CancellationToken ct = default);
    /// <summary>الكود التسلسلي التالي على مستوى الشركة كلها (بدءًا من 1) — 0328.</summary>
    Task<string> NextCodeAsync(Guid? branchId, CancellationToken ct = default);
    Task<Guid> CreateAsync(Guid id, EmployeeInput input, Guid userId, CancellationToken ct = default);
    Task<Employee?> UpdateAsync(Guid id, int version, EmployeeInput input, Guid userId, CancellationToken ct = default);
    Task<Employee?> SetActiveAsync(Guid id, bool isActive, Guid userId, CancellationToken ct = default);
    /// <summary>تفعيل/إيقاف موظف داخل اتصال/معاملة خارجية — ليتحد إنهاء الخدمة
    /// مع اعتماد التسوية في معاملة واحدة (البند 5).</summary>
    Task<bool> SetActiveAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction tx,
        Guid id, bool isActive, Guid userId, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    /// <summary>هل الموظف مرتبط بفرع عمل (أو شركة بلا روابط = كل الفروع) — 0327.</summary>
    Task<bool> IsLinkedToBranchAsync(Guid employeeId, Guid branchId,
        CancellationToken ct = default);
    /// <summary>مواعيد مستقبلية/دوام قادم للموظف في فرع — يمنع إلغاء الربط — 0327.</summary>
    Task<bool> HasFutureBranchCommitmentsAsync(Guid employeeId, Guid branchId,
        CancellationToken ct = default);
}

public sealed class EmployeeRepository : IEmployeeRepository, IEmployeeOptionsQuery
{
    private const string Columns = """
        e.id AS Id, e.code AS Code, e.name_ar AS NameAr, e.name_en AS NameEn,
        e.phone AS Phone, e.email AS Email, e.user_id AS UserId,
        e.role_id AS RoleId, (SELECT r.name_ar FROM roles r WHERE r.id = e.role_id) AS RoleName,
        e.job_title AS JobTitle,
        e.is_booking_receiver AS IsBookingReceiver, e.is_seller AS IsSeller,
        e.is_service_executor AS IsServiceExecutor,
        e.is_senior_management AS IsSeniorManagement, e.hire_date AS HireDate,
        e.treatment_account_id AS TreatmentAccountId,
        e.branch_id AS BranchId,
        (SELECT b.name_ar FROM branches b WHERE b.id = e.branch_id) AS BranchName,
        (SELECT p.status FROM payroll_employee_profiles p WHERE p.employee_id = e.id) AS PayrollProfileStatus,
        COALESCE((SELECT array_agg(eb.branch_id) FROM employee_branches eb
                  WHERE eb.employee_id = e.id), ARRAY[]::uuid[]) AS BranchIds,
        e.notes AS Notes, e.is_active AS IsActive, e.version AS Version,
        e.manual_sort_code AS ManualSortCode
        """;

    private static readonly IReadOnlyDictionary<string, string> SortMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { ["code"] = "e.code", ["name_ar"] = "e.name_ar",
          ["manual_sort_code"] = "(e.manual_sort_code IS NULL), ubp_natural_sort_key(e.manual_sort_code)" };

    private readonly IDbConnectionFactory _factory;
    public EmployeeRepository(IDbConnectionFactory factory) => _factory = factory;

    public async Task<PagedResult<Employee>> ListAsync(PageRequest request, bool includeInactive,
        CancellationToken ct = default, bool includeSeniorManagement = false) =>
        await ListAsync(request, includeInactive, Array.Empty<Guid>(), ct, includeSeniorManagement);

    public async Task<PagedResult<Employee>> ListAsync(PageRequest request, bool includeInactive,
        IReadOnlyCollection<Guid> branchIds, CancellationToken ct = default,
        bool includeSeniorManagement = false)
    {
        var where = new List<string>();
        // حجب الإدارة العليا قبل البحث والعدّ — 0326.
        if (!includeSeniorManagement) where.Add("NOT e.is_senior_management");
        if (!includeInactive) where.Add("e.is_active");
        if (branchIds.Count > 0)
            where.Add("(e.branch_id IS NULL OR e.branch_id = ANY(@branchIds))");
        if (!string.IsNullOrWhiteSpace(request.Search)) where.Add(SearchSql.Contains("e.search_text"));
        var whereSql = where.Count == 0 ? "WHERE true" : "WHERE " + string.Join(" AND ", where);
        var order = SqlSort.Build(request.SortBy, SortMap, "e.code", request.Descending);
        var sql = $"""
            SELECT {Columns} FROM employees e {whereSql}
            ORDER BY {order} LIMIT @take OFFSET @offset;
            SELECT count(*) FROM employees e {whereSql};
            """;
        await using var connection = await _factory.OpenAsync(ct);
        using var multi = await connection.QueryMultipleAsync(new CommandDefinition(sql, new
        { search = request.Search, take = request.SafePageSize, offset = request.Offset,
            branchIds = branchIds.ToArray() },
            cancellationToken: ct));
        var items = (await multi.ReadAsync<Employee>()).ToList();
        var total = await multi.ReadFirstAsync<int>();
        return new PagedResult<Employee>
        { Items = items, Total = total, Page = request.SafePage, PageSize = request.SafePageSize };
    }

    public async Task<IReadOnlyList<Employee>> ListOptionsAsync(CancellationToken ct = default,
        bool includeSeniorManagement = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e " +
            "WHERE e.is_active AND e.is_service_executor " +
            "AND (@includeSeniorManagement OR NOT e.is_senior_management) ORDER BY e.name_ar",
            new { includeSeniorManagement }, cancellationToken: ct));
        return rows.ToList();
    }

    public Task<IReadOnlyList<Employee>> ListAllActiveAsync(CancellationToken ct = default,
        bool includeSeniorManagement = false) =>
        ListActiveOptionsAsync(Array.Empty<Guid>(), true, ct, false, includeSeniorManagement);

    public async Task<IReadOnlyList<Employee>> ListOptionsAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, CancellationToken ct = default,
        bool includeSeniorManagement = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e " +
            "WHERE e.is_active AND e.is_service_executor " +
            "AND (@includeSeniorManagement OR NOT e.is_senior_management) " +
            "AND (@allBranches "
            + "OR (e.branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb "
            + "WHERE eb.employee_id = e.id)) "
            + "OR EXISTS (SELECT 1 FROM employee_branches eb "
            + "WHERE eb.employee_id = e.id AND eb.branch_id = ANY(@branchIds))) " +
            "ORDER BY e.name_ar",
            new { allBranches, branchIds = branchIds.ToArray(), includeSeniorManagement },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Employee>> ListActiveOptionsAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, CancellationToken ct = default,
        bool timeManagedOnly = false, bool includeSeniorManagement = false)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e " +
            "WHERE e.is_active " +
            "AND (@includeSeniorManagement OR NOT e.is_senior_management) " +
            "AND (@allBranches "
            + "OR (e.branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb "
            + "WHERE eb.employee_id = e.id)) "
            + "OR EXISTS (SELECT 1 FROM employee_branches eb "
            + "WHERE eb.employee_id = e.id AND eb.branch_id = ANY(@branchIds))) " +
            "AND (NOT @timeManagedOnly OR EXISTS (SELECT 1 FROM payroll_employee_profiles p " +
            "WHERE p.employee_id = e.id AND p.time_management_enabled)) " +
            "ORDER BY e.name_ar",
            new { allBranches, branchIds = branchIds.ToArray(), timeManagedOnly, includeSeniorManagement },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Employee>> ListRunCandidatesAsync(
        IReadOnlyCollection<Guid> branchIds, bool allBranches, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e " +
            // المرتبات بالفرع الأساسي فقط (0327): المرتبط بفروع إضافية
            // يُحسب مرة واحدة في دورة أساسيه، لا في دورة كل فرع مرتبط.
            // كل موظفي نطاق الفرع (0305): غير النشط والمنتهية خدمته يدخلان
            // المرشحين ليُسجَّل تخطيهما بملاحظة واضحة، لا يختفيان بصمت.
            "WHERE true " +
            "AND (@allBranches OR e.branch_id IS NULL OR e.branch_id = ANY(@branchIds)) " +
            "ORDER BY e.name_ar",
            new { allBranches, branchIds = branchIds.ToArray() }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Employee?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e WHERE e.id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Employee>> ListSeniorManagementAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e WHERE e.is_senior_management ORDER BY e.name_ar",
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Employee>> ListNonSeniorManagementAsync(
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e WHERE NOT e.is_senior_management ORDER BY e.name_ar",
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Employee?> GetByCodeAsync(string code, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<Employee>(new CommandDefinition(
            $"SELECT {Columns} FROM employees e WHERE e.code = @code", new { code }, cancellationToken: ct));
    }

    public async Task<string> NextCodeAsync(Guid? branchId, CancellationToken ct = default)
    {
        _ = branchId; // الترقيم على مستوى الشركة لا الفرع — 0328.
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT (COALESCE(MAX(NULLIF(regexp_replace(code, '[^0-9]', '', 'g'), '')::bigint), 0) + 1)::text
            FROM employees
            """, cancellationToken: ct)) ?? "1";
    }

    public async Task<Guid> CreateAsync(Guid id, EmployeeInput i, Guid userId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO employees (id, code, name_ar, name_en, phone, email, user_id,
                role_id, job_title, is_booking_receiver, is_seller, is_service_executor,
                is_senior_management, hire_date,
                treatment_account_id, branch_id, notes, is_active, manual_sort_code, created_by)
            VALUES (@id, @Code, @NameAr, @NameEn, @Phone, @Email, @UserId, @RoleId, @JobTitle,
                    @IsBookingReceiver, @IsSeller, @IsServiceExecutor, @IsSeniorManagement, @HireDate,
                    @TreatmentAccountId, @BranchId, @Notes, @IsActive, @ManualSortCode, @userId)
            RETURNING id
            """, new { id, i.Code, i.NameAr, i.NameEn, i.Phone, i.Email, i.UserId, i.RoleId,
                i.JobTitle, i.IsBookingReceiver, i.IsSeller, i.IsServiceExecutor,
                i.IsSeniorManagement, i.HireDate,
                i.TreatmentAccountId, i.BranchId, i.Notes, i.IsActive, i.ManualSortCode, userId },
            cancellationToken: ct));
        await SyncBranchesAsync(id, i, userId, ct);
        return id;
    }

    /// <summary>روابط فروع العمل: الأساسي داخل المجموعة دائماً — 0327.</summary>
    private async Task SyncBranchesAsync(Guid id, EmployeeInput i, Guid userId,
        CancellationToken ct)
    {
        var branches = i.BranchIds.Where(b => b != Guid.Empty).Distinct().ToList();
        if (i.BranchId is { } primary && !branches.Contains(primary))
            branches.Add(primary);
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employee_branches WHERE employee_id = @id " +
            "AND NOT (branch_id = ANY(@branches))",
            new { id, branches = branches.ToArray() }, tx, cancellationToken: ct));
        foreach (var branchId in branches)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO employee_branches (employee_id, branch_id, created_by)
                VALUES (@id, @branchId, @userId) ON CONFLICT DO NOTHING
                """, new { id, branchId, userId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task<Employee?> UpdateAsync(Guid id, int version, EmployeeInput i, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var updated = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            UPDATE employees SET code = @Code, name_ar = @NameAr, name_en = @NameEn, phone = @Phone,
                email = @Email, user_id = @UserId, role_id = @RoleId, job_title = @JobTitle,
                is_booking_receiver = @IsBookingReceiver, is_seller = @IsSeller,
                is_service_executor = @IsServiceExecutor,
                is_senior_management = @IsSeniorManagement, hire_date = @HireDate,
                treatment_account_id = @TreatmentAccountId, branch_id = @BranchId, notes = @Notes,
                is_active = @IsActive, manual_sort_code = @ManualSortCode, updated_by = @userId
            WHERE id = @id AND version = @version RETURNING id
            """, new { id, version, i.Code, i.NameAr, i.NameEn, i.Phone, i.Email, i.UserId,
                i.RoleId, i.JobTitle, i.IsBookingReceiver, i.IsSeller, i.IsServiceExecutor,
                i.IsSeniorManagement,
                i.HireDate, i.TreatmentAccountId, i.BranchId, i.Notes, i.IsActive, i.ManualSortCode, userId },
            cancellationToken: ct));
        if (updated is null) return null;
        await SyncBranchesAsync(id, i, userId, ct);
        return await GetAsync(id, ct);
    }

    public async Task<Employee?> SetActiveAsync(Guid id, bool isActive, Guid userId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE employees SET is_active = @isActive, updated_by = @userId WHERE id = @id",
            new { id, isActive, userId }, cancellationToken: ct));
        return rows == 0 ? null : await GetAsync(id, ct);
    }

    public async Task<bool> SetActiveAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction tx, Guid id, bool isActive, Guid userId,
        CancellationToken ct = default) =>
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE employees SET is_active = @isActive, updated_by = @userId WHERE id = @id",
            new { id, isActive, userId }, tx, cancellationToken: ct)) == 1;

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // ملف المرتبات يُفتح تلقائياً مع كل موظف (EnsureProfileAsync) وقيدُه
        // RESTRICT، فيُحذف معه في نفس المعاملة. أي سجل آخر مرتبط بالموظف
        // (بنود مرتبات/حضور/حجوزات…) يرفض حذف الموظف نفسه فتتراجع المعاملة
        // كلها ويبقى الموظف وملفه كما هما.
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM payroll_employee_profiles WHERE employee_id = @id",
            new { id }, tx, cancellationToken: ct));
        var rows = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM employees WHERE id = @id", new { id }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return rows > 0;
    }

    public async Task<bool> IsLinkedToBranchAsync(Guid employeeId, Guid branchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM employees e WHERE e.id = @employeeId
                AND ((e.branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id))
                     OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = e.id AND eb.branch_id = @branchId)))
            """, new { employeeId, branchId }, cancellationToken: ct));
    }

    public async Task<bool> HasFutureBranchCommitmentsAsync(Guid employeeId,
        Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM bookings b
                    WHERE b.assigned_employee_id = @employeeId
                      AND b.branch_id = @branchId AND b.starts_at > now()
                      AND b.status NOT IN ('cancelled', 'completed'))
                OR EXISTS (SELECT 1 FROM attendance_shift_assignments sa
                    JOIN attendance_shifts s ON s.id = sa.shift_id
                    WHERE sa.employee_id = @employeeId AND s.branch_id = @branchId
                      AND sa.is_active
                      AND (sa.effective_to IS NULL OR sa.effective_to >= CURRENT_DATE))
            """, new { employeeId, branchId }, cancellationToken: ct));
    }
}
