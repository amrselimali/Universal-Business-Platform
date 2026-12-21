using Ubp.Core.Models;
using Ubp.Web.Pages.Expenses;
using Xunit;

namespace Ubp.Tests;

/// <summary>جدول مصروفات تشغيلية واحد: المصروفات ومرتجعات المشتريات معاً مميزة النوع.</summary>
public sealed class OperatingExpensesOneTableTests
{
    [Fact]
    public void Expenses_and_purchase_returns_merge_in_one_date_ordered_list()
    {
        var expense = new OperatingExpense
        {
            Id = Guid.NewGuid(), DocNo = "EXP-1", DocDate = new DateTime(2026, 12, 20),
            SupplierName = "مورد", TotalAmount = 100, PaidAmount = 30,
            Notes = "ملاحظة استلام", Status = OperatingExpenseStatuses.Posted,
            CreatedAt = DateTimeOffset.Parse("2026-12-20T10:00:00Z")
        };
        var purchaseReturn = new PurchaseReturn
        {
            Id = Guid.NewGuid(), DocNo = "PR-1", DocDate = new DateTime(2026, 12, 21),
            SupplierName = "مورد", TotalAmount = 40, Status = PurchaseReturnStatuses.Draft,
            OriginalDocNo = "PINV-1", ReturnMethod = PurchaseReturnMethods.Supplier,
            CreatedAt = DateTimeOffset.Parse("2026-12-21T09:00:00Z")
        };
        var olderExpense = new OperatingExpense
        {
            Id = Guid.NewGuid(), DocNo = "EXP-0", DocDate = new DateTime(2026, 12, 19),
            SupplierName = "مورد", TotalAmount = 50, Status = OperatingExpenseStatuses.Posted,
            JournalEntryId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.Parse("2026-12-19T09:00:00Z")
        };

        var rows = OperatingExpenses.MergeRows(
            new[] { expense, olderExpense }, new[] { purchaseReturn });

        Assert.Equal(new[] { "PR-1", "EXP-1", "EXP-0" }, rows.Select(r => r.DocNo));
        Assert.True(rows[0].IsReturn);
        Assert.Equal("PINV-1", rows[0].Return!.OriginalDocNo);
        Assert.False(rows[1].IsReturn);
        Assert.False(rows[1].IsDraft);
        Assert.Equal(30m, rows[1].PaidAmount);
        Assert.Equal(70m, rows[1].DueAmount);
        Assert.Equal("ملاحظة استلام", rows[1].Notes);
        Assert.Equal(new[] { "EXP-1", "EXP-0" },
            OperatingExpenses.FilterRows(rows, "expense").Select(r => r.DocNo));
        Assert.Equal(new[] { "PR-1" },
            OperatingExpenses.FilterRows(rows, "purchase_return").Select(r => r.DocNo));
        Assert.Equal(3, OperatingExpenses.FilterRows(rows, null).Count);
        var allowed = new[] { new Branch { Id = Guid.NewGuid() } };
        Assert.Equal(allowed[0].Id,
            OperatingExpenses.ChooseBranchId(allowed, Guid.NewGuid()));
        Assert.Equal(allowed[0].Id,
            OperatingExpenses.ChooseBranchId(allowed, allowed[0].Id));
        Assert.Null(OperatingExpenses.ChooseBranchId(
            Array.Empty<Branch>(), Guid.NewGuid()));
        Assert.NotNull(rows[2].JournalEntryId);
    }
}
