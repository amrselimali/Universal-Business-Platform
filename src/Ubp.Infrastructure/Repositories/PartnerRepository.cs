using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IPartnerRepository
{
    /// <summary>
    /// قائمة الأطراف. branchIds = null تعني بلا فلتر فرع (المدير العام)، وغير null
    /// تعني: أطراف نطاق الشركة + الأطراف المقيّدة بأي فرع من الفروع المختارة.
    /// </summary>
    Task<PagedResult<Partner>> ListAsync(PartnerKind kind, PageRequest request, Guid? categoryId,
        IReadOnlyCollection<Guid>? branchIds, CancellationToken ct = default);
    Task<Partner?> GetAsync(PartnerKind kind, Guid id, CancellationToken ct = default);
    Task<Partner?> GetByCodeAsync(PartnerKind kind, string code, CancellationToken ct = default);
    Task<Partner> CreateAsync(PartnerKind kind, PartnerInput input, CancellationToken ct = default);
    /// <summary>
    /// إنشاء عميل مع أرصدة افتتاحية لخدماته في معاملة واحدة: تُسجَّل كل خدمة كحجز
    /// مؤكد (صادر/متبقي للتنفيذ) مع المدفوع سابقًا في deposit_amount — 0104.
    /// </summary>
    Task<PartnerOpeningBalancesResult> CreateWithOpeningBalancesAsync(PartnerInput input,
        IReadOnlyList<ServiceOpeningBalanceInput> balances, Guid branchId, Guid userId,
        CancellationToken ct = default);
    /// <summary>
    /// بنود الأرصدة الافتتاحية للعميل (حجز خدمة لكل بند) مع سبب منع التعديل إن وجد:
    /// تُمنع بعد أي تنفيذ/تحصيل/تحويل/تسوية، وتُعدَّل بلا أي أثر محاسبي.
    /// </summary>
    Task<IReadOnlyList<PartnerOpeningBalanceLine>> ListOpeningBalancesAsync(Guid customerId,
        CancellationToken ct = default);
    /// <summary>
    /// تعديل مباشر للأرصدة الافتتاحية: تحديث بنود، إضافة بنود، وحذف بنود غير مستخدمة
    /// في معاملة واحدة مع إعادة حساب reserved_qty وإجمالي الحجز والمسدد — بلا قيود.
    /// </summary>
    Task<PartnerOpeningBalanceEditResult> UpdateOpeningBalancesAsync(Guid customerId,
        Guid branchId, IReadOnlyList<PartnerOpeningBalanceEditLine> lines, Guid userId,
        CancellationToken ct = default);
    /// <summary>الكود التسلسلي التالي للطرف داخل نطاق/فرع، بدءًا من 1 — 0094.</summary>
    Task<string> NextCodeAsync(PartnerKind kind, string scopeType, Guid? branchId,
        CancellationToken ct = default);
    Task<Partner?> UpdateAsync(PartnerKind kind, Guid id, int version, PartnerInput input,
        CancellationToken ct = default);
    Task<bool> DeleteAsync(PartnerKind kind, Guid id, CancellationToken ct = default);
    Task<Partner?> SetActiveAsync(PartnerKind kind, Guid id, bool isActive, CancellationToken ct = default);
    /// <summary>هل رقم الهاتف مستخدم بالفعل لطرف آخر (لاستثناء الـ id عند التعديل).</summary>
    Task<bool> PhoneExistsAsync(PartnerKind kind, string phone, Guid? excludeId,
        CancellationToken ct = default);
    /// <summary>تكرار الهاتف داخل نفس الفرع/النطاق فقط.</summary>
    Task<bool> PhoneExistsInScopeAsync(PartnerKind kind, string phone, string scopeType,
        Guid? branchId, Guid? excludeId, CancellationToken ct = default);
    /// <summary>تكرار الواتساب داخل نفس الفرع/النطاق فقط.</summary>
    Task<bool> WhatsAppExistsInScopeAsync(PartnerKind kind, string whatsapp, string scopeType,
        Guid? branchId, Guid? excludeId, CancellationToken ct = default);
    /// <summary>تكرار قيمة حقل مخصص (مثل الكود الورقي) داخل نفس الفرع/النطاق.</summary>
    Task<bool> CustomFieldExistsAsync(PartnerKind kind, string fieldKey, string value,
        string scopeType, Guid? branchId, Guid? excludeId, CancellationToken ct = default);
    /// <summary>تعديل جزئي لبيانات الاتصال فقط (هاتف/واتساب).</summary>
    Task<Partner?> UpdateContactAsync(PartnerKind kind, Guid id, int version, string? phone,
        string? whatsapp, CancellationToken ct = default);
    /// <summary>عملاء مربوطون بدكتور خارجي في الفرع (أو بنطاق الشركة) — لاختيار شفت الدكتور.</summary>
    Task<IReadOnlyList<Partner>> ListExternalDoctorsAsync(Guid branchId,
        CancellationToken ct = default);

    Task<IReadOnlyList<PartnerCategory>> ListCategoriesAsync(PartnerKind kind, bool includeInactive,
        CancellationToken ct = default);
    Task<PartnerCategory?> GetCategoryAsync(PartnerKind kind, Guid id, CancellationToken ct = default);
    Task<PartnerCategory> CreateCategoryAsync(PartnerKind kind, PartnerCategoryInput input,
        CancellationToken ct = default);
    Task<PartnerCategory?> UpdateCategoryAsync(PartnerKind kind, Guid id, int version,
        PartnerCategoryInput input, CancellationToken ct = default);
    Task<bool> DeleteCategoryAsync(PartnerKind kind, Guid id, CancellationToken ct = default);
    Task<int> CountCategoryUsageAsync(PartnerKind kind, Guid id, CancellationToken ct = default);
}

public sealed partial class PartnerRepository : IPartnerRepository
{
    private readonly IDbConnectionFactory _factory;

    public PartnerRepository(IDbConnectionFactory factory) => _factory = factory;

    internal static string Table(PartnerKind kind) => kind == PartnerKind.Customer ? "customers" : "suppliers";
    internal static string CategoryTable(PartnerKind kind) =>
        kind == PartnerKind.Customer ? "customer_categories" : "supplier_categories";

    private static readonly IReadOnlyDictionary<string, string> SortMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["code"] = "p.code", ["name_ar"] = "p.name_ar", ["created_at"] = "p.created_at"
        };

    private static string Columns(PartnerKind kind)
    {
        var category = CategoryTable(kind);
        return $"""
            p.id AS Id, p.code AS Code, p.name_ar AS NameAr, p.name_en AS NameEn,
            p.category_id AS CategoryId,
            (SELECT c.name_ar FROM {category} c WHERE c.id = p.category_id) AS CategoryName,
            p.scope_type AS ScopeType, p.branch_id AS BranchId,
            {(kind == PartnerKind.Customer
                ? "COALESCE((SELECT array_agg(cb.branch_id) FROM customer_branches cb WHERE cb.customer_id = p.id), ARRAY[]::uuid[]) AS BranchIds,"
                : "ARRAY[]::uuid[] AS BranchIds,")}
            (SELECT b.name_ar FROM branches b WHERE b.id = p.branch_id) AS BranchName,
            p.phone AS Phone, p.phone2 AS Phone2, p.whatsapp_phone AS WhatsAppPhone,
            p.email AS Email, p.address AS Address, p.tax_number AS TaxNumber,
            p.credit_limit AS CreditLimit, p.notes AS Notes, p.is_active AS IsActive,
            p.is_external_doctor AS IsExternalDoctor,
            p.custom_fields::text AS CustomFieldsJson,
            p.created_at AS CreatedAt, p.updated_at AS UpdatedAt, p.version AS Version
            """;
    }

    public async Task<PagedResult<Partner>> ListAsync(PartnerKind kind, PageRequest request,
        Guid? categoryId, IReadOnlyCollection<Guid>? branchIds, CancellationToken ct = default)
    {
        var where = new List<string>();
        if (!request.IncludeInactive) where.Add("p.is_active");
        if (categoryId.HasValue) where.Add("p.category_id = @categoryId");
        // أطراف نطاق الشركة تظهر في كل الفروع، والمقيّدة بالفرع حسب الفلتر المختار.
        if (branchIds is not null)
            where.Add(kind == PartnerKind.Customer
                ? "(p.scope_type = 'COMPANY' OR EXISTS (SELECT 1 FROM customer_branches cb " +
                  "WHERE cb.customer_id = p.id AND cb.branch_id = ANY(@branchIds)))"
                : "(p.scope_type = 'COMPANY' OR p.branch_id = ANY(@branchIds))");
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            // يشمل البحث حقول العميل المخصصة (مثل «الكود الورقي») بجميع قيمها
            // النصية. شرط مسبق مفهرس على نص الحقول (0347) مع إبقاء الشرط
            // الأصلي حكماً، فالنتائج مطابقة تماماً؛ وإن احتوى البحث حرفاً
            // يهرّبه تمثيل JSON (اقتباس/شرطة مائلة/تحكم) يُبنى الشرط القديم
            // وحده حتى لا ينقص الشرط المسبق أي مطابقة.
            var needsJsonEscape = request.Search.Any(c => c is '"' or '\\' || c < ' ');
            where.Add(needsJsonEscape
                ? "(p.search_text LIKE '%' || normalize_search(@search) || '%' " +
                  "OR EXISTS (SELECT 1 FROM jsonb_each_text(p.custom_fields) cf " +
                  "WHERE cf.value ILIKE '%' || @search || '%'))"
                : "(p.search_text LIKE '%' || normalize_search(@search) || '%' " +
                  "OR (p.custom_fields::text ILIKE '%' || @search || '%' " +
                  "AND EXISTS (SELECT 1 FROM jsonb_each_text(p.custom_fields) cf " +
                  "WHERE cf.value ILIKE '%' || @search || '%')))");
        }

        var whereSql = where.Count == 0 ? "WHERE true" : "WHERE " + string.Join(" AND ", where);
        var order = SqlSort.Build(request.SortBy, SortMap, "p.code", request.Descending);
        var sql = $"""
            SELECT {Columns(kind)} FROM {Table(kind)} p {whereSql}
            ORDER BY {order} LIMIT @take OFFSET @offset;
            SELECT count(*) FROM {Table(kind)} p {whereSql};
            """;

        await using var connection = await _factory.OpenAsync(ct);
        using var multi = await connection.QueryMultipleAsync(new CommandDefinition(sql, new
        {
            search = request.Search, categoryId,
            branchIds = branchIds?.ToArray() ?? Array.Empty<Guid>(),
            take = request.SafePageSize, offset = request.Offset
        }, cancellationToken: ct));
        var items = (await multi.ReadAsync<PartnerRow>()).Select(Map).ToList();
        var total = await multi.ReadFirstAsync<int>();
        return new PagedResult<Partner>
        {
            Items = items, Total = total, Page = request.SafePage, PageSize = request.SafePageSize
        };
    }

    public async Task<Partner?> GetAsync(PartnerKind kind, Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PartnerRow>(new CommandDefinition(
            $"SELECT {Columns(kind)} FROM {Table(kind)} p WHERE p.id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : Map(row);
    }

    public async Task<Partner?> GetByCodeAsync(PartnerKind kind, string code,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PartnerRow>(new CommandDefinition(
            $"SELECT {Columns(kind)} FROM {Table(kind)} p WHERE p.code = @code",
            new { code }, cancellationToken: ct));
        return row is null ? null : Map(row);
    }

    private static Partner Map(PartnerRow row) => new()
    {
        Id = row.Id, Code = row.Code, NameAr = row.NameAr, NameEn = row.NameEn,
        CategoryId = row.CategoryId, CategoryName = row.CategoryName,
        ScopeType = row.ScopeType, BranchId = row.BranchId, BranchName = row.BranchName,
        BranchIds = row.BranchIds ?? Array.Empty<Guid>(),
        Phone = row.Phone, Phone2 = row.Phone2, WhatsAppPhone = row.WhatsAppPhone,
        Email = row.Email, Address = row.Address, TaxNumber = row.TaxNumber,
        CreditLimit = row.CreditLimit, Notes = row.Notes, IsActive = row.IsActive,
        IsExternalDoctor = row.IsExternalDoctor,
        CustomFields = string.IsNullOrWhiteSpace(row.CustomFieldsJson)
            ? new() : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(row.CustomFieldsJson) ?? new(),
        CreatedAt = row.CreatedAt, UpdatedAt = row.UpdatedAt, Version = row.Version
    };

    private sealed class PartnerRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string NameAr { get; set; } = "";
        public string? NameEn { get; set; }
        public Guid? CategoryId { get; set; }
        public string? CategoryName { get; set; }
        public string ScopeType { get; set; } = "COMPANY";
        public Guid? BranchId { get; set; }
        public string? BranchName { get; set; }
        public Guid[]? BranchIds { get; set; }
        public string? Phone { get; set; }
        public string? Phone2 { get; set; }
        public string? WhatsAppPhone { get; set; }
        public string? Email { get; set; }
        public string? Address { get; set; }
        public string? TaxNumber { get; set; }
        public decimal CreditLimit { get; set; }
        public string? Notes { get; set; }
        public bool IsActive { get; set; }
        public bool IsExternalDoctor { get; set; }
        public string? CustomFieldsJson { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public int Version { get; set; }
    }

    public async Task<IReadOnlyList<PartnerCategory>> ListCategoriesAsync(PartnerKind kind,
        bool includeInactive, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT c.id AS Id, c.code AS Code, c.name_ar AS NameAr, c.name_en AS NameEn,
                   (SELECT count(*)::int FROM {Table(kind)} p WHERE p.category_id = c.id) AS PartnerCount,
                   c.is_active AS IsActive, c.created_at AS CreatedAt, c.updated_at AS UpdatedAt,
                   c.version AS Version
            FROM {CategoryTable(kind)} c
            WHERE (@includeInactive OR c.is_active)
            ORDER BY c.code
            """;
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<PartnerCategory>(new CommandDefinition(sql,
            new { includeInactive }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<PartnerCategory?> GetCategoryAsync(PartnerKind kind, Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PartnerCategory>(new CommandDefinition(
            $"""
            SELECT id AS Id, code AS Code, name_ar AS NameAr, name_en AS NameEn,
                   is_active AS IsActive, created_at AS CreatedAt, updated_at AS UpdatedAt, version AS Version
            FROM {CategoryTable(kind)} WHERE id = @id
            """, new { id }, cancellationToken: ct));
    }

    public async Task<int> CountCategoryUsageAsync(PartnerKind kind, Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT count(*)::int FROM {Table(kind)} WHERE category_id = @id", new { id }, cancellationToken: ct));
    }
}
