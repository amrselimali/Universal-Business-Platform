using Dapper;
using Ubp.Core.Models;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;

namespace Ubp.Infrastructure.Repositories;

/// <summary>
/// أعداد خطوات إعداد المرتبات التي لا تغطيها المستودعات القائمة: موظفون
/// نشطون واعتماد ملفاتهم وبنودهم المفعّلة وإسناد الورديات الساري، ومنح
/// عرض الشاشات الجديدة. قراءة فقط — الكتابة عبر مستودعات الإعدادات نفسها.
/// </summary>
public interface IPayrollSetupRepository
{
    Task FillCountsAsync(PayrollSetupCounts counts,
        IReadOnlyList<string> permissionScreenCodes, CancellationToken ct = default);
}

public sealed class PayrollSetupRepository : IPayrollSetupRepository
{
    private readonly IDbConnectionFactory _factory;
    private readonly SeniorVisibilityContext _senior;

    public PayrollSetupRepository(IDbConnectionFactory factory, SeniorVisibilityContext? senior = null)
    {
        _factory = factory;
        _senior = senior ?? new SeniorVisibilityContext();
    }

    /// <summary>رؤية موظفي الإدارة العليا (0326) — الافتراضي قبل الحسم هو الإخفاء.</summary>
    private bool CanViewSenior => _senior.CanViewSeniorManagement;

    private sealed class Row
    {
        public int ActiveEmployees { get; set; }
        public int ApprovedEmployees { get; set; }
        public int EmployeesWithActiveItems { get; set; }
        public int AssignedEmployees { get; set; }
        public int PermissionScreensGranted { get; set; }
    }

    public async Task FillCountsAsync(PayrollSetupCounts counts,
        IReadOnlyList<string> permissionScreenCodes, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<Row>(new CommandDefinition("""
            SELECT
              (SELECT COUNT(*)::int FROM employees WHERE is_active
                   AND (@canViewSenior OR NOT is_senior_management))
                  AS ActiveEmployees,
              (SELECT COUNT(*)::int FROM employees e
                 JOIN payroll_employee_profiles p ON p.employee_id = e.id
                WHERE e.is_active AND p.status = 'approved'
                  AND (@canViewSenior OR NOT e.is_senior_management))
                  AS ApprovedEmployees,
              (SELECT COUNT(DISTINCT e.id)::int FROM employees e
                 JOIN payroll_employee_items i
                   ON i.employee_id = e.id AND i.is_active
                WHERE e.is_active AND (@canViewSenior OR NOT e.is_senior_management))
                  AS EmployeesWithActiveItems,
              (SELECT COUNT(DISTINCT e.id)::int FROM employees e
                 JOIN attendance_shift_assignments a
                   ON a.employee_id = e.id AND a.is_active
                  AND a.effective_from <= CURRENT_DATE
                  AND (a.effective_to IS NULL OR a.effective_to >= CURRENT_DATE)
                 JOIN attendance_shifts s ON s.id = a.shift_id AND s.is_active
                WHERE e.is_active AND (@canViewSenior OR NOT e.is_senior_management))
                  AS AssignedEmployees,
              (SELECT COUNT(DISTINCT screen_code)::int FROM (
                   SELECT rp.screen_code FROM role_permissions rp
                     JOIN roles r ON r.id = rp.role_id AND r.is_active
                    WHERE rp.is_allowed AND rp.action_code = 'VIEW'
                      AND rp.screen_code = ANY(@screens)
                   UNION
                   SELECT up.screen_code FROM user_permissions up
                    WHERE up.is_allowed AND up.action_code = 'VIEW'
                      AND up.screen_code = ANY(@screens)
               ) granted)
                  AS PermissionScreensGranted
            """, new { screens = permissionScreenCodes.ToArray(), canViewSenior = CanViewSenior },
            cancellationToken: ct));
        counts.ActiveEmployees = row.ActiveEmployees;
        counts.ApprovedEmployees = row.ApprovedEmployees;
        counts.EmployeesWithActiveItems = row.EmployeesWithActiveItems;
        counts.AssignedEmployees = row.AssignedEmployees;
        counts.PermissionScreensGranted = row.PermissionScreensGranted;
        counts.PermissionScreensTotal = permissionScreenCodes.Count;
    }
}
