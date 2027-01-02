using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>تنفيذ حجز مباشرة من شاشة الحجوزات مع تسجيل وحدات عدّاد الأصل.</summary>
public sealed class BookingExecutionService
{
    private readonly IBookingExecutionRepository _executions;
    private readonly IBranchRepository _branches;
    private readonly ISettingsService _settings;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly BranchLinkGuard? _branchLinks;
    private readonly ITreasuryRepository? _treasury;

    public BookingExecutionService(IBookingExecutionRepository executions,
        IBranchRepository branches,
        ISettingsService settings, PermissionService permissions, AuditService audit,
        SeniorVisibilityGuard? seniorGuard = null, BranchLinkGuard? branchLinks = null,
        ITreasuryRepository? treasury = null)
    {
        _executions = executions; _branches = branches; _settings = settings;
        _permissions = permissions; _audit = audit; _seniorGuard = seniorGuard;
        _branchLinks = branchLinks; _treasury = treasury;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    public async Task<BookingExecutionPreview> GetPreviewAsync(ActorContext actor,
        Guid bookingLineId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations, ActionCodes.Execute, ct: ct);
        var preview = await _executions.GetPreviewAsync(bookingLineId, ct);
        BranchScope.Ensure(actor, preview.BranchId);
        var settings = await _settings.GetAsync(ct);
        preview.UnitsColumnLabel = settings.MeterUnitLabel;
        preview.IsSelfie = settings.IsSelfieItem(preview.ItemId, preview.ItemCategoryId);
        if (!preview.IsSelfie)
        {
            preview.SelfieDefaultEmployeeId = null;
            preview.SelfieDefaultEmployeeName = null;
        }
        return preview;
    }

    /// <summary>جلسات العميل المنفذة برقمه — حركات العميل، بصلاحية عرض الخدمات المحجوزة.</summary>
    public async Task<IReadOnlyList<CustomerExecutionMovement>> ListCustomerExecutionsAsync(
        ActorContext actor, Guid customerId, IReadOnlyCollection<Guid> branchIds,
        int limit = 100, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations, ActionCodes.View, ct: ct);
        return await _executions.ListCustomerExecutionsAsync(customerId,
            BranchScope.Resolve(actor, branchIds.ToArray()), limit, ct);
    }

    public async Task<BookingExecutionResult> ExecuteAsync(ActorContext actor,
        BookingExecutionInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations, ActionCodes.Execute, ct: ct);
        if (input.MissedShiftId is not null)
        {
            // عملية فائتة (0381): اعتماد المراجعة زائد التنفيذ، وسبب إلزامي.
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Approve, ct: ct);
            if (string.IsNullOrWhiteSpace(input.MissedReason))
                throw new ValidationAppException("validation.missed_reason_required");
        }
        // التحصيل مع التنفيذ للعملية الفائتة فقط، بصلاحية تحصيل نقطة
        // البيع زائد اعتماد المراجعة والتنفيذ.
        if (input.CollectionAmount < 0)
            throw new ValidationAppException("validation.voucher_amount");
        if (input.CollectionAmount > 0)
        {
            if (input.MissedShiftId is null || input.CollectionTreasuryId is null
                || input.CollectionTreasuryId == Guid.Empty)
                throw new ValidationAppException("validation.required_fields");
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.Collect, ct: ct);
        }
        // المنفّذ المختار صراحة في الحوار فقط؛ مسؤول الحجز التاريخي لا يُعاد فحصه (0326).
        if (input.EmployeeId is { } executorId && executorId != Guid.Empty)
            await EnsureEmployeeVisibleAsync(actor, executorId, ct);
        var preview = await _executions.GetPreviewAsync(input.BookingLineId, ct);
        BranchScope.Ensure(actor, preview.BranchId);
        var selfieSettings = await _settings.GetAsync(ct);
        preview.IsSelfie = selfieSettings.IsSelfieItem(preview.ItemId, preview.ItemCategoryId);
        // تنفيذ رصيد سيلفي: المنفذ هو الدكتور الافتراضي غير قابل للتعديل.
        if (preview.IsSelfie)
            input.EmployeeId = selfieSettings.SelfieDefaultEmployeeId;
        var direct = ItemExecutionModes.IsDirect(preview.ExecutionMode);
        // الموظف المطلوب للتنفيذ: مَن سجّله الحجز/الموعد (preview) **أو المنفّذ المختار في الحوار**
        // (input.EmployeeId). اختيار منفّذ صالح في شاشة التنفيذ يكفي ولا يُرفض الطلب.
        var hasEmployee = !string.IsNullOrWhiteSpace(preview.EmployeeName) ||
                          input.EmployeeId is not null;
        if (!direct && preview.ItemType == "SERVICE" && !hasEmployee)
            throw new ValidationAppException("validation.execution_employee_required");
        // 0327: المنفّذ/المسؤول يجب أن يكون مرتبطاً بفرع التنفيذ (الأساسي
        // أو إضافي؛ موظف الشركة بلا روابط مقبول في كل الفروع).
        if (_branchLinks is not null)
        {
            await _branchLinks.EnsureEmployeeLinkedAsync(
                input.EmployeeId ?? preview.EmployeeId, preview.BranchId, ct);
        }
        else if (!BookingExecutionRules.EmployeeBelongsToBranch(preview.EmployeeBranchId,
                preview.BranchId))
            throw new ValidationAppException(BookingExecutionRules.BranchMismatchCode);
        if (input.Quantity <= 0 || input.Quantity > preview.RemainingQty)
            throw new ValidationAppException("validation.booking_quantity_exceeds_remaining");

        if (preview.ItemIsMetered && !direct)
        {
            // الأصناف المرتبطة بعدّاد: اختيار الأصل وعدد وحدات أكبر من صفر إجباري، وإلا لا يُقبل التنفيذ.
            if (input.MeteredAssetId is null ||
                preview.MeterAssets.All(a => a.Id != input.MeteredAssetId))
                throw new ValidationAppException("validation.asset_meter_required");
            if (input.MeterUnits <= 0)
                throw new ValidationAppException("validation.meter_units_required");
        }
        else if (!preview.ItemIsMetered && (input.MeteredAssetId is not null || input.MeterUnits > 0))
        {
            throw new ValidationAppException("validation.item_not_metered");
        }

        var settings = await _settings.GetAsync(ct);
        input.UnitsColumnLabel = settings.MeterUnitLabel;

        // 0213: إعداد الفرع — تنفيذ خدمة محجوزة يشترط حجزاً مؤكداً لنفس العميل مع الموظف في نفس اليوم.
        // عند تعطيل الإعداد يبقى السلوك السابق كما هو (تنفيذ بدون هذا الشرط).
        var branch = await _branches.GetAsync(preview.BranchId, ct);
        if (branch is not null &&
            BookingExecutionRules.Applies(branch.RequireConfirmedBookingForExecution,
                preview.ItemType, preview.ExecutionMode))
        {
            var today = BookingExecutionRules.TodayIn(settings.TimeZone, DateTimeOffset.UtcNow);
            // تنفيذ فائت (0381): شرط الحجز المؤكد على يوم الشفت لا يوم التسجيل.
            if (input.MissedShiftId is { } missedId && _treasury is not null
                && await _treasury.GetShiftAsync(missedId, ct) is { } missedShift)
                today = DateOnly.FromDateTime(missedShift.OpenedAt.ToLocalTime().Date);
            var hasConfirmed = await _executions.HasConfirmedBookingTodayAsync(
                preview.CustomerId, preview.AssignedEmployeeId, today, ct);
            if (!hasConfirmed)
                throw new ValidationAppException(BookingExecutionRules.Code);
        }

        try
        {
            var result = await _executions.ExecuteAsync(input, actor.UserId,
                settings.AllowNegativeStock, ct);
            await _audit.WriteAsync(actor, "booking_executions", result.ExecutionId.ToString(),
                "INSERT", null,
                input.MissedShiftId is null ? result
                    : new { result, missedShiftId = input.MissedShiftId,
                            missedReason = input.MissedReason!.Trim() }, ct);
            if (input.MissedShiftId is { } missedShiftId && _treasury is not null)
                await _treasury.RefreshReviewEditSnapshotAsync(missedShiftId,
                    $"إضافة عملية فائتة: {input.MissedReason!.Trim()}", actor.UserId, ct);
            return result;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }
}
