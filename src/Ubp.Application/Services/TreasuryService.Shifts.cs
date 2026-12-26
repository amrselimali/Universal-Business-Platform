using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// الشفتات (كل شاشات التطبيق وليس خزينة واحدة): صلاحيات + تحقق + تدقيق.
/// الشفت للفرع، واحدة مفتوحة فقط، ورصيد الافتتاح محسوب غير قابل للتعديل (0074).
/// </summary>
public sealed partial class TreasuryService
{
    public async Task<IReadOnlyList<Shift>> ListShiftsAsync(ActorContext actor, Guid? branchId,
        DateTime? from = null, DateTime? to = null, int limit = 200,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        // إلغاء الفلتر لا يعرض كل الفروع لغير السوبر أدمن — 0096.
        return await _treasury.ListShiftsAsync(BranchScope.Effective(actor, branchId), from, to,
            limit, ct);
    }

    /// <summary>حفظ القراءة الفعلية لعداد جهاز (تُرحَّل من الشفت).</summary>
    public async Task SetMeterReadingAsync(ActorContext actor, Guid assetId, decimal value,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Open, ct: ct);
        if (!await _treasury.SetMeterReadingAsync(assetId, value, actor.UserId, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "fixed_assets", assetId.ToString(), "UPDATE", null,
            new { current_meter_value = value }, ct);
    }

    /// <summary>حفظ ملاحظات الشفت (تظهر في العرض والإغلاق).</summary>
    public async Task SaveNotesAsync(ActorContext actor, Guid shiftId, string? notes,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Open, ct: ct);
        if (!await _treasury.SaveShiftNotesAsync(shiftId, notes?.Trim(), ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "cashier_shifts", shiftId.ToString(), "UPDATE", null,
            new { notes }, ct);
    }

    /// <summary>
    /// حفظ النقد المعدود لخزينة داخل الشفت المفتوح فور الكتابة (مسودة) — 0095.
    /// </summary>
    public async Task SaveCountedCashAsync(ActorContext actor, Guid shiftId, Guid treasuryId,
        decimal countedCash, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Open, ct: ct);
        if (!await _treasury.SaveCashCountAsync(shiftId, treasuryId, countedCash, ct))
            throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "shift_cash_counts", shiftId.ToString(), "UPDATE", null,
            new { treasuryId, countedCash }, ct);
    }

    /// <summary>عدّ النقدية المسجّل لكل خزينة في شفت (مسودة حتى اعتماد المحاسب).</summary>
    public async Task<IReadOnlyList<ShiftCashCount>> ListCashCountsAsync(ActorContext actor,
        Guid shiftId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        return await _treasury.ListCashCountsAsync(shiftId, ct);
    }

    public async Task<Shift?> GetOpenShiftAsync(ActorContext actor, Guid branchId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _treasury.GetOpenShiftAsync(branchId, ct);
    }

    /// <summary>أرصدة فتح الشفت للفرع: كلها محسوبة ويُعرض الرقم إجبارياً بلا تعديل.</summary>
    public async Task<ShiftOpeningBalances> GetOpeningBalancesAsync(ActorContext actor,
        Guid branchId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _treasury.GetShiftOpeningBalancesAsync(branchId, ct);
    }

    public async Task<Shift> OpenShiftAsync(ActorContext actor, ShiftInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Open, ct: ct);
        if (input.BranchId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        BranchScope.Ensure(actor, input.BranchId);
        if (input.NormalShift == input.ExternalDoctorShift)
            throw new ValidationAppException("validation.shift_type_required");
        if (input.ExternalDoctorShift)
        {
            if (input.ExternalDoctorCustomerId is not { } doctorId)
                throw new ValidationAppException("validation.external_doctor_customer_required");
            var doctor = await _partners.GetAsync(PartnerKind.Customer, doctorId, ct)
                         ?? throw new ValidationAppException("validation.customer_not_found");
            if (!doctor.IsActive || !doctor.IsExternalDoctor)
                throw new ValidationAppException("validation.external_doctor_customer_required");
            if (doctor.ScopeType == "BRANCH"
                && !doctor.BranchIds.Contains(input.BranchId)
                && doctor.BranchId != input.BranchId)
                throw new ValidationAppException("validation.customer_branch_not_linked");
        }
        else
        {
            input.ExternalDoctorCustomerId = null;
        }

        var id = Guid.CreateVersion7();
        try
        {
            await _treasury.OpenShiftAsync(id, input, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        var shift = await _treasury.GetShiftAsync(id, ct) ?? throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "cashier_shifts", id.ToString(), "INSERT", null, shift, ct);
        return shift;
    }

    /// <summary>
    /// إغلاق شفت: يُعرض تقرير الشفت أولاً، ثم يُرحّل كل ما سُجّل للمراجعة.
    /// countedCash = null يعني إغلاقاً آلياً (5 صباحاً) بمطابقة المتوقع.
    /// </summary>
    public async Task<Shift> CloseShiftAsync(ActorContext actor, Guid shiftId,
        IReadOnlyList<ShiftCashCountInput>? counts = null,
        ShiftSettlementInput? settlement = null, CancellationToken ct = default)
    {
        await CheckShiftCloseBlockersAsync(actor, shiftId, counts, ct);

        Shift shift;
        try
        {
            shift = await _treasury.CloseShiftAsync(shiftId, counts, settlement, actor.UserId,
                autoClosed: false, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "cashier_shifts", shiftId.ToString(), "UPDATE", null,
            new
            {
                shift.Status, shift.ExpectedCash, shift.CountedCash, shift.Variance,
                shift.ReviewStatus
            }, ct);
        return shift;
    }

    /// <summary>
    /// أسباب رفض الإقفال اليدوي الحمراء مجمعة بسطور، بلا إقفال: تُستدعى
    /// من حوار الإغلاق قبل تنبيه الفروق الأصفر حتى تظهر من أول ضغطة حتى
    /// لو فيه فروق صفراء معاها، ويعيد الإقفال نفسه فحصها قبل التنفيذ.
    /// </summary>
    public async Task CheckShiftCloseBlockersAsync(ActorContext actor, Guid shiftId,
        IReadOnlyList<ShiftCashCountInput>? counts = null,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Close, ct: ct);
        var current = await _treasury.GetShiftAsync(shiftId, ct) ?? throw new NotFoundAppException();
        // كل أسباب رفض الإقفال اليدوي في رسالة واحدة بسطور: دوام اليوم
        // التالي وإدخال النقد/العدادات — لا توقف عند أول سبب.
        var nextDay = await NextDayScheduleBlockAsync(current, ct);
        var missingEntries = current.Status == ShiftStatuses.Open
            ? await _treasury.ListMissingShiftCloseEntriesAsync(shiftId, counts, ct)
            : [];
        if (nextDay is not null && missingEntries.Count > 0)
            throw new ValidationAppException("validation.shift_close_blocked",
                new Dictionary<string, string>
                {
                    ["date"] = nextDay.Value.Date,
                    ["employees"] = string.Join("\n",
                        nextDay.Value.Employees.Select(e => "- " + e)),
                    ["missing"] = string.Join("\n", missingEntries.Select(m => "- " + m))
                });
        if (nextDay is not null)
            throw new ValidationAppException("validation.shift_employees_next_day_schedule",
                new Dictionary<string, string>
                {
                    ["date"] = nextDay.Value.Date,
                    ["employees"] = string.Join("\n",
                        nextDay.Value.Employees.Select(e => "- " + e))
                });
        if (missingEntries.Count > 0)
            throw new ValidationAppException("validation.shift_close_entries_required",
                new Dictionary<string, string>
                {
                    ["missing"] = string.Join("\n", missingEntries.Select(m => "- " + m))
                });
    }

    /// <summary>
    /// شرط إغلاق الشفت: لكل موظف نشط في الفرع خاضع لإدارة الوقت في ملفه
    /// المرتبي موعد أو إجازة تغطي اليوم التالي ليوم فتح الشفت حسب المنطقة
    /// الزمنية للإعدادات. من لا إدارة وقت له لا يمنع الإغلاق.
    /// </summary>
    private async Task<(string Date, IReadOnlyList<string> Employees)?>
        NextDayScheduleBlockAsync(Shift shift, CancellationToken ct)
    {
        if (shift.Status != ShiftStatuses.Open) return null;
        // إعدادا الفرع: العام (0329) مفعّل = الشرط دائماً كما كان ويغلب؛
        // العام مطفأ والمسائي فقط (0356) مفعّل = الشرط فقط لو محاولة
        // الإقفال اليدوي بعد 18:00 بتوقيت القاهرة (18:00 بالضبط لا تشترط)؛
        // الاثنان مطفآن = لا شرط. الإقفال الآلي لا يمر بهذا الشرط أصلاً.
        var scheduleSettings = await _treasury.BranchNextDayScheduleSettingsAsync(
            shift.BranchId, ct);
        if (!BranchShiftCloseScheduleRules.IsRequired(scheduleSettings.Always,
                scheduleSettings.EveningOnly, DateTimeOffset.UtcNow))
            return null;
        var localOpened = _formatter.ToUserTime(shift.OpenedAt);
        // اليوم التالي ليوم الفتح، ولا يقل عن يوم غد حتى لا يُغلق شفت قديم
        // بناءً على مواعيد يومٍ مضى.
        var openedNext = localOpened.Date.AddDays(1);
        var tomorrow = _formatter.ToUserTime(DateTimeOffset.UtcNow).Date.AddDays(1);
        var targetDate = openedNext > tomorrow ? openedNext : tomorrow;
        var offset = _formatter.Zone.GetUtcOffset(targetDate);
        var from = new DateTimeOffset(DateTime.SpecifyKind(targetDate, DateTimeKind.Unspecified),
            offset).ToUniversalTime();
        var to = from.AddDays(1);
        var missing = await _treasury.ListEmployeesWithoutDayScheduleAsync(shift.BranchId,
            from, to, ct);
        return missing.Count > 0
            ? (targetDate.ToString("yyyy-MM-dd"), missing)
            : null;
    }

    /// <summary>إغلاق آلي لكل شفت تجاوزت الخامسة صباحاً (يستدعيه العامل الخلفي).</summary>
    public async Task<int> AutoCloseAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        var due = await _treasury.ListShiftsDueForAutoCloseAsync(cutoff, ct);
        var closed = 0;
        foreach (var shift in due)
        {
            try
            {
                await _treasury.CloseShiftAsync(shift.Id, counts: null,
                    new ShiftSettlementInput { Mode = ShiftSettlementModes.Doctor },
                    shift.UserId, autoClosed: true, ct);
                closed++;
            }
            catch (AppException)
            {
                // شفت تغيّرت حالتها بين القراءة والإغلاق — تُترك للدورة التالية.
            }
        }
        return closed;
    }

    public async Task SaveDenominationsAsync(ActorContext actor, Guid shiftId,
        IReadOnlyList<ShiftDenominationInput> denominations, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Open, ct: ct);
        await _treasury.SaveDenominationsAsync(shiftId, denominations, ct);
        await _audit.WriteAsync(actor, "shift_denominations", shiftId.ToString(), "UPDATE", null,
            denominations, ct);
    }

    public async Task<IReadOnlyList<ShiftDenomination>> ListDenominationsAsync(ActorContext actor,
        Guid shiftId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.View, ct: ct);
        return await _treasury.ListDenominationsAsync(shiftId, ct);
    }

    /// <summary>
    /// شبكة أمان/إصلاح: ترحيل المسودات المتبقية على شفتات الفرع التي **تم اعتماد مراجعتها**
    /// (مثل بيانات قديمة لم تُرحَّل بسبب خلل سابق) — يُعيد عدد السندات التي رُحّلت — 0221.
    /// </summary>
    public async Task<int> PostLeftoverDraftsAsync(ActorContext actor, Guid branchId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Approve,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        var posted = await _treasury.PostLeftoverDraftsAsync(branchId, actor.UserId, ct);
        await _audit.WriteAsync(actor, "cashier_shifts", branchId.ToString(), "UPDATE", null,
            new { action = "post_leftover_drafts", posted }, ct);
        return posted;
    }

    /// <summary>إعادة فتح شفت مغلقة بسبب موثّق وعكس قيد فرقها.</summary>
    public async Task<Shift> ReopenShiftAsync(ActorContext actor, Guid shiftId, string reason,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts, ActionCodes.Reopen,
            ct: ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationAppException("validation.shift_reason_required");

        Shift shift;
        try
        {
            shift = await _treasury.ReopenShiftAsync(shiftId, reason, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "cashier_shifts", shiftId.ToString(), "UPDATE",
            new { status = ShiftStatuses.Closed }, new { shift.Status, reason }, ct);
        return shift;
    }
}

