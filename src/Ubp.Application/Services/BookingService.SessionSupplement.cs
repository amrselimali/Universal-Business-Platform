using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>
/// «ملحق جلسة» من «الخدمات المحجوزة» — 0374. صلاحية مستقلة
/// SESSION_SUPPLEMENT على شاشة الخدمات المحجوزة وحدها، لا تُمنح لأي دور
/// تلقائيًا ولا تفتح شاشات أخرى؛ تتحكم في ظهور الزر وفي الحفظ خادميًا،
/// وسداد الملحق جزء من الحفظ نفسه فلا يشترط صلاحية تحصيل أخرى.
/// </summary>
public sealed partial class BookingService
{
    public async Task<IReadOnlyList<SupplementOriginalSession>> ListSupplementSessionsAsync(
        ActorContext actor, Guid branchId, Guid lineId, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SessionSupplement, ct: ct);
        BranchScope.Ensure(actor, branchId);
        var sessions = await _bookings.ListSupplementSessionsAsync(lineId, ct);
        return sessions.Where(s => s.BranchId == branchId).ToList();
    }

    public async Task<BookingSessionSupplementResult> CreateSessionSupplementAsync(
        ActorContext actor, BookingSessionSupplementInput input,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Reservations,
            ActionCodes.SessionSupplement, ct: ct);
        BranchScope.Ensure(actor, input.BranchId);
        var sessions = await _bookings.ListSupplementSessionsAsync(input.LineId, ct);
        var original = sessions.FirstOrDefault(
            s => s.ExecutionLineId == input.OriginalExecutionLineId)
            ?? throw new ValidationAppException("validation.supplement_original_not_found");
        if (original.BranchId != input.BranchId)
            throw new ValidationAppException("validation.supplement_original_not_found");
        var settings = await _settings.GetAsync(ct);
        // سيلفي: الدكتور الافتراضي المفروض احتياطيًا إن لم يكن للأصلية منفذ.
        var selfieDefault = settings.IsSelfieItem(original.ItemId, original.ItemCategoryId)
            ? settings.SelfieDefaultEmployeeId
            : null;
        try
        {
            var result = await _bookings.CreateSessionSupplementAsync(input, actor.UserId,
                settings.AllowNegativeStock, selfieDefault, ct);
            BranchScope.Ensure(actor, result.BranchId);
            await _audit.WriteAsync(actor, "booking_session_supplements",
                result.Id.ToString(), "INSERT", null, new
                {
                    result.BookingId, result.LineId, result.ExecutionId,
                    result.ExecutionDocNo, result.Amount, result.ExtraPulses,
                    result.VoucherId, input.Reason
                }, ct);
            return result;
        }
        catch (PostgresException ex) { throw DbErrorMapper.Map(ex); }
    }
}
