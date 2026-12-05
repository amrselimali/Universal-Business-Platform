using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>جزء من ReceiptAndSettlementDeleteTests — تقسيم لسقف 300 سطر (لا تغيير سلوك).</summary>
public sealed partial class ReceiptAndSettlementDeleteTests
{
    [Fact]
    public async Task New_booking_settlement_deletion_removes_the_created_booking()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("S2");
        var settlement = await SettleAsync(f, newBooking: true);
        Assert.NotEqual(Guid.Empty, settlement.NewBookingId);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT count(*)::int FROM bookings WHERE id = @id",
            new { id = settlement.NewBookingId }));

        var result = await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = f.ShiftId, EntityType = "customer_settlement",
            DocId = settlement.SettlementId
        });

        Assert.True(result.DocumentDeleted);
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT count(*)::int FROM bookings WHERE id = @id",
            new { id = settlement.NewBookingId }));
        Assert.Equal(3m, await ScalarAsync<decimal>(
            "SELECT reserved_qty FROM booking_lines WHERE id = @id", new { id = f.LineId }));
    }

    [Fact]
    public async Task Posted_settlement_cannot_be_deleted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("S3");
        var settlement = await SettleAsync(f, newBooking: false);
        Assert.True(await new Ubp.Infrastructure.Repositories.BookingSettlementRepository(_db.Factory)
            .PostAsync(settlement.VoucherId, actor.UserId));

        var error = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
            {
                ShiftId = f.ShiftId, EntityType = "customer_settlement",
                DocId = settlement.SettlementId
            }));
        Assert.Equal("validation.shift_delete_settlement_posted", error.Code);
        Assert.Contains("posted", error.Args["links"]);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT count(*)::int FROM customer_account_settlements WHERE id = @id",
            new { id = settlement.SettlementId }));
    }
}
