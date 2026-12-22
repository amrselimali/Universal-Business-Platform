using Dapper;
using Npgsql;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0346: عروض أرصدة الحجوزات تجمّع لكل حجز على حدة (LATERAL) حتى يدخل
/// فلتر الحجز/العميل/الفرع أولاً بدل حساب كل الحجوزات في كل قراءة،
/// بنفس الأعمدة والمعادلات. يحرس التعريف والفهارس من الرجوع للتجميع الكلي.
/// </summary>
public sealed class BookingBalanceViewsScopedTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public BookingBalanceViewsScopedTests(TestDb db) => _db = db;

    [Fact]
    public async Task Balance_views_aggregate_per_booking_with_supporting_indexes()
    {
        await using var connection = new NpgsqlConnection(TestDb.AdminConnection);
        await connection.OpenAsync();

        var definitions = (await connection.QueryAsync<(string View, string Definition)>("""
            SELECT viewname AS View, definition AS Definition
            FROM pg_views
            WHERE viewname IN ('v_customer_booking_balances', 'v_customer_line_paid')
            """)).ToDictionary(r => r.View, r => r.Definition);

        Assert.Equal(2, definitions.Count);
        Assert.Contains("LATERAL", definitions["v_customer_booking_balances"],
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LATERAL", definitions["v_customer_line_paid"],
            StringComparison.OrdinalIgnoreCase);

        var indexes = (await connection.QueryAsync<string>("""
            SELECT indexname FROM pg_indexes
            WHERE indexname IN ('ix_booking_lines_booking', 'ix_bookings_branch_date')
            """)).ToHashSet();
        Assert.Equal(2, indexes.Count);

        // العرضان قابلان للقراءة بنطاق حجز/عميل واحد دون خطأ.
        _ = await connection.QueryAsync(
            "SELECT * FROM v_customer_booking_balances WHERE customer_id = @id",
            new { id = Guid.Empty });
        _ = await connection.QueryAsync(
            "SELECT * FROM v_customer_line_paid WHERE branch_id = @id",
            new { id = Guid.Empty });
    }
}
