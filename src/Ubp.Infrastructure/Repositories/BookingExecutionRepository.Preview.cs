using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

public interface IBookingExecutionRepository
{
    Task<BookingExecutionPreview> GetPreviewAsync(Guid bookingLineId,
        CancellationToken ct = default);
    Task<BookingExecutionResult> ExecuteAsync(BookingExecutionInput input, Guid userId,
        bool allowNegative, CancellationToken ct = default);
    /// <summary>هل يوجد حجز مؤكد لنفس العميل (ومع نفس الموظف عند تحديده) في اليوم المحدد؟ — 0213.</summary>
    Task<bool> HasConfirmedBookingTodayAsync(Guid customerId, Guid? employeeId, DateOnly today,
        CancellationToken ct = default);
    /// <summary>ترحيل تنفيذات الشفت المسودة (الأصلي/العكسي/المعدّل) مع الشفت.</summary>
    Task<int> PostDraftsForShiftAsync(Guid shiftId, Guid userId, bool allowNegative,
        CancellationToken ct = default);
    /// <summary>جلسات عميل منفذة برقمه في الفروع المعروضة — حركات العميل.</summary>
    Task<IReadOnlyList<CustomerExecutionMovement>> ListCustomerExecutionsAsync(Guid customerId,
        IReadOnlyCollection<Guid> branchIds, int limit, CancellationToken ct = default);
}

public sealed partial class BookingExecutionRepository : IBookingExecutionRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;
    public BookingExecutionRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    /// <summary>
    /// 0213: وجود حجز مؤكد لنفس العميل في يوم التنفيذ — يُشترط مع الموظف المسؤول عن التنفيذ إن وُجد.
    /// </summary>
    public async Task<bool> HasConfirmedBookingTodayAsync(Guid customerId, Guid? employeeId,
        DateOnly today, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1
                FROM bookings b
                WHERE b.customer_id = @customerId
                  AND b.status IN ('confirmed', 'partially_delivered')
                  AND b.booking_date = @today
                  AND (CAST(@employeeId AS uuid) IS NULL OR b.assigned_employee_id = @employeeId)
            )
            """, new { customerId, employeeId, today }, cancellationToken: ct));
    }

    public async Task<BookingExecutionPreview> GetPreviewAsync(Guid bookingLineId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var preview = await connection.QuerySingleOrDefaultAsync<BookingExecutionPreview>(
            new CommandDefinition("""
                SELECT b.id AS BookingId, l.id AS BookingLineId, b.doc_no AS BookingNo,
                       b.status AS BookingStatus, b.booking_date AS BookingDate,
                       b.assigned_employee_id AS AssignedEmployeeId,
                       b.branch_id AS BranchId, b.customer_id AS CustomerId,
                       c.name_ar AS CustomerName, l.item_id AS ItemId, i.code AS ItemCode,
                       i.name_ar AS ItemName, i.item_type AS ItemType, l.unit_id AS UnitId,
                       i.execution_mode AS ExecutionMode, i.category_id AS ItemCategoryId,
                       u.name_ar AS UnitName, l.warehouse_id AS WarehouseId,
                       w.name_ar AS WarehouseName, l.quantity AS Quantity,
                       l.delivered_qty AS DeliveredQty, l.cancelled_qty AS CancelledQty,
                       l.reserved_qty AS ReservedQty,
                       GREATEST(l.quantity - l.delivered_qty - l.cancelled_qty, 0) AS RemainingQty,
                       l.unit_price AS UnitPrice,
                       CASE WHEN COALESCE(resp.is_senior_management, bk.is_senior_management,
                                          ap.is_senior_management, false)
                                 AND NOT @canViewSenior
                            THEN 'موظف إدارة عليا'
                            ELSE COALESCE(resp.name_ar, bk.employee_name, ap.employee_name)
                       END AS EmployeeName,
                       COALESCE(resp.id, bk.employee_id, ap.employee_id) AS EmployeeId,
                       COALESCE(resp.branch_id, bk.branch_id, ap.branch_id) AS EmployeeBranchId,
                       i.is_metered AS ItemIsMetered,
                       st.selfie_default_employee_id AS SelfieDefaultEmployeeId,
                       sd.name_ar AS SelfieDefaultEmployeeName
                FROM booking_lines l
                JOIN bookings b ON b.id = l.booking_id
                JOIN customers c ON c.id = b.customer_id
                JOIN items i ON i.id = l.item_id
                JOIN units u ON u.id = l.unit_id
                JOIN warehouses w ON w.id = l.warehouse_id
                LEFT JOIN (SELECT time_zone, selfie_default_employee_id FROM app_settings LIMIT 1) st ON true
                LEFT JOIN employees sd ON sd.id = st.selfie_default_employee_id
                -- (1) المصدر الأساسي: الموظف المسؤول المسجل على الحجز (bookings.assigned_employee_id)
                --     هو الربط المعتمد بين حجز الموعد وتنفيذ الجلسة. أهلية «منفذ الخدمة» والنشاط
                --     يُفحصان عند اختيار الموظف وتأكيد الحجز؛ لا يُعاد اشتراطهما هنا حتى لا يتعطل
                --     تنفيذ حجز مؤكد بسبب تغيير لاحق في أدوار الموظف أو في دوامه.
                LEFT JOIN employees resp ON resp.id = b.assigned_employee_id
                -- (2) حجز مؤكد آخر لنفس العميل مع موظف مسؤول (أي خدمة): يكفي وجود حجز
                --     مؤكد بين الموظف المسؤول والعميل لإتاحة التنفيذ بغض النظر عن الخدمة.
                LEFT JOIN LATERAL (
                    SELECT e2.name_ar AS employee_name, e2.id AS employee_id,
                           e2.is_senior_management,
                           e2.branch_id AS branch_id
                    FROM bookings b2
                    JOIN employees e2 ON e2.id = b2.assigned_employee_id
                    WHERE b2.customer_id = b.customer_id
                      AND b2.status IN ('confirmed', 'partially_delivered')
                      AND b2.assigned_employee_id IS NOT NULL
                    ORDER BY CASE WHEN b2.id = b.id THEN 0 ELSE 1 END,
                             -- نفس فرع التنفيذ أولاً: لا يُربط التنفيذ بموظف فرع آخر (0214).
                             CASE WHEN e2.branch_id = b.branch_id OR e2.branch_id IS NULL
                                  THEN 0 ELSE 1 END,
                             b2.booking_date DESC
                    LIMIT 1
                ) bk ON true
                -- (3) توافق خلفي: موعد العميل (المؤكد أولاً) — بلا قيد على الفرع أو الخدمة،
                --     لأن دوام الموظف قد يُسجَّل على فرع آخر، والمهم ربط العميل بالموظف.
                LEFT JOIN LATERAL (
                    SELECT emp.name_ar AS employee_name, emp.id AS employee_id,
                           emp.is_senior_management,
                           emp.branch_id AS branch_id
                    FROM appointments ap
                    JOIN employees emp ON emp.id = ap.employee_id
                    WHERE ap.customer_id = b.customer_id
                      AND ap.status <> 'cancelled'
                    ORDER BY CASE WHEN ap.booking_id = b.id THEN 0 ELSE 1 END,
                             CASE WHEN emp.branch_id = b.branch_id OR emp.branch_id IS NULL
                                  THEN 0 ELSE 1 END,
                             CASE WHEN ap.status = 'confirmed' THEN 0 ELSE 1 END,
                             CASE WHEN ap.branch_id = b.branch_id THEN 0 ELSE 1 END,
                             CASE WHEN (ap.starts_at AT TIME ZONE COALESCE(st.time_zone, 'UTC'))::date =
                                       COALESCE(b.starts_at::date, b.booking_date) THEN 0 ELSE 1 END,
                             ap.starts_at DESC
                    LIMIT 1
                ) ap ON true
                WHERE l.id = @bookingLineId
                """, new { bookingLineId, canViewSenior = CanViewSenior },
                cancellationToken: ct))
            ?? throw new NotFoundAppException();

        if (preview.ItemIsMetered)
        {
            preview.MeterAssets = (await connection.QueryAsync<ExecutionMeterAsset>(
                new CommandDefinition("""
                    SELECT id AS Id, code AS Code, name_ar AS NameAr, meter_type AS MeterType,
                           current_meter_value AS CurrentMeterValue
                    FROM fixed_assets
                    WHERE is_metered AND status = 'ACTIVE'
                      AND (branch_id IS NULL OR branch_id = @branchId)
                    ORDER BY name_ar
                    """, new { branchId = preview.BranchId }, cancellationToken: ct))).ToList();
        }

        return preview;
    }
}
