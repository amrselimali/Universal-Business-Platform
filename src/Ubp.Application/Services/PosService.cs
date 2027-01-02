using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

/// <summary>نقطة البيع: حجز منتجات + تحصيل اختياري في معاملة واحدة؛ لا مواعيد.</summary>
public sealed class PosService
{
    private readonly IPosRepository _pos;
    private readonly ITreasuryRepository _treasury;
    private readonly ISettingsService _settings;
    private readonly PermissionService _permissions;
    private readonly AuditService _audit;
    private readonly IReceiptNotifier _notifier;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly BranchLinkGuard? _branchLinks;

    public PosService(IPosRepository pos, ITreasuryRepository treasury,
        ISettingsService settings, PermissionService permissions,
        AuditService audit, IReceiptNotifier notifier,
        SeniorVisibilityGuard? seniorGuard = null, BranchLinkGuard? branchLinks = null)
    {
        _pos = pos; _treasury = treasury; _settings = settings; _permissions = permissions;
        _audit = audit; _notifier = notifier; _seniorGuard = seniorGuard; _branchLinks = branchLinks;
    }

    /// <summary>حارس الإدارة العليا (0326): اختيار موظف محجوب مباشرة يُرفض كأنه غير موجود.</summary>
    private async Task EnsureEmployeeVisibleAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct)
    {
        if (_seniorGuard is not null)
            await _seniorGuard.EnsureVisibleAsync(actor, employeeId, ct: ct);
    }

    public async Task<PosReceipt> CheckoutAsync(ActorContext actor, PosCheckoutInput input,
        CancellationToken ct = default)
    {
        if (input.MissedShiftId is not null)
        {
            // عملية فائتة (0381): اعتماد المراجعة زائد إتمام البيع، وسبب
            // إلزامي، ولا مسودة — القيود مسودة مربوطة بالشفت أصلًا.
            await _permissions.RequireAsync(actor, ScreenCodes.TreasuryShifts,
                ActionCodes.Approve, ct: ct);
            if (string.IsNullOrWhiteSpace(input.MissedReason))
                throw new ValidationAppException("validation.missed_reason_required");
            input.DraftOnly = false;
        }
        await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
            input.DraftOnly ? ActionCodes.SaveDraft : ActionCodes.Checkout, ct: ct);
        if (input.UnallocatedAdvanceAmount > 0)
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceDeposit, ct: ct);
        if (input.UnallocatedAdvanceUseAmount > 0)
            await _permissions.RequireAsync(actor, ScreenCodes.PosTerminal,
                ActionCodes.UnallocatedAdvanceUse, ct: ct);

        // تاريخ نهاية العرض: افتراضي 6 أشهر، ويُرفض التاريخ الماضي.
        input.ExpiresAt ??= DateTimeOffset.UtcNow.AddMonths(6);
        if (input.ExpiresAt.Value.UtcDateTime.Date < DateTimeOffset.UtcNow.Date)
            throw new ValidationAppException("validation.booking_expiry_invalid");

        var settings = await _settings.GetAsync(ct);
        BranchScope.Ensure(actor, input.BranchId);
        foreach (var employeeId in input.Lines
                     .Select(l => l.EmployeeId)
                     .Where(id => id is { } e && e != Guid.Empty)
                     .Select(id => id!.Value).Distinct())
        {
            await EnsureEmployeeVisibleAsync(actor, employeeId, ct);
            if (_branchLinks is not null)
                await _branchLinks.EnsureEmployeeLinkedAsync(employeeId, input.BranchId, ct);
        }
        PosReceipt receipt;
        try
        {
            receipt = await _pos.CheckoutAsync(input, actor.UserId, settings.ReserveStockOnBooking,
                settings.AllowNegativeStock, ct);
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        await _audit.WriteAsync(actor, "bookings", receipt.BookingId.ToString(), "INSERT", null,
            new
            {
                receipt.BookingNo, receipt.ExpiresAt, receipt.Total, receipt.Paid,
                receipt.UnallocatedAdvanceAmount, receipt.UnallocatedAdvanceUseAmount,
                receipt.Executed,
                Vouchers = receipt.Vouchers.Select(v => v.VoucherNo).ToArray(),
                missedShiftId = input.MissedShiftId,
                missedReason = input.MissedReason?.Trim()
            }, ct);
        if (input.MissedShiftId is { } missedShiftId)
            await _treasury.RefreshReviewEditSnapshotAsync(missedShiftId,
                $"إضافة عملية فائتة: {input.MissedReason!.Trim()}", actor.UserId, ct);

        // إشعار العميل بالإيصال (واتساب) عند وجود مبلغ محصّل — لا للفائتة.
        if (receipt.Paid > 0 && input.MissedShiftId is null)
            await _notifier.NotifyAsync(input.BranchId, input.CustomerId, receipt.BookingNo ?? "",
                receipt.Total + receipt.FeeTotal, receipt.Paid,
                Math.Max(receipt.Total + receipt.FeeTotal - receipt.Paid, 0), ct);

        return receipt;
    }

    public async Task<IReadOnlyList<CommercialDocument>> ListReceiptsAsync(ActorContext actor,
        Guid? branchId, DateTime? from, DateTime? to, int limit = 200, string? search = null,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosReceipts, ActionCodes.View, ct: ct);
        // لا يبقى الفلتر فارغًا لغير السوبر أدمن (إلغاء الفلتر لا يعرض كل الفروع) — 0096.
        return await _pos.ListReceiptsAsync(BranchScope.Effective(actor, branchId), from, to,
            limit, search, ct);
    }

    /// <summary>صفحة إيصالات من الخادم بنفس مجموعة الشاشة وسقفها (0347).</summary>
    public async Task<PagedResult<CommercialDocument>> ListReceiptsPageAsync(
        ActorContext actor, Guid? branchId, DateTime? from, DateTime? to,
        string? search, int page, int pageSize, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosReceipts, ActionCodes.View, ct: ct);
        return await _pos.ListReceiptsPageAsync(
            BranchScope.Effective(actor, branchId), from, to, search, page, pageSize, ct);
    }

    /// <summary>تعديل إيصال POS مسودة داخل الشفت المفتوح (عكسي + معدّل).</summary>
    public async Task<Voucher> EditReceiptAsync(ActorContext actor, ReceiptEditInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosReceipts, ActionCodes.EditReceipt,
            ct: ct);
        var head = await _pos.GetReceiptHeaderAsync(input.VoucherId, ct);
        if (head.CustomerId is null) throw new NotFoundAppException();
        BranchScope.Ensure(actor, head.BranchId);
        ReceiptEditResult result;
        try { result = await _pos.EditReceiptAsync(input.VoucherId, input, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        if (result.NeedsImmediatePosting)
        {
            if (result.ReversalCreated)
                await _treasury.PostVoucherAsync(result.ReversalId, actor.UserId, ct);
            await _treasury.PostVoucherAsync(result.AdjustedId, actor.UserId, ct);
        }

        await _audit.WriteAsync(actor, "vouchers", input.VoucherId.ToString(), "UPDATE",
            new { status = VoucherStatuses.Posted, head.Total },
            new { status = VoucherStatuses.Reversed, result.AdjustedId, result.ReversalId,
                  input.Amount, input.FeeAmount, input.CustomerId, input.TreasuryId }, ct);
        return await _pos.GetReceiptDetailAsync(result.AdjustedId, ct)
               ?? throw new NotFoundAppException();
    }

    /// <summary>
    /// حذف إيصال قبض من شاشة إيصالات POS: المسودة تُحذف فعليًا، والمُرحّل يُعكس بإيصال
    /// عكسي سالب (ويُرحَّل فورًا إن لم يوجد شفت) مع إزالة مدفوعات الحجز.
    /// </summary>
    public async Task<MutationOutcome> DeleteReceiptAsync(ActorContext actor, Guid voucherId,
        CancellationToken ct = default)
    {
        var allowed = await _permissions.HasAsync(actor, ScreenCodes.PosReceipts,
                          ActionCodes.Delete, ct)
                      || await _permissions.HasAsync(actor, ScreenCodes.PosReceipts,
                          ActionCodes.EditReceipt, ct);
        if (!allowed) throw new ForbiddenException();

        var head = await _pos.GetReceiptHeaderAsync(voucherId, ct);
        if (head.CustomerId is null) throw new NotFoundAppException();
        BranchScope.Ensure(actor, head.BranchId);

        ReceiptDeleteResult result;
        try { result = await _pos.DeleteReceiptAsync(voucherId, actor.UserId, ct); }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }

        if (result.ReversalId is { } reversalId && result.NeedsImmediatePosting)
            await _treasury.PostVoucherAsync(reversalId, actor.UserId, ct);

        await _audit.WriteAsync(actor, "vouchers", voucherId.ToString(), "DELETE",
            new { head.DocNo, head.Total }, new { result.Deleted, result.ReversalId }, ct);
        return new MutationOutcome(result.Deleted, false,
            result.Deleted ? "pos.receipt_deleted" : "pos.receipt_reversed");
    }

    /// <summary>إعادة إرسال إيصال قبض إلى العميل عبر واتساب (من شاشة إيصالات POS).</summary>
    public async Task<bool> SendReceiptWhatsAppAsync(ActorContext actor, Guid voucherId,
        CancellationToken ct = default)
    {
        var allowed = await _permissions.HasAsync(actor, ScreenCodes.PosTerminal,
                          ActionCodes.SendWhatsApp, ct)
                      || await _permissions.HasAsync(actor, ScreenCodes.PosReceipts,
                          ActionCodes.View, ct);
        if (!allowed) throw new ForbiddenException();

        var head = await _pos.GetReceiptHeaderAsync(voucherId, ct);
        if (head.CustomerId is null || string.IsNullOrWhiteSpace(head.DocNo))
            throw new NotFoundAppException();
        BranchScope.Ensure(actor, head.BranchId);

        var sent = await _notifier.NotifyAsync(head.BranchId, head.CustomerId.Value, head.DocNo,
            head.Total, head.Total, null, ct);
        await _audit.WriteAsync(actor, "message_outbox", voucherId.ToString(), "INSERT", null,
            new { Channel = MessageChannels.WhatsApp, head.DocNo, Sent = sent }, ct);
        return sent;
    }

    /// <summary>تفاصيل إيصال قبض لعرضه من شاشة إيصالات POS.</summary>
    public async Task<Voucher> GetReceiptAsync(ActorContext actor, Guid voucherId,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.PosReceipts, ActionCodes.View, ct: ct);
        var voucher = await _pos.GetReceiptDetailAsync(voucherId, ct)
                      ?? throw new NotFoundAppException();
        BranchScope.Ensure(actor, voucher.BranchId);
        return voucher;
    }
}
