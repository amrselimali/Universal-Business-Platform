using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// سد ثقوب الفحوصات (0305): حضور غير معتمد، تسوية معتمدة لم تدخل،
/// وحدات عدّاد غير مرحّلة، تنفيذ له قاعدة بلا سطر عمولة، سجلات بلا
/// دورة تغطيها، وتوحيد نطاق الفحص مع قطع الحساب ونسبة الحضور
/// للتنفيذ والبصمة الناقصة بلا أي بصمة والصفر بلا نشاط.
/// </summary>
public sealed partial class PayrollValidationChecks2DbTests
{
    [Fact]
    public async Task Gap_checks_warn_with_reason()
    {
        try
        {
            var seed = await SeedAsync("V3A");
            var run = Run(seed.BranchId, 3);
            run.CutoffAt = new DateTime(2026, 3, 20, 23, 59, 0);
            await InsertRunAsync(run);
            await InsertResultAsync(run.Id, seed.EmployeeId, 3000, 0, 3000);

            // حضور خام ومعالج ومعتمد في الفترة.
            await SqlAsync("""
                INSERT INTO attendance_daily (id, employee_id, work_date,
                    worked_hours, check_in, check_out, status)
                VALUES (@a, @employee, '2026-03-05', 8, '09:00', '17:00', 'raw'),
                       (@b, @employee, '2026-03-06', 8, '09:00', '17:00', 'processed'),
                       (@c, @employee, '2026-03-07', 8, '09:00', '17:00', 'approved')
                """, new
            {
                a = Guid.CreateVersion7(), b = Guid.CreateVersion7(),
                c = Guid.CreateVersion7(), employee = seed.EmployeeId
            });

            // تسوية بندها غير مفعّل + تسوية بعد القطع + تسوية قديمة بلا دورة.
            var itemId = await SqlGuidAsync("""
                INSERT INTO payroll_items (id, code, name_ar, category_code)
                VALUES (@id, 'V3A_ITEM', 'بدل غير مفعّل', 'earning') RETURNING id
                """, new { id = Guid.CreateVersion7() });
            await SqlAsync("""
                INSERT INTO payroll_adjustments
                    (id, employee_id, payroll_item_id, amount, effective_date,
                     status, reason)
                VALUES (@a, @employee, @item, 300, '2026-03-10', 'approved', 'غير مفعّل'),
                       (@b, @employee, @item, 200, '2026-03-25', 'approved', 'بعد القطع'),
                       (@c, @employee, @item, 150, '2026-01-15', 'approved', 'قديمة')
                """, new
            {
                a = Guid.CreateVersion7(), b = Guid.CreateVersion7(),
                c = Guid.CreateVersion7(), employee = seed.EmployeeId, item = itemId
            });

            // جلسة غير مرحّلة بوحدات عدّاد.
            var draft = await ExecutionAsync(seed, "V3A-METER",
                new DateOnly(2026, 3, 8), 500);
            await SqlAsync("""
                UPDATE booking_executions SET status = 'draft'
                WHERE id = (SELECT execution_id FROM booking_execution_lines
                            WHERE id = @line);
                UPDATE booking_execution_lines SET meter_units = 1200
                WHERE id = @line
                """, new { line = draft.LineId });

            // تنفيذ مرحَّل له قاعدة عمولة وبلا سطر عمولة.
            var ruled = await ExecutionAsync(seed, "V3A-RULE",
                new DateOnly(2026, 3, 9), 800);
            await SqlAsync("""
                INSERT INTO payroll_commission_item_rules
                    (id, item_id, method, employee_percent)
                VALUES (@id, @item, 'revenue', 10)
                """, new { id = Guid.CreateVersion7(), item = ruled.ItemId });

            await EnableAsync(PayrollCheckCodes.UnapprovedAttendanceDays);
            await EnableAsync(PayrollCheckCodes.ApprovedAdjustmentNotApplied);
            await EnableAsync(PayrollCheckCodes.UnpostedMeterUnits);
            await EnableAsync(
                PayrollCheckCodes.ExecutionRuleWithoutCommissionEntry);
            await EnableAsync(PayrollCheckCodes.RecordsWithoutCoveringRun);
            var findings = await Service().RunPreApprovalChecksAsync(run);

            var attendance = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.UnapprovedAttendanceDays);
            Assert.Contains("2 يوم حضور غير معتمد", attendance.Message);
            Assert.Contains("05/03/2026", attendance.Message);
            Assert.Contains("unapproved attendance", attendance.MessageEn);

            var adjustments = findings.Where(f =>
                f.CheckCode == PayrollCheckCodes.ApprovedAdjustmentNotApplied)
                .ToList();
            Assert.Equal(2, adjustments.Count);
            Assert.Contains(adjustments, f =>
                f.Message.Contains("بندها غير مفعّل")
                && f.Message.Contains("300.00"));
            Assert.Contains(adjustments, f =>
                f.Message.Contains("بعد لحظة قطع الدورة")
                && f.Message.Contains("200.00"));

            var meter = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.UnpostedMeterUnits);
            Assert.Contains("1200", meter.Message);
            Assert.Contains("غير مرحّلة", meter.Message);

            var rule = Assert.Single(findings, f =>
                f.CheckCode
                    == PayrollCheckCodes.ExecutionRuleWithoutCommissionEntry);
            Assert.Contains("لا سطر لها في دفتر العمولات", rule.Message);

            var uncovered = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.RecordsWithoutCoveringRun);
            Assert.Contains("لا تغطيه أي دورة", uncovered.Message);
            Assert.Contains("15/01/2026", uncovered.Message);
            Assert.All(findings, f =>
                Assert.False(string.IsNullOrWhiteSpace(f.MessageEn)));
        }
        finally { await DisableAllAsync(); }
    }

    [Fact]
    public async Task Scope_cutoff_ratio_incomplete_and_zero_without_activity()
    {
        try
        {
            var seed = await SeedAsync("V3B");
            var run = Run(seed.BranchId, 3);
            run.CutoffAt = new DateTime(2026, 3, 20, 23, 59, 0);
            await InsertRunAsync(run);
            await InsertResultAsync(run.Id, seed.EmployeeId, 3000, 0, 3000);
            var actor = await _db.AdminActorAsync();
            var zeroId = Guid.CreateVersion7();
            await _db.EmployeeRepo.CreateAsync(zeroId, new EmployeeInput
            {
                Code = "V3B-2", NameAr = "موظف صفر بلا نشاط V3B",
                BranchId = seed.BranchId, HireDate = new DateTime(2025, 1, 1),
                IsActive = true
            }, actor.UserId);
            await InsertResultAsync(run.Id, zeroId, 0, 0, 0);

            // 10 أيام حضور + يوم بلا أي بصمة + يوم غياب مسجل.
            for (var day = 1; day <= 10; day++)
                await SqlAsync("""
                    INSERT INTO attendance_daily (id, employee_id, work_date,
                        worked_hours, check_in, check_out, status)
                    VALUES (@id, @employee, @date, 8, '09:00', '17:00', 'approved')
                    """, new
                {
                    id = Guid.CreateVersion7(), employee = seed.EmployeeId,
                    date = new DateOnly(2026, 3, day)
                });
            await SqlAsync("""
                INSERT INTO attendance_daily (id, employee_id, work_date,
                    worked_hours, absence_hours, status)
                VALUES (@a, @employee, '2026-03-11', 0, 0, 'raw'),
                       (@b, @employee, '2026-03-12', 0, 8, 'approved')
                """, new
            {
                a = Guid.CreateVersion7(), b = Guid.CreateVersion7(),
                employee = seed.EmployeeId
            });

            // تنفيذ واحد بإيراد صفر داخل القطع، وآخر بعد القطع لا يُفحص.
            await ExecutionAsync(seed, "V3B-ZERO", new DateOnly(2026, 3, 5), 0);
            await ExecutionAsync(seed, "V3B-LATE", new DateOnly(2026, 3, 25), 0);

            await EnableAsync(PayrollCheckCodes.ExecutionWithoutRevenue, 0m);
            await EnableAsync(PayrollCheckCodes.AttendanceWithoutExecution,
                1m, 5m);
            await EnableAsync(PayrollCheckCodes.ZeroPayWithActivity);
            var findings = await Service().RunPreApprovalChecksAsync(run);

            var revenue = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ExecutionWithoutRevenue);
            Assert.Contains("نفّذ 1 جلسة", revenue.Message);
            Assert.Contains("السقف المضبوط 0.00", revenue.Message);

            var ratio = Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.AttendanceWithoutExecution);
            Assert.Contains("حضر 10 يوم", ratio.Message);
            Assert.Contains("نفّذ 1 جلسة فقط", ratio.Message);

            Assert.Single(findings, f =>
                f.CheckCode == PayrollCheckCodes.ZeroPayWithActivity
                && f.EmployeeId == zeroId);

            // بوابة البصمات الناقصة: يوم بلا بصمة يُعدّ، ويوم الغياب لا.
            await DisableAllAsync();
            var gate = (await Repo().ListRulesAsync()).Single(r =>
                r.CheckCode == PayrollCheckCodes.GateIncompletePunches);
            gate.IsEnabled = true;
            gate.ThresholdValue = 0;
            await Service().SaveRuleAsync(gate, actor);
            var gateFindings = await Service().RunPreCalculationGatesAsync(run);
            var incomplete = Assert.Single(gateFindings, f =>
                f.CheckCode == PayrollCheckCodes.GateIncompletePunches);
            Assert.Contains("1 يوم بصمة ناقصة", incomplete.Message);
            Assert.Contains("11/03/2026", incomplete.Message);
        }
        finally { await DisableAllAsync(); }
    }
}
