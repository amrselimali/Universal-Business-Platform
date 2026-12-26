using Dapper;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class TreasuryRepository
{
    /// <summary>
    /// الموظفون النشطون في فرع الشفت فقط (بدون موظفي الشركة الذين branch_id فارغ)
    /// الخاضعون لإدارة الوقت في ملفهم المرتبي، الذين ليس لهم موعد ولا إجازة
    /// داخل الفرع تغطي يوم الإغلاق المطلوب. من لا ملف مرتبي له أو إدارة
    /// الوقت غير مفعلة عنده لا يدخل الشرط أصلاً.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListEmployeesWithoutDayScheduleAsync(Guid branchId,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct = default)
    {
        const string sql = """
            SELECT CASE WHEN e.is_senior_management AND NOT @canViewSenior
                        THEN 'موظف إدارة عليا'
                        ELSE e.code || ' — ' || e.name_ar END
            FROM employees e
            JOIN payroll_employee_profiles p
              ON p.employee_id = e.id AND p.time_management_enabled
            WHERE e.is_active
              AND e.branch_id = @branchId
              AND NOT EXISTS (
                    SELECT 1 FROM appointments a
                    WHERE a.employee_id = e.id
                      AND a.branch_id = @branchId
                      AND a.status <> 'cancelled'
                      AND a.starts_at < @toUtc AND a.ends_at > @fromUtc
              )
            ORDER BY e.name_ar
            """;
        await using var connection = await _factory.OpenAsync(ct);
        var names = await connection.QueryAsync<string>(new CommandDefinition(sql,
            new { branchId, fromUtc, toUtc, canViewSenior = CanViewSenior },
            cancellationToken: ct));
        return names.ToList();
    }

    /// <summary>
    /// إعداد الفرع «اشتراط دوام اليوم التالي قبل إقفال الشفت» — 0329.
    /// فرع غير موجود يُعامل كمفعّل (السلوك الأصلي) احتياطاً.
    /// </summary>
    public async Task<bool> BranchRequiresNextDayScheduleBeforeShiftCloseAsync(Guid branchId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var required = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT require_next_day_schedule_before_shift_close FROM branches WHERE id = @branchId",
            new { branchId }, cancellationToken: ct));
        return required ?? true;
    }

    /// <summary>
    /// خيارا اشتراط دوام اليوم التالي للفرع — 0356: العام (0329) والمسائي فقط.
    /// فرع غير موجود يُعامل كالعام مفعّل والمسائي مطفأ (السلوك الأصلي) احتياطاً.
    /// </summary>
    public async Task<(bool Always, bool EveningOnly)> BranchNextDayScheduleSettingsAsync(
        Guid branchId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<NextDayScheduleSettingsRow>(
            new CommandDefinition(
                """
                SELECT require_next_day_schedule_before_shift_close AS Always,
                       require_next_day_schedule_in_evening_shift_only AS EveningOnly
                FROM branches WHERE id = @branchId
                """,
                new { branchId }, cancellationToken: ct));
        return row is null ? (true, false) : (row.Always, row.EveningOnly);
    }

    private sealed class NextDayScheduleSettingsRow
    {
        public bool Always { get; set; }
        public bool EveningOnly { get; set; }
    }
}
