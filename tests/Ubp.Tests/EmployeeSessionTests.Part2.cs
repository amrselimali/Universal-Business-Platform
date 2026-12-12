using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Xunit;

namespace Ubp.Tests;

/// <summary>سيناريوهات جلسة الموظف: تعديل/حذف بيانات الشفت والقيود — الجزء الثاني.</summary>
public sealed partial class EmployeeSessionTests
{
    [Fact]
    public async Task Shift_edit_updates_draft_session_and_its_entry()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("4");
        var session = await CreateSessionAsync(f, quantity: 2);

        var outcome = await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id, Field = "quantity", NewValue = "4"
        });
        Assert.True(outcome.Applied);

        var updated = await _db.EmployeeSessionRepo.GetAsync(session.Id);
        Assert.Equal(4m, updated!.Quantity);
        Assert.Equal(800m, updated.TotalAmount);

        await using (var connection = new NpgsqlConnection(TestDb.AdminConnection))
        {
            await connection.OpenAsync();
            var total = await connection.ExecuteScalarAsync<decimal>(
                "SELECT total_debit FROM journal_entries " +
                "WHERE source_type = 'employee_session' AND source_id = @id",
                new { id = session.Id });
            Assert.Equal(800m, total);
        }

        // تعديل المسودة لا يُنشئ قيد فرق؛ الترحيل عند الاعتماد بالقيمة الجديدة.
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(800m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));
    }

    [Fact]
    public async Task Shift_edit_of_posted_session_posts_difference_entry()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("5");
        var session = await CreateSessionAsync(f, quantity: 2);
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(400m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));

        // إعادة الفتح تسمح بتعديل مستند مُرحَّل بقيد فرق (نفس سلوك باقي المستندات).
        await _db.TreasuryService().ReopenShiftAsync(actor, f.ShiftId, "تصحيح جلسة");
        await _db.ShiftEdit().ApplyAsync(actor, new ShiftLineEditInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id, Field = "unit_price", NewValue = "250"
        });

        var updated = await _db.EmployeeSessionRepo.GetAsync(session.Id);
        Assert.Equal(500m, updated!.TotalAmount);
        // الأستاذ لم يتغير بعد (قيد الفرق مسودة على الشفت المفتوح).
        Assert.Equal(400m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));

        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);
        Assert.Equal(500m, await GlDebitAsync(f.Chart["1150"].Id, f.Branch));
    }

    [Fact]
    public async Task Deleting_draft_session_removes_document_and_entry()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("6");
        var session = await CreateSessionAsync(f, quantity: 2);

        var result = await _db.ShiftEdit().DeleteAsync(actor, new ShiftLineDeleteInput
        {
            ShiftId = f.ShiftId, EntityType = "employee_session", DocId = session.Id,
            LineId = session.Id
        });
        Assert.True(result.Deleted);
        Assert.True(result.DocumentDeleted);

        Assert.Null(await _db.EmployeeSessionRepo.GetAsync(session.Id));
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();
        var entries = await connection.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM journal_entries " +
            "WHERE source_type = 'employee_session' AND source_id = @id",
            new { id = session.Id });
        Assert.Equal(0, entries);
    }

    [Fact]
    public async Task Posted_session_cannot_be_deleted()
    {
        var actor = await _db.AdminActorAsync();
        var f = await SetupAsync("7");
        var session = await CreateSessionAsync(f, quantity: 2);
        await CloseShiftAsync(f);
        await _db.TreasuryService().ReviewShiftAsync(actor, f.ShiftId);

        var ex = await Assert.ThrowsAsync<ValidationAppException>(() =>
            _db.EmployeeSessionRepo.DeleteAsync(session.Id, actor.UserId));
        Assert.Equal("validation.shift_delete_not_draft", ex.Code);
    }
}
