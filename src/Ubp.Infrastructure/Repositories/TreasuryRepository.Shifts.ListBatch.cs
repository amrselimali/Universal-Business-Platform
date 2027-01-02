using Dapper;
using Npgsql;
using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// تحميل تفاصيل قائمة الشفتات دفعة واحدة (أداء 0347): نفس القيم والترتيب
/// اللذين كان MaterializeAsync يجلبهما بثلاثة استعلامات لكل شفت، لكن
/// بثلاثة استعلامات للقائمة كلها مهما كان عدد الشفتات المعروضة.
/// </summary>
public sealed partial class TreasuryRepository
{
    private sealed class ShiftDenominationRow
    {
        public Guid ShiftId { get; set; }
        public Guid Id { get; set; }
        public decimal Denomination { get; set; }
        public int Count { get; set; }
    }

    private sealed class ShiftTreasuryBalanceRow
    {
        public Guid ShiftId { get; set; }
        public Guid TreasuryId { get; set; }
        public string Code { get; set; } = "";
        public string NameAr { get; set; } = "";
        public decimal Balance { get; set; }
    }

    private sealed class ShiftMeterBalanceRow
    {
        public Guid ShiftId { get; set; }
        public Guid AssetId { get; set; }
        public string Code { get; set; } = "";
        public string NameAr { get; set; } = "";
        public decimal Value { get; set; }
    }

    private static async Task<List<Shift>> MaterializeManyAsync(
        NpgsqlConnection connection, List<ShiftRow> rows, CancellationToken ct)
    {
        var shifts = rows.Select(Map).ToList();
        if (shifts.Count == 0) return shifts;
        var ids = shifts.Select(s => s.Id).ToArray();

        var denominations = await connection.QueryAsync<ShiftDenominationRow>(
            new CommandDefinition("""
            SELECT shift_id AS ShiftId, id AS Id, denomination AS Denomination,
                   count AS Count
            FROM shift_denominations WHERE shift_id = ANY(@ids)
            ORDER BY denomination DESC
            """, new { ids }, cancellationToken: ct));
        var denominationsByShift = denominations
            .GroupBy(d => d.ShiftId)
            .ToDictionary(g => g.Key, g => g.Select(d => new ShiftDenomination
            {
                Id = d.Id, Denomination = d.Denomination, Count = d.Count
            }).ToList());

        var treasuryBalances = await connection.QueryAsync<ShiftTreasuryBalanceRow>(
            new CommandDefinition("""
            SELECT c.shift_id AS ShiftId, t.id AS TreasuryId, t.code AS Code,
                   t.name_ar AS NameAr,
                   COALESCE(c.counted_cash, c.expected_cash, 0) AS Balance
            FROM shift_cash_counts c
            JOIN treasuries t ON t.id = c.treasury_id
            WHERE c.shift_id = ANY(@ids) AND NOT t.payroll_only
            ORDER BY t.code
            """, new { ids }, cancellationToken: ct));
        var treasuryByShift = treasuryBalances
            .GroupBy(t => t.ShiftId)
            .ToDictionary(g => g.Key, g => g.Select(t => new ShiftTreasuryBalance
            {
                TreasuryId = t.TreasuryId, Code = t.Code, NameAr = t.NameAr,
                Balance = t.Balance
            }).ToList());

        // عدادات كل شفت بنفس تعريف MaterializeAsync: آخر قراءة داخل نافذة
        // الشفت، وإلا القيمة الحالية للجهاز — لكن باستعلام واحد للقائمة.
        var meterBalances = await connection.QueryAsync<ShiftMeterBalanceRow>(
            new CommandDefinition("""
            SELECT s.id AS ShiftId, a.id AS AssetId, a.code AS Code,
                   a.name_ar AS NameAr,
                   COALESCE((SELECT r.value FROM asset_meter_readings r
                             WHERE r.asset_id = a.id
                               AND (r.created_at >= s.opened_at)
                               AND (s.closed_at IS NULL
                                    OR r.created_at <= s.closed_at)
                             ORDER BY r.created_at DESC LIMIT 1),
                            a.current_meter_value, 0) AS Value
            FROM cashier_shifts s
            JOIN fixed_assets a ON a.branch_id = s.branch_id
                               AND a.is_metered AND a.status <> 'DISPOSED'
            WHERE s.id = ANY(@ids)
            ORDER BY a.code
            """, new { ids }, cancellationToken: ct));
        var meterByShift = meterBalances
            .GroupBy(m => m.ShiftId)
            .ToDictionary(g => g.Key, g => g.Select(m => new ShiftMeterBalance
            {
                AssetId = m.AssetId, Code = m.Code, NameAr = m.NameAr,
                Value = m.Value
            }).ToList());

        foreach (var shift in shifts)
        {
            shift.Denominations = denominationsByShift
                .GetValueOrDefault(shift.Id) ?? new List<ShiftDenomination>();
            shift.TreasuryBalances = treasuryByShift
                .GetValueOrDefault(shift.Id) ?? new List<ShiftTreasuryBalance>();
            shift.MeterBalances = meterByShift
                .GetValueOrDefault(shift.Id) ?? new List<ShiftMeterBalance>();
        }
        return shifts;
    }
}
