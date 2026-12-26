using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>
/// تحصيل قيمة الخدمات المحجوزة من نقطة البيع: يقرأ أرصدة الحجوزات (الإجمالي/المسدد/المستحق)
/// ويُنشئ سند قبض مرحّلًا يخصّص المبالغ على الحجوزات، مع تدقيق ونطاق فرع.
/// </summary>
public sealed class BookingCollectionService
{
    private readonly IBookingCollectionRepository _collections;
    private readonly ITreasuryRepository _treasury;
    private readonly IPartnerRepository _partners;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly IReceiptNotifier _notifier;
    private readonly IShiftGate? _shiftGate;

    public BookingCollectionService(IBookingCollectionRepository collections,
        ITreasuryRepository treasury, IPartnerRepository partners,
        PermissionService permissions, AuditService audit,
        IReceiptNotifier notifier, IShiftGate? shiftGate = null)
    {
        _collections = collections; _treasury = treasury; _partners = partners;
        _permissions = permissions; _audit = audit; _notifier = notifier;
        _shiftGate = shiftGate;
    }

    /// <summary>
    /// هل يوجد شفت مفتوح للفرع؟ تُستخدم قبل فتح نافذة التحصيل لإظهار رسالة
    /// «يجب فتح شفت أولاً» بدلاً من تعليق النافذة بلا بيانات.
    /// </summary>
    public async Task<bool> HasOpenShiftAsync(ActorContext actor, Guid branchId,
        CancellationToken ct = default, bool allowAdminWithoutShift = false)
    {
        // الأدمن يحصّل ويودع دفعة مقدمة غير مخصصة بلا شفت مفتوح، كحجز عرض
        // جديد والزيادة فوق قيمته؛ غير الأدمن يبقى بشرط الشفت — قرار صاحب المشروع.
        if (allowAdminWithoutShift && (actor.IsAdmin || actor.IsSuperAdmin)) return true;
        if (!actor.RequiresShift) return true;
        if (_shiftGate is null) return true;
        return await _shiftGate.HasOpenShiftAsync(actor.UserId, branchId,
            actor.AllowedBranchIds, ct);
    }

    /// <summary>
    /// هل يمكن أخذ دفعة مقدمة بلا خدمة محجوزة؟ فقط داخل شفت دكتور خارجي
    /// والعميل المختار هو العميل المربوط بالشفت — 0112.
    /// </summary>
    public async Task<bool> CanTakeAdvanceAsync(ActorContext actor, Guid branchId,
        Guid customerId, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PosTerminal, ActionCodes.Collect, ct))
            return false;
        if (!actor.CanAccessBranch(branchId) || customerId == Guid.Empty) return false;
        var shift = await _treasury.GetOpenShiftAsync(branchId, ct);
        return shift is { IsExternalDoctor: true } &&
               shift.ExternalDoctorCustomerId == customerId;
    }

    /// <summary>
    /// إنشاء سند قبض دفعة مقدمة (Customer advances) داخل شفت الدكتور الخارجي.
    /// الخزينة هي طريقة الدفع (تُستنتج طريقة الخزينة الافتراضية)، وعمولة التحصيل تُحسب
    /// تلقائيًا من نسبة الخزينة على إجمالي المدفوع وتُسجَّل على السند كما في الإيصال العادي.
    /// </summary>
    public async Task<AdvancePaymentResult> CollectAdvanceAsync(ActorContext actor,
        AdvancePaymentInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.Collect,
            ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (input.Amount <= 0) throw new ValidationAppException("validation.voucher_amount");
        var shift = await _treasury.GetOpenShiftAsync(input.BranchId, ct);
        if (shift is not { IsExternalDoctor: true } ||
            shift.ExternalDoctorCustomerId != input.CustomerId)
            throw new ValidationAppException("validation.external_doctor_advance_not_allowed");
        if (input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var customer = (await _partners.GetAsync(PartnerKind.Customer, input.CustomerId, ct))
                       ?? throw new ValidationAppException("validation.customer_not_found");

        // الخزينة = طريقة الدفع: لا تُطلب طريقة من الشاشة، وتُستنتج الافتراضية إن لم تُحدَّد.
        var treasury = (await _treasury.ListTreasuriesAsync(input.BranchId, ct))
            .FirstOrDefault(t => t.Id == input.TreasuryId)
            ?? throw new ValidationAppException("validation.treasury_not_found");
        if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId
            && !treasury.LinkedBranchIds.Contains(input.BranchId))
            throw new ValidationAppException("validation.treasury_branch_mismatch");

        var methods = await _treasury.ListMethodsAsync(input.TreasuryId, ct);
        var method = (input.TreasuryMethodId == Guid.Empty
                ? null
                : methods.FirstOrDefault(m => m.Id == input.TreasuryMethodId))
            ?? methods.FirstOrDefault(m => m.Code == "DEFAULT")
            ?? methods.FirstOrDefault()
            ?? throw new ValidationAppException("validation.treasury_method_not_found");

        // عمولة العميل المحمَّلة على السند = نسبة الخزينة من إجمالي المدفوع (مثل إيصال POS).
        var fee = TreasuryFeeRules.CollectionFee(input.Amount, treasury.CollectionFeePercent);
        if (fee < 0 || fee >= input.Amount)
            throw new ValidationAppException("validation.invalid_fee");

        var voucherId = Guid.CreateVersion7();
        try
        {
            await _treasury.CreateVoucherAsync(voucherId, new VoucherInput
            {
                VoucherType = VoucherTypes.Receipt, ReceiptType = VoucherReceiptTypes.Advance,
                BranchId = input.BranchId,
                DocDate = DateTime.Today, PartyType = "C", PartyId = input.CustomerId,
                PartyName = customer.NameAr, TreasuryId = input.TreasuryId,
                Notes = string.IsNullOrWhiteSpace(input.Notes)
                    ? "دفعة مقدمة — شفت دكتور خارجى" : input.Notes.Trim(),
                Lines =
                {
                    new VoucherLineInput
                    {
                        TreasuryMethodId = method.Id, Amount = input.Amount, FeeAmount = fee
                    }
                }
            }, actor.UserId, ct);
            await _treasury.SetVoucherShiftAsync(voucherId, shift.Id, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "vouchers", voucherId.ToString(), "INSERT", null,
            new { input.CustomerId, input.Amount, Fee = fee, ShiftId = shift.Id,
                  TreasuryId = input.TreasuryId, TreasuryMethodId = method.Id }, ct);
        return new AdvancePaymentResult
        {
            VoucherId = voucherId, Amount = input.Amount, Fee = fee
        };
    }

    /// <summary>
    /// إيداع «دفعة مقدمة غير مخصصة» مستقل لأي عميل داخل شفت الفرع المفتوح،
    /// بصلاحية إيداع مستقلة — 0358. الأدمن وحده يودع بلا شفت مفتوح فيُسجَّل
    /// السند بلا شفت بفرع وخزينة نقطة البيع الحالية؛ غير الأدمن بشرط الشفت،
    /// وعميلة الدكتور الخارجي بسلوكها المرتبط بشفته في CollectAdvanceAsync.
    /// </summary>
    public async Task<AdvancePaymentResult> CollectUnallocatedAdvanceAsync(
        ActorContext actor, AdvancePaymentInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
            ActionCodes.UnallocatedAdvanceDeposit, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        if (input.Amount <= 0) throw new ValidationAppException("validation.voucher_amount");
        var shift = await _treasury.GetOpenShiftAsync(input.BranchId, ct);
        if (shift is null && !actor.IsAdmin && !actor.IsSuperAdmin)
            throw new ValidationAppException("pos.open_shift_first");
        if (input.TreasuryId == Guid.Empty)
            throw new ValidationAppException("validation.required_fields");
        var customer = (await _partners.GetAsync(PartnerKind.Customer, input.CustomerId, ct))
                       ?? throw new ValidationAppException("validation.customer_not_found");
        var treasury = (await _treasury.ListTreasuriesAsync(input.BranchId, ct))
            .FirstOrDefault(t => t.Id == input.TreasuryId)
            ?? throw new ValidationAppException("validation.treasury_not_found");
        if (!treasury.IsCompanyWide && treasury.BranchId != input.BranchId
            && !treasury.LinkedBranchIds.Contains(input.BranchId))
            throw new ValidationAppException("validation.treasury_branch_mismatch");
        var methods = await _treasury.ListMethodsAsync(input.TreasuryId, ct);
        var method = (input.TreasuryMethodId == Guid.Empty
                ? null
                : methods.FirstOrDefault(m => m.Id == input.TreasuryMethodId))
            ?? methods.FirstOrDefault(m => m.Code == "DEFAULT")
            ?? methods.FirstOrDefault()
            ?? throw new ValidationAppException("validation.treasury_method_not_found");
        var fee = TreasuryFeeRules.CollectionFee(input.Amount, treasury.CollectionFeePercent);
        if (fee < 0 || fee >= input.Amount)
            throw new ValidationAppException("validation.invalid_fee");
        var voucherId = Guid.CreateVersion7();
        AdvancePaymentResult result;
        try
        {
            result = await _collections.CollectUnallocatedAdvanceAsync(voucherId, input,
                shift?.Id, customer.NameAr, method.Id, fee, actor.UserId, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
        await _audit.WriteAsync(actor, "customer_unallocated_advance_movements",
            voucherId.ToString(), "INSERT", null,
            new { input.CustomerId, input.BranchId, input.Amount, Fee = fee,
                  Net = result.Net, ShiftId = shift?.Id, TreasuryId = input.TreasuryId,
                  TreasuryMethodId = method.Id }, ct);
        return result;
    }

    /// <summary>رصيد الدفعة المقدمة غير المخصصة لعميل في فرع واحد — 0358.</summary>
    public async Task<decimal> UnallocatedAdvanceBalanceAsync(ActorContext actor,
        Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        var allowed = await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                          ActionCodes.UnallocatedAdvanceDeposit, ct)
                      || await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                          ActionCodes.UnallocatedAdvanceUse, ct);
        if (!allowed) throw new ForbiddenException();
        // الأدمن/المدير الأعلى يقرأ رصيد فرع الفاتورة حتى لو لم يكن الفرع
        // ضمن فروع حسابه المخصصة؛ العزل بين الفروع يبقى بفرع الاستعلام نفسه،
        // ولا يسقط الرصيد بصمت فيختفي زر السداد من نقطة البيع.
        if (!actor.IsAdmin && !actor.IsSuperAdmin)
            BranchScope.Ensure(actor, branchId);
        return await _collections.UnallocatedAdvanceBalanceAsync(branchId, customerId, ct);
    }

    public async Task<IReadOnlyList<BookingCollectionRow>> ListOutstandingAsync(
        ActorContext actor, Guid branchId, Guid customerId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.Collect,
            ct: ct);
        BranchScope.Ensure(actor, branchId);
        return await _collections.ListOutstandingAsync(branchId, customerId, ct);
    }

    public async Task<BookingCollectionResult> CollectAsync(ActorContext actor,
        BookingCollectionInput input, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal, ActionCodes.Collect,
            ct: ct);
        if (input.UnallocatedAdvanceAmount > 0)
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceDeposit, ct: ct);
        if (input.UnallocatedAdvanceUseAmount > 0)
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceUse, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        var id = Guid.CreateVersion7();
        BookingCollectionResult result;
        try { result = await _collections.CollectAsync(id, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "booking_payments", id.ToString(), "INSERT", null,
            new
            {
                input.CustomerId, result.VoucherNo, result.Total, result.Fee,
                result.UnallocatedAdvanceAmount, result.UnallocatedAdvanceUseAmount,
                Lines = input.Lines.Select(l => new { l.BookingId, l.Amount }).ToArray()
            }, ct);

        if (!input.DraftOnly)
            await _notifier.NotifyAsync(input.BranchId, input.CustomerId,
                result.VoucherNo ?? "", result.Total, result.Total, null, ct);
        return result;
    }
}
