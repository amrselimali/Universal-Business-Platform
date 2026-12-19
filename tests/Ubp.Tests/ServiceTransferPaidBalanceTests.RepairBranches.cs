using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Xunit;

namespace Ubp.Tests;

/// <summary>إصلاح الحالات القديمة لكل الفروع المصرّح بها دون خلط شفتاتها — 0315.</summary>
public sealed partial class ServiceTransferPaidBalanceTests
{
    [Fact]
    public async Task Legacy_repair_all_authorized_branches_keeps_each_current_shift()
    {
        var actor = await _db.AdminActorAsync();
        var first = await SetupAsync("REPBR1", deposit: 500);
        var second = await SetupAsync("REPBR2", deposit: 500);
        var cases = new List<(Fixture Fixture, ServiceTransfer Draft, Guid CurrentShiftId)>();
        foreach (var fixture in new[] { first, second })
        {
            var draft = await TransferAsync(fixture, fixture.From.Id, fixture.To.Id,
                fixture.BookingLineId, 2);
            var posted = await _db.ServiceTransferRepo.PostAsync(draft.Id, actor.UserId);
            await MakeLegacyAsync(draft.Id);
            await MakeLegacyJournalAsync(fixture, posted.JournalEntryId!.Value);
            await CloseAndReviewAsync(fixture);
            var current = await _db.TreasuryService().OpenShiftAsync(actor,
                new ShiftInput { NormalShift = true, BranchId = fixture.Branch });
            cases.Add((fixture, draft, current.Id));
        }

        var preview = await _db.ServiceTransfers().PreviewRepairAsync(actor, null);
        var rows = preview.Where(r => cases.Any(c => c.Draft.Id == r.TransferId)).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.IsEligible));
        Assert.Equal(cases.Select(c => c.Fixture.Branch).Order(),
            rows.Select(r => r.BranchId).Order());
        Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r.BranchName)));

        var restricted = await RepairActorAsync(first, second);
        var restrictedPreview = await _db.ServiceTransfers()
            .PreviewRepairAsync(restricted, null);
        Assert.Contains(restrictedPreview, r => r.TransferId == cases[0].Draft.Id);
        Assert.DoesNotContain(restrictedPreview, r => r.TransferId == cases[1].Draft.Id);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            _db.ServiceTransfers().PreviewRepairAsync(restricted, second.Branch));

        var result = await _db.ServiceTransfers().ApplyRepairAsync(actor, null,
            cases.Select(c => c.Draft.Id).ToList());
        Assert.Equal(2, result.RepairedTransfers);
        foreach (var (fixture, draft, currentShiftId) in cases)
        {
            var correctionId = await ScalarAsync<Guid>(
                "SELECT correction_journal_entry_id FROM service_transfer_paid_allocations a " +
                "JOIN service_transfer_lines l ON l.id = a.transfer_line_id " +
                "WHERE l.transfer_id = @id", new { id = draft.Id });
            Assert.Equal(fixture.Branch, await ScalarAsync<Guid>(
                "SELECT branch_id FROM journal_entries WHERE id = @id",
                new { id = correctionId }));
            Assert.Equal(currentShiftId, await ScalarAsync<Guid?>(
                "SELECT shift_id FROM journal_entries WHERE id = @id",
                new { id = correctionId }));
            var report = await _db.TreasuryService()
                .GetShiftReportAsync(actor, currentShiftId);
            var correction = Assert.Single(report.Lines,
                l => l.Source == "تصحيح تحويل خدمات قديم");
            Assert.Contains(draft.DocNo!, correction.ItemName);
            Assert.Equal(0m, correction.Collected);
            Assert.Equal(0m, correction.Revenue);
            Assert.Equal(0m, correction.Quantity);
        }
    }

    private async Task<ActorContext> RepairActorAsync(Fixture entitled, Fixture other)
    {
        var userId = await _db.CreateUserAsync("tp-repair-branch", "Test-User!2026",
            new[] { entitled.Branch });
        await using var connection = await _db.Factory.OpenAsync();
        var roleId = await connection.ExecuteScalarAsync<Guid>(
            "INSERT INTO roles (code, name_ar) VALUES ('TP-REPAIR-BR', 'TP-REPAIR-BR') " +
            "RETURNING id");
        await connection.ExecuteAsync(
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new { userId, roleId });
        await connection.ExecuteAsync("""
            INSERT INTO role_permissions (role_id, screen_code, action_code, is_allowed, scope)
            VALUES (@roleId, @screen, @action, true, 1)
            """, new
        {
            roleId,
            screen = ScreenCodes.SalesSettlements,
            action = ActionCodes.RepairServiceTransfers
        });
        return new ActorContext
        {
            UserId = userId, Username = "tp-repair-branch", IsAdmin = false,
            IsSuperAdmin = false, CurrentBranchId = entitled.Branch,
            AllowedBranchIds = new[] { entitled.Branch, other.Branch },
            AllBranchIds = new[] { entitled.Branch }
        };
    }
}
