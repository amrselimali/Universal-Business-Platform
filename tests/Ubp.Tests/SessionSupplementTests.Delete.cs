using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

public sealed partial class SessionSupplementTests
{
    [Fact]
    public async Task Delete_supplement_reverses_it_alone()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("DEL");
        var shift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        var originalLineId = await ExecuteOneAsync(f);
        var result = await _db.BookingService().CreateSessionSupplementAsync(actor,
            Input(f, originalLineId));
        await _db.TreasuryService().CloseShiftAsync(actor, shift.Id);
        await _db.TreasuryService().ReviewShiftAsync(actor, shift.Id);

        var nextShift = await _db.TreasuryService().OpenShiftAsync(actor,
            new ShiftInput { NormalShift = true, BranchId = f.Branch });
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var supplementLineId = await connection.ExecuteScalarAsync<Guid>(
            "SELECT execution_line_id FROM booking_session_supplements WHERE id = @id",
            new { id = result.Id });
        await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = nextShift.Id, EntityType = "booking_execution",
            DocId = result.ExecutionId, LineId = supplementLineId, KeepPayment = true
        });

        Assert.Equal("cancelled", await connection.ExecuteScalarAsync<string>(
            "SELECT status FROM booking_session_supplements WHERE id = @id",
            new { id = result.Id }));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT is_reversed FROM booking_executions WHERE id = @id",
            new { id = result.ExecutionId }));
        // الأصل كما هو والمستحق صفر بلا رصيد للعميلة.
        Assert.Equal(0, (await BalanceAsync(f)).Due);
        Assert.Equal(1, await connection.ExecuteScalarAsync<decimal>(
            "SELECT delivered_qty FROM booking_lines WHERE id = @id", new { id = f.LineId }));
        // إيصال الملحق معكوس بسند عكسي مسودة على الشفت الحالي.
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT is_reversed FROM vouchers WHERE id = @id", new { id = result.VoucherId }));
        Assert.Equal(-50, await connection.ExecuteScalarAsync<decimal>("""
            SELECT total_amount FROM vouchers
            WHERE parent_receipt_id = @id AND receipt_type = 'REVERSAL'
            """, new { id = result.VoucherId }));
        // عكس التنفيذ مسودة بلصاته سالبة على الشفت الحالي.
        Assert.Equal(-50, await connection.ExecuteScalarAsync<decimal>("""
            SELECT el.meter_units FROM booking_execution_lines el
            JOIN booking_executions be ON be.id = el.execution_id
            WHERE be.parent_execution_id = @id AND be.execution_type = 'REVERSAL'
            """, new { id = result.ExecutionId }));
    }

    [Fact]
    public async Task Zero_and_negative_amount_and_pulses_are_rejected()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("REJ");
        var originalLineId = await ExecuteOneAsync(f);
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingService().CreateSessionSupplementAsync(actor,
                Input(f, originalLineId, amount: 0)));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingService().CreateSessionSupplementAsync(actor,
                Input(f, originalLineId, amount: -50)));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingService().CreateSessionSupplementAsync(actor,
                Input(f, originalLineId, pulses: -1)));
        await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.BookingService().CreateSessionSupplementAsync(actor,
                Input(f, originalLineId, pulses: 0)));
    }
}
