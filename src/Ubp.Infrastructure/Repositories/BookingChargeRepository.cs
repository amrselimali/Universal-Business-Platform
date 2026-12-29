using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>مستودع تحميل الجلسات المحجوزة على موظف/حساب (0283).</summary>
public interface IBookingChargeRepository
{
    /// <summary>إنشاء تحميل مسودة على الشفت المفتوح: مستند + قيد مسودة + سطر سداد فوري الأثر.</summary>
    Task<BookingCharge> CreateAsync(BookingChargeInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>إنشاء عدة تحميلات بمعاملة واحدة (الكل أو لا شيء) — حوار تحصيل نقطة البيع.</summary>
    Task<IReadOnlyList<BookingCharge>> CreateBatchAsync(
        IReadOnlyList<BookingChargeInput> inputs, Guid userId,
        CancellationToken ct = default);
    /// <summary>تعديل تحميل مسودة (قبل اعتماد الشفت) مع انعكاسه على السداد والقيد.</summary>
    Task<BookingCharge> UpdateAsync(Guid id, BookingChargeInput input, Guid userId,
        CancellationToken ct = default);
    /// <summary>إلغاء تحميل مسودة: حذف سطر السداد والقيد وتعليم المستند ملغيًا برقمه.</summary>
    Task<BookingCharge> CancelAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task<BookingCharge?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>تحميلات حجز (غير الملغاة أولاً بترتيب الإنشاء) — لحوار السداد.</summary>
    Task<IReadOnlyList<BookingCharge>> ListForBookingAsync(Guid bookingId,
        CancellationToken ct = default);
    /// <summary>سقف التحميل المتاح على حجز (للعرض قبل الإنشاء).</summary>
    Task<BookingChargeableInfo> GetChargeableAsync(Guid branchId, Guid bookingId,
        CancellationToken ct = default);
}

/// <summary>
/// تحميل جلسة محجوزة على موظف/حساب = سداد غير نقدي: مدين حساب الموظف/الحساب المختار،
/// دائن ذمم العميل (customer_receivable) بنفس customer_id — بلا إيراد وبلا خزينة.
/// القيد مسودة مربوط بالشفت المفتوح ولا يُرحَّل إلا باعتماد المراجعة، وسطر
/// <c>booking_payments</c> ينقص مستحق العميل فورًا قبل الترحيل — 0283.
/// </summary>
public sealed partial class BookingChargeRepository : IBookingChargeRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;
    public BookingChargeRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    private sealed class LockedBooking
    {
        public Guid Id { get; set; }
        public Guid CustomerId { get; set; }
        public string? DocNo { get; set; }
        public string? CustomerName { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal DepositAmount { get; set; }
        public decimal SettledAmount { get; set; }
        public decimal PaidLines { get; set; }
        public decimal TransferOutValue { get; set; }
        public decimal ExecutedValue { get; set; }
        public decimal ExecutedDueAmount { get; set; }
        /// <summary>قيمة السطور العلاجية المحملة على الموظف المسؤول — 0367.</summary>
        public decimal TreatmentAmount { get; set; }
        /// <summary>أثر التسويات الفعلي (مسترد + إعادة تسعير) — 0373.</summary>
        public decimal SettlementAdjustmentAmount { get; set; }
        /// <summary>مبلغ ملحقات الجلسات النشطة — استحقاق إضافي — 0374.</summary>
        public decimal SupplementAmount { get; set; }
    }

    private sealed record ResolvedDebit(Guid AccountId, string? AccountName,
        Guid? EmployeeId, string? EmployeeName, string? EmployeeChargeType);

    private const string SelectColumns = """
        bc.id AS Id, bc.branch_id AS BranchId, bc.shift_id AS ShiftId,
        bc.booking_id AS BookingId, bc.booking_line_id AS BookingLineId,
        bc.customer_id AS CustomerId, c.name_ar AS CustomerName, b.doc_no AS BookingNo,
        bc.doc_no AS DocNo, bc.doc_date AS DocDate, bc.charge_kind AS ChargeKind,
        bc.employee_id AS EmployeeId,
        CASE WHEN emp.is_senior_management AND NOT @canViewSenior
             THEN 'موظف إدارة عليا' ELSE bc.employee_name END AS EmployeeName,
        bc.employee_charge_type AS EmployeeChargeType,
        bc.debit_account_id AS DebitAccountId, da.name_ar AS DebitAccountName,
        bc.credit_account_id AS CreditAccountId, bc.amount AS Amount,
        bc.journal_entry_id AS JournalEntryId, bc.penalty_id AS PenaltyId,
        CASE WHEN je.status = 'posted' THEN 'posted' ELSE bc.status END AS Status,
        bc.notes AS Notes, bc.created_at AS CreatedAt
        """;

    private const string SelectFrom = """
        FROM booking_charges bc
        JOIN customers c ON c.id = bc.customer_id
        JOIN bookings b ON b.id = bc.booking_id
        LEFT JOIN accounts da ON da.id = bc.debit_account_id
        LEFT JOIN journal_entries je ON je.id = bc.journal_entry_id
        LEFT JOIN employees emp ON emp.id = bc.employee_id
        """;

    public async Task<BookingCharge?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<BookingCharge>(
            new CommandDefinition($"SELECT {SelectColumns} {SelectFrom} WHERE bc.id = @id",
                new { id, canViewSenior = CanViewSenior }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BookingCharge>> ListForBookingAsync(Guid bookingId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var rows = await connection.QueryAsync<BookingCharge>(new CommandDefinition(
            $"""
            SELECT {SelectColumns} {SelectFrom}
            WHERE bc.booking_id = @bookingId AND bc.status <> 'cancelled'
            ORDER BY bc.created_at, bc.id
            """, new { bookingId, canViewSenior = CanViewSenior }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<BookingChargeableInfo> GetChargeableAsync(Guid branchId, Guid bookingId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var booking = await LoadBookingAsync(connection, null, branchId, bookingId, null, false, ct)
                      ?? throw new ValidationAppException("validation.booking_not_found");
        return Chargeable(booking);
    }

    /// <summary>
    /// سقف التحميل: المتبقي المستحق على الحجز فقط، لا يقل عن صفر — التنفيذ ليس
    /// معيارًا، فيُسدَّد الحجز بالتحميل بكامل مستحقه حتى لو لم يُنفذ بعد، ويقبل
    /// التحميل الجزئي بأي مبلغ أكبر من صفر حتى المتبقي.
    /// </summary>
    private static BookingChargeableInfo Chargeable(LockedBooking booking)
    {
        var paid = Math.Round(booking.DepositAmount + booking.PaidLines, 2,
            MidpointRounding.AwayFromZero);
        var remaining = Math.Round(booking.TotalAmount + booking.SupplementAmount
                                   + booking.ExecutedDueAmount
                                   - booking.DepositAmount
                                   - booking.PaidLines - booking.SettledAmount
                                   + booking.SettlementAdjustmentAmount
                                   - booking.TreatmentAmount
                                   - booking.TransferOutValue, 2,
            MidpointRounding.AwayFromZero);
        var cap = Math.Max(remaining, 0);
        return new BookingChargeableInfo
        {
            BookingId = booking.Id, ExecutedValue = booking.ExecutedValue,
            PaidAmount = paid, RemainingDue = remaining,
            CapAmount = Math.Round(cap, 2, MidpointRounding.AwayFromZero)
        };
    }

    /// <summary>
    /// قراءة الحجز مع مجاميع السقف. عند التعديل يُستبعد مبلغ التحميل نفسه من المسدد.
    /// المنفذ فعلياً فقط دون التحويل الوارد/الصادر — 0315، والمدفوع صافي شامل
    /// تخصيصات الرصيد المدفوع المنقول، والمتبقي بالمعادلة الموحدة.
    /// </summary>
    private static async Task<LockedBooking?> LoadBookingAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid branchId, Guid bookingId, Guid? excludeChargeId,
        bool forUpdate, CancellationToken ct) =>
        await connection.QuerySingleOrDefaultAsync<LockedBooking>(new CommandDefinition($"""
            SELECT b.id AS Id, b.customer_id AS CustomerId, b.doc_no AS DocNo,
                   c.name_ar AS CustomerName, b.total_amount AS TotalAmount,
                   b.deposit_amount AS DepositAmount, b.settled_amount AS SettledAmount,
                   COALESCE((SELECT SUM(refund_amount + revenue_adjustment)
                             FROM customer_account_settlement_lines
                             WHERE booking_id = b.id), 0) AS SettlementAdjustmentAmount,
                   COALESCE((SELECT SUM(amount) FROM booking_session_supplements
                             WHERE booking_id = b.id AND status = 'active'), 0)
                       AS SupplementAmount,
                   b.opening_executed_due_amount AS ExecutedDueAmount,
                   COALESCE((SELECT SUM(bp.amount) FROM booking_payments bp
                             WHERE bp.booking_id = b.id
                               AND (@excludeChargeId::uuid IS NULL
                                    OR bp.booking_charge_id IS NULL
                                    OR bp.booking_charge_id <> @excludeChargeId)), 0)
                       + COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE target_booking_id = b.id AND status = 'active'), 0)
                       - COALESCE((SELECT SUM(paid_amount)
                                   FROM service_transfer_paid_allocations
                                   WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS PaidLines,
                   COALESCE((SELECT SUM(transfer_value)
                             FROM service_transfer_paid_allocations
                             WHERE source_booking_id = b.id AND status = 'active'), 0)
                       AS TransferOutValue,
                   COALESCE((SELECT SUM(ROUND((GREATEST(l.delivered_qty, l.invoiced_qty)
                                                + l.settled_qty)
                                               * l.unit_price, 2))
                             FROM booking_lines l
                             WHERE l.booking_id = b.id), 0)
                       AS ExecutedValue,
                   -- العلاجي محمَّل على الموظف المسؤول أصلاً فلا يدخل سقف
                   -- تحميل آخر على نفس الحجز — 0367.
                   COALESCE((SELECT SUM(total_amount)
                             FROM booking_lines
                             WHERE booking_id = b.id
                               AND operation_type = 'treatment'), 0)
                       AS TreatmentAmount
            FROM bookings b
            JOIN customers c ON c.id = b.customer_id
            WHERE b.id = @bookingId AND b.branch_id = @branchId
              AND b.status IN ('confirmed', 'partially_delivered', 'completed')
              AND b.source <> 'appointment'
            {(forUpdate ? "FOR UPDATE OF b" : "")}
            """, new { branchId, bookingId, excludeChargeId }, tx, cancellationToken: ct));

    private static (string Kind, string? Type, decimal Amount) Normalize(BookingChargeInput input)
    {
        var kind = input.ChargeKind?.Trim().ToLowerInvariant();
        if (kind is not (BookingChargeKinds.Employee or BookingChargeKinds.Account))
            throw new ValidationAppException("validation.required_fields");
        string? type = null;
        if (kind == BookingChargeKinds.Employee)
        {
            type = string.IsNullOrWhiteSpace(input.EmployeeChargeType)
                ? EmployeeChargeTypes.EmployeeSessions
                : input.EmployeeChargeType.Trim().ToLowerInvariant();
            if (!EmployeeChargeTypes.All.Contains(type))
                throw new ValidationAppException("validation.required_fields");
            if (input.EmployeeId is null || input.EmployeeId == Guid.Empty)
                throw new ValidationAppException("validation.required_fields");
        }
        else if (input.DebitAccountId is null || input.DebitAccountId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");

        var amount = Math.Round(input.Amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
            throw new ValidationAppException("validation.booking_charge_amount");
        return (kind, type, amount);
    }

    private static void EnsureWithinCap(decimal amount, BookingChargeableInfo info,
        string? bookingNo = null)
    {
        if (amount > info.CapAmount)
            throw new ValidationAppException("validation.booking_charge_exceeds_due",
                new Dictionary<string, string>
                {
                    ["amount"] = info.CapAmount.ToString("N2"),
                    ["booking"] = bookingNo ?? "—"
                });
    }

    /// <summary>
    /// الحساب المدين: افتراضي نوع حساب الموظف (العلاجي يرجع لجزاءات الموظفين إن لم
    /// يُضبط — نمط meter_adjustment_revenue)، أو الحساب المختار لتحميل الحساب.
    /// الموظف: نشط وفرعه فرع الحجز أو بلا فرع. حساب الأطراف مرفوض مدينًا (قيد بلا طرف).
    /// </summary>
    private static async Task<ResolvedDebit> ResolveDebitAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, BookingChargeInput input, string kind, string? type,
        CancellationToken ct)
    {
        if (kind == BookingChargeKinds.Account)
        {
            var account = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Name,
                bool IsGroup, bool IsActive, string AccountType)>(new CommandDefinition("""
                SELECT id AS Id, name_ar AS Name, is_group AS IsGroup,
                       is_active AS IsActive, account_type AS AccountType
                FROM accounts WHERE id = @id
                """, new { id = input.DebitAccountId }, tx, cancellationToken: ct));
            if (account.Id == Guid.Empty || account.IsGroup || !account.IsActive)
                throw new ValidationAppException("validation.account_not_postable");
            if (account.AccountType is AccountTypes.AssetReceivable
                or AccountTypes.LiabilityPayable)
                throw new ValidationAppException("validation.offset_account_party_required");
            return new ResolvedDebit(account.Id, account.Name, null, null, null);
        }

        var employee = await connection.QuerySingleOrDefaultAsync<(Guid Id, string Name)>(
            new CommandDefinition("""
            SELECT id AS Id, name_ar AS Name FROM employees
            WHERE id = @id AND is_active
              AND ((branch_id IS NULL AND NOT EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = employees.id))
                   OR EXISTS (SELECT 1 FROM employee_branches eb
                        WHERE eb.employee_id = employees.id
                          AND eb.branch_id = @branchId))
            """, new { id = input.EmployeeId, branchId = input.BranchId }, tx,
            cancellationToken: ct));
        if (employee.Id == Guid.Empty)
            throw new ValidationAppException("validation.employee_not_found");

        var accountId = type switch
        {
            EmployeeChargeTypes.EmployeeSessions =>
                await NeedAccountAsync(connection, tx, PostingKeys.EmployeeSessions, ct),
            EmployeeChargeTypes.Penalty =>
                await NeedAccountAsync(connection, tx, PostingKeys.EmployeePenalties, ct),
            _ => await OptionalAccountAsync(connection, tx, PostingKeys.EmployeeTreatment, ct)
                 ?? await NeedAccountAsync(connection, tx, PostingKeys.EmployeePenalties, ct)
        };
        var accountName = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name_ar FROM accounts WHERE id = @id", new { id = accountId }, tx,
            cancellationToken: ct));
        return new ResolvedDebit(accountId, accountName, employee.Id, employee.Name, type);
    }

    private static async Task<Guid?> OptionalAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM posting_defaults WHERE setting_key = @key", new { key }, tx,
            cancellationToken: ct));

    private static async Task<Guid> NeedAccountAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, string key, CancellationToken ct) =>
        await OptionalAccountAsync(connection, tx, key, ct)
        ?? throw new ValidationAppException("validation.posting_account_missing",
            new Dictionary<string, string> { ["key"] = key, ["module"] = "sales" });

    private static string Description(string docNo, string kind, ResolvedDebit debit,
        LockedBooking booking)
    {
        var target = kind == BookingChargeKinds.Employee
            ? $"تحميل على موظف {docNo} — {debit.EmployeeName}"
            : $"تحميل على حساب {docNo} — {debit.AccountName}";
        var text = $"{target} — عميل {booking.CustomerName} — حجز {booking.DocNo}";
        return text.Length <= 500 ? text : text[..500];
    }
}
