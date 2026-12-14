using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// عرض تفاصيل بنود نتيجة الدورة: طبيعة البند القائمة تحسم الاستحقاق/
/// الخصم، والسطور النظامية بلا بند تُصنَّف وتُسمَّى بمفتاح ترجمة،
/// والسطور المعلوماتية لا تدخل عمودي الاستحقاق والخصم.
/// </summary>
public sealed class PayrollResultDetailDisplayTests
{
    [Fact]
    public void Item_nature_decides_earning_or_deduction()
    {
        Assert.Equal(PayrollResultDetailDisplay.Earning,
            PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
            {
                ItemCode = "ALLOWANCE", Amount = 500m,
                ItemNature = PayrollItemNatures.Addition
            }));
        Assert.Equal(PayrollResultDetailDisplay.Deduction,
            PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
            {
                ItemCode = "ABSENCE_DEDUCTION", Amount = 200m,
                ItemNature = PayrollItemNatures.Deduction
            }));
    }

    [Fact]
    public void System_lines_classify_and_have_name_keys()
    {
        Assert.Equal(PayrollResultDetailDisplay.Earning,
            PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
                { ItemCode = "BASIC", Amount = 5000m }));
        Assert.Equal(PayrollResultDetailDisplay.Deduction,
            PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
                { ItemCode = "INCOME_TAX", Amount = 300m }));
        Assert.Equal(PayrollResultDetailDisplay.Info,
            PayrollResultDetailDisplay.KindOf(new PayrollResultDetail
                { ItemCode = "EMPLOYER_COST", Amount = 6000m }));
        Assert.Equal("payroll.runs.detail_basic",
            PayrollResultDetailDisplay.NameKey("BASIC"));
        Assert.Null(PayrollResultDetailDisplay.NameKey("ALLOWANCE"));
    }
}
