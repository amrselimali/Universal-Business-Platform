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
            SupplierName = "مورد", TotalAmount = 100, Status = OperatingExpenseStatuses.Draft,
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
        Assert.True(rows[1].IsDraft);
        Assert.NotNull(rows[2].JournalEntryId);
    }
}
