using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class AssetService
{
    /// <summary>
    /// كشف متابعة العدّاد: إجماليات بالشهر أو باليوم أو يوم محدد، مع بداية المدة والمستهلك
    /// والتسويات والرصيد، إضافةً إلى الحركات التفصيلية (قراءات + تسويات) داخل الفترة.
    /// </summary>
    public async Task<AssetMeterStatement> MeterStatementAsync(ActorContext actor, Guid assetId,
        string mode, DateTime from, DateTime? to = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Assets, ActionCodes.View, ct: ct);
        var asset = await _assets.GetAsync(assetId, ct) ?? throw new NotFoundAppException();
        EnsureVisible(actor, asset);
        if (!asset.IsMetered)
            throw new ValidationAppException("validation.asset_not_metered");

        mode = MeterStatementModes.IsValid(mode) ? mode : MeterStatementModes.Month;
        var (start, end) = ResolveRange(mode, from, to);

        var readings = await _assets.ListReadingsUpToAsync(assetId, end, ct);
        var adjustments = await _assets.ListAdjustmentsUpToAsync(assetId, end, ct);
        // استهلاك التنفيذات المسودة (لم تُرحَّل) — يظهر مع المرحّل في الكشف — 0221.
        var drafts = await _assets.ListDraftUsagesUpToAsync(assetId, end, ct);

        return new AssetMeterStatement
        {
            AssetId = asset.Id, AssetCode = asset.Code, AssetName = asset.NameAr,
            BranchName = asset.BranchName, BranchId = asset.BranchId, MeterType = asset.MeterType,
            MeterUnitPrice = asset.MeterUnitPrice,
            CurrentValue = asset.CurrentMeterValue, Mode = mode, From = start, To = end,
            Rows = BuildRows(mode, start, end, readings, adjustments, drafts),
            Movements = BuildMovements(start, end, readings, adjustments, drafts)
        };
    }

    /// <summary>إضافة تسوية عدّاد مع تحميل الفرق على موظف/حساب بسعر وحدة وقيدها — 0230.</summary>
    public async Task<AssetMeterAdjustment> AddMeterAdjustmentAsync(ActorContext actor,
        AssetMeterAdjustmentInput input, CancellationToken ct = default)
    {
        await RequireMeterAdjustPermissionAsync(actor, input, ct);
        var asset = await _assets.GetAsync(input.AssetId, ct) ?? throw new NotFoundAppException();
        EnsureVisible(actor, asset);
        if (!asset.IsMetered)
            throw new ValidationAppException("validation.asset_not_metered");
        if (asset.Status == AssetStatuses.Disposed)
            throw new ValidationAppException("validation.asset_disposed");
        if (input.Units == 0)
            throw new ValidationAppException("validation.meter_adjustment_units");

        var note = (input.Note ?? string.Empty).Trim();
        if (note.Length == 0)
            throw new ValidationAppException("validation.meter_adjustment_note");

        // تسوية فرق شفت (0231): تُحمَّل على الموظف بسعر وحدة إلزامي، أو صيانة الجهاز (0309)
        // بلا موظف وتُرحَّل افتراضيًا على حساب إيرادات تسويات عدادات الأجهزة.
        if (input.Source == MeterAdjustmentSources.Shift)
        {
            if (input.ShiftId is null)
                throw new ValidationAppException("validation.required_fields");
            if (input.ChargeType == MeterAdjustmentChargeTypes.Maintenance)
                input.EmployeeId = null;
            else
            {
                if (input.EmployeeId is null)
                    throw new ValidationAppException("validation.required_fields");
                input.ChargeType = MeterAdjustmentChargeTypes.Employee;
            }
        }
        if (input.ChargeType == MeterAdjustmentChargeTypes.Maintenance)
            input.EmployeeId = null;

        if (!MeterAdjustmentChargeTypes.IsValid(input.ChargeType))
            input.ChargeType = MeterAdjustmentChargeTypes.None;
        if (input.ChargeType == MeterAdjustmentChargeTypes.None)
        {
            input.EmployeeId = null;
            input.AccountId = null;
            input.UnitPrice = 0;
        }
        if (input.UnitPrice < 0)
            throw new ValidationAppException("validation.meter_adjustment_price");
        if (input.ChargeType != MeterAdjustmentChargeTypes.None && input.UnitPrice <= 0)
            throw new ValidationAppException("validation.meter_adjustment_price");

        // تحميل فرق العدّاد على موظف محجوب جديد يُرفض؛ القائم على نفس التسوية يبقى (0326).
        if (input.EmployeeId is { } chargedId && chargedId != Guid.Empty)
        {
            var existingIds = input.ShiftId is { } existingShift
                ? (await _assets.ListShiftAdjustmentsAsync(existingShift, input.AssetId, ct))
                    .Select(a => a.EmployeeId).ToHashSet()
                : new HashSet<Guid?>();
            if (!existingIds.Contains(chargedId))
                await EnsureEmployeeVisibleAsync(actor, chargedId, ct);
        }

        input.Note = note.Length > 300 ? note[..300] : note;
        input.AdjustedAt = input.AdjustedAt.Date;

        var adjustment = await _assets.AddAdjustmentAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "asset_meter_adjustments", adjustment.Id.ToString(),
            "INSERT", null, adjustment, ct);
        return adjustment;
    }

    /// <summary>
    /// الحساب الافتراضي لطريقة «صيانة الجهاز»: الحساب المربوط بحساب إيرادات تسويات
    /// عدادات الأجهزة في إعدادات الحسابات، واحتياطيًا إيراد المبيعات كقيد التسوية — 0309.
    /// </summary>
    public async Task<Guid?> MeterMaintenanceDefaultAccountAsync(ActorContext actor,
        CancellationToken ct = default)
    {
        await RequireShiftMeterReadAsync(actor, ct);
        return await _assets.DefaultAccountAsync(PostingKeys.MeterAdjustmentRevenue, ct)
               ?? await _assets.DefaultAccountAsync(PostingKeys.SalesRevenue, ct);
    }

    /// <summary>موظفو فرع الشفت النشطون الخاضعون لإدارة الوقت (قائمة تحميل فرق العدّاد)، بلا شرط حضور/وردية.</summary>
    public async Task<IReadOnlyList<Employee>> ShiftDayEmployeesAsync(ActorContext actor,
        Guid shiftId, CancellationToken ct = default)
    {
        await RequireShiftMeterReadAsync(actor, ct);
        return await _assets.ListShiftDayEmployeesAsync(shiftId, ct);
    }

    /// <summary>تسوية فرق الشفت المسجَّلة لهذا الأصل (لتعبئة نافذة التعديل) — 0231.</summary>
    public async Task<AssetMeterAdjustment?> GetShiftAdjustmentAsync(ActorContext actor,
        Guid shiftId, Guid assetId, CancellationToken ct = default)
    {
        await RequireShiftMeterReadAsync(actor, ct);
        return await _assets.GetShiftAdjustmentAsync(shiftId, assetId, ct);
    }

    /// <summary>تسويات فرق الشفت المسجَّلة لهذا الجهاز (للتعبئة/التعديل) — 0233.</summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> ShiftMeterAdjustmentsAsync(
        ActorContext actor, Guid shiftId, Guid assetId, CancellationToken ct = default)
    {
        await RequireShiftMeterReadAsync(actor, ct);
        return await _assets.ListShiftAdjustmentsAsync(shiftId, assetId, ct);
    }

    /// <summary>
    /// حفظ **توزيع فرق عدّاد الشفت على عدة موظفين** (الكمية فقط، والسعر من ملف الأصل) — 0233.
    /// </summary>
    public async Task<IReadOnlyList<AssetMeterAdjustment>> SaveShiftAllocationsAsync(
        ActorContext actor, ShiftMeterAllocationInput input, CancellationToken ct = default)
    {
        var shiftInput = new AssetMeterAdjustmentInput
        { ShiftId = input.ShiftId, Source = MeterAdjustmentSources.Shift };
        await RequireMeterAdjustPermissionAsync(actor, shiftInput, ct);
        // سطور التوزيع الجديدة على موظف محجوب تُرفض؛ القائمة كما هي تبقى (0326).
        var existingEmployeeIds = (await _assets.ListShiftAdjustmentsAsync(
                input.ShiftId, input.AssetId, ct))
            .Select(a => a.EmployeeId).ToHashSet();
        foreach (var employeeId in input.Allocations
                     .Select(a => a.EmployeeId)
                     .Where(id => id is { } e && e != Guid.Empty)
                     .Select(id => id!.Value).Distinct())
            if (!existingEmployeeIds.Contains(employeeId))
                await EnsureEmployeeVisibleAsync(actor, employeeId, ct);
        var results = await _assets.SaveShiftAllocationsAsync(input, actor.UserId, ct);
        await _audit.WriteAsync(actor, "asset_meter_adjustments", input.ShiftId.ToString(),
            "UPSERT", null,
            new { input.AssetId, Allocations = results.Count, Total = results.Sum(r => r.TotalAmount) },
            ct);
        return results;
    }

    /// <summary>قراءة موظفي الشفت/التسوية القائمة: أصول (عرض) أو شفتات (عرض).</summary>
    private async Task RequireShiftMeterReadAsync(ActorContext actor, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.Assets, ActionCodes.View, ct)
            || await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct))
            return;
        throw new ForbiddenException();
    }

    /// <summary>
    /// حفظ تسوية: صلاحية «إضافة قراءة عدّاد»، أو لتسوية فرق الشفت من تقريره
    /// «تعديل» الشفتات أو الصلاحية المستقلة «تسوية فرق عدّاد الجهاز» (0355)
    /// التي لا تُظهر إدارة الأصول ولا تفتح تعديل الشفت.
    /// </summary>
    private async Task RequireMeterAdjustPermissionAsync(ActorContext actor,
        AssetMeterAdjustmentInput input, CancellationToken ct)
    {
        if (await _permissions.HasAsync(actor, ScreenCodes.Assets, ActionCodes.AddMeterReading, ct))
            return;
        if (input.Source == MeterAdjustmentSources.Shift
            && (await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Edit, ct)
                || await _permissions.HasAsync(actor, ScreenCodes.TreasuryShifts,
                    ActionCodes.MeterDifferenceSettlement, ct)))
            return;
        throw new ForbiddenException();
    }
}
