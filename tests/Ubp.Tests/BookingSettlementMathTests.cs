using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// حماية من تكرار قيمة التحويل «واردًا» في المسترد: الكمية السالبة تظل ظاهرة
/// في «المستهلك» للعرض فقط، لكن حساب المسترد يستخدم الكمية المستهلكة الموجبة.
/// </summary>
public sealed class BookingSettlementMathTests
{
    [Fact]
    public void Transferred_in_negative_consumed_does_not_increase_the_refund()
    {
        // عميل استلم 2 (مستهلك -2)، دفع 100، سعر خارجي 50.
        Assert.Equal(100, BookingSettlementMath.Refund(100, 50, -2));
        // بلا دفع: لا مسترد.
        Assert.Equal(0, BookingSettlementMath.Refund(0, 50, -2));
    }

    [Fact]
    public void Refundable_consumed_excludes_incoming_transfer_but_keeps_execution()
    {
        // تحويل وارد 2 بلا تنفيذ: لا استهلاك ولا خصم من المسترد.
        Assert.Equal(0, BookingSettlementMath.RefundableConsumed(0, -2, 0));
        Assert.Equal(100, BookingSettlementMath.Refund(100, 50,
            BookingSettlementMath.RefundableConsumed(0, -2, 0)));
        // تحويل وارد 2 ثم تنفيذ 1: الاستهلاك الفعلي 1 فقط.
        Assert.Equal(1, BookingSettlementMath.RefundableConsumed(1, -2, 0));
        Assert.Equal(50, BookingSettlementMath.Refund(100, 50,
            BookingSettlementMath.RefundableConsumed(1, -2, 0)));
        // تحويل صادر 2 + تنفيذ 1 = 3 مستهلك فعليًا.
        Assert.Equal(3, BookingSettlementMath.RefundableConsumed(1, 2, 0));
    }

    [Fact]
    public void Normal_consumption_still_deducts_the_external_value()
    {
        // 200 مدفوع - 2 × 50 مستهلك = 100، كما في اختبار التسوية القائم.
        Assert.Equal(100, BookingSettlementMath.Refund(200, 50, 2));
        Assert.Equal(0, BookingSettlementMath.Refund(100, 50, 2));
    }

    [Fact]
    public void Partial_share_is_proportional_and_full_takes_the_pool()
    {
        // 5×100 مدفوعة بالكامل: مجمع 500 ونصيب جلسة 100 والكل 500.
        var pool = BookingSettlementMath.Pool(500, 100, 0, 0);
        Assert.Equal(500, pool);
        Assert.Equal(100, BookingSettlementMath.Share(pool, 1, 5));
        Assert.Equal(500, BookingSettlementMath.Share(pool, 5, 5));
        // مدفوعة جزئيًا 250: نصيب جلسة 50، وبعد أخذها مجمع الباقي 200.
        Assert.Equal(50, BookingSettlementMath.Share(
            BookingSettlementMath.Pool(250, 100, 0, 0), 1, 5));
        Assert.Equal(200, BookingSettlementMath.Pool(250, 100, 0, 50));
        // منفذ 2 بسعر خارجي 50 ومدفوع 200: مجمع 100 على متبقي 3.
        Assert.Equal(33.33m, BookingSettlementMath.Share(
            BookingSettlementMath.Pool(200, 50, 2, 0), 1, 3));
    }

    [Fact]
    public void Rounding_matches_settlement_rounding()
    {
        Assert.Equal(33.33m, BookingSettlementMath.Refund(100, 10.001m, 6.666m));
    }
}
