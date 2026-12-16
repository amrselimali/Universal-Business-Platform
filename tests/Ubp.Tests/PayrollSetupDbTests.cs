using Dapper;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Repositories;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// إعداد المرتبات الأولي على قاعدة حقيقية: الإعداد الجاهز يطبق القيم
/// الشائعة في الإعدادات القائمة دون مساس بالنسب والحدود المضبوطة،
/// وبلا وردية/سياسة غياب يبلّغ خطوة ناقصة لا خطأ صامت، وحالة الخطوات
/// من البيانات الفعلية، والتطبيق مرفوض بلا صلاحية.
/// </summary>
public sealed class PayrollSetupDbTests : IClassFixture<TestDb>
{
    private readonly TestDb _db;
    public PayrollSetupDbTests(TestDb db) => _db = db;

    private PayrollSetupService Service() => new(
        new PayrollShiftRepository(_db.Factory),
        new PayrollConfigurationRepository(_db.Factory),
        new PayrollValidationRepository(_db.Factory),
        new PayrollCommissionRepository(_db.Factory),
        new PayrollSetupRepository(_db.Factory),
        new PermissionService(new PermissionRepository(_db.Factory), _db.Cache),
        new PayrollAuditWriter(new AuditService(new AuditRepository(_db.Factory))));

    private async Task SqlAsync(string sql, object? parameters = null)
    {
        await using var connection = await _db.Factory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<PayrollItemPolicy> EnsureAbsencePolicyAsync()
    {
        await SqlAsync(
            "UPDATE payroll_item_policies SET is_active = true WHERE method = 'absence'");
        var configuration = new PayrollConfigurationRepository(_db.Factory);
        var existing = (await configuration.ListItemPoliciesAsync())
            .FirstOrDefault(p => p.Method == PayrollItemPolicyMethods.Absence);
        if (existing is not null) return existing;
        var item = (await configuration.ListItemsAsync(true))
            .Single(i => i.Code == PayrollSystemItemCodes.AbsenceDeduction);
        var policy = new PayrollItemPolicy
        {
            PayrollItemId = item.Id, Method = PayrollItemPolicyMethods.Absence,
            EffectiveFrom = new DateOnly(2000, 1, 1), IsActive = true
        };
        policy.Id = await configuration.SaveItemPolicyAsync(policy, null);
        return policy;
    }

    [Fact]
    public async Task Preset_applies_common_values_and_keeps_custom_rates()
    {
        var actor = await _db.AdminActorAsync();
        var shifts = new PayrollShiftRepository(_db.Factory);
        var shiftId = await shifts.UpsertAsync(new AttendanceShift
        {
            Code = "SETUP-1", NameAr = "وردية الإعداد", StartTime = "09:00",
            EndTime = "17:00", GraceMinutes = 9, OvertimeMultiplier = 1.75m,
            WeekendDays = "Friday", RestDayAllowance = 3, IsActive = true
        });

        var configuration = new PayrollConfigurationRepository(_db.Factory);
        var absence = await EnsureAbsencePolicyAsync();
        absence.Parameters =
            "{\"absence_enabled\":true,\"absence_basis\":\"gross\"," +
            "\"hours_per_day\":7.5,\"proration_method\":\"calendar\"," +
            "\"weekend_days\":\"Friday\"}";
        absence.MissingDayAsAbsence = false;
        await configuration.SaveItemPolicyAsync(absence, actor.UserId);

        var validation = new PayrollValidationRepository(_db.Factory);
        var suspect = (await validation.ListRulesAsync())
            .Single(r => r.CheckCode == PayrollCheckCodes.SuspectDeductions);
        suspect.IsEnabled = false;
        suspect.Severity = PayrollIssueSeverities.Blocking;
        suspect.ThresholdValue = 77m;
        await validation.SaveRuleAsync(suspect, actor.UserId);

        var commissions = new PayrollCommissionRepository(_db.Factory);
        var item = await _db.CreateItemAsync("SETUP-ITEM", "صنف الإعداد");
        await commissions.SaveRuleAsync(new PayrollCommissionItemRule
        {
            ItemId = item.Id, Method = PayrollCommissionMethods.Revenue,
            ProfitPercent = 80m, EmployeePercent = 33m, IsActive = true
        }, actor.UserId);
        var settings = await commissions.GetSettingsAsync();
        settings.IsEnabled = false;
        settings.PayrollItemId = (await configuration.ListItemsAsync()).First().Id;
        settings.HoldUncollectedEnabled = false;
        await commissions.SaveSettingsAsync(settings, actor.UserId);

        var preview = await Service().PreviewPresetAsync(actor);
        Assert.All(preview, p => Assert.False(p.IsMissing));
        await Service().ApplyPresetAsync(actor);

        var shift = (await shifts.ListAsync()).Single(s => s.Id == shiftId);
        Assert.True(PayrollSetupPreset.HasCommonAttendanceRules(shift));
        Assert.Equal(30m, shift.DayDeductionDivisor);
        Assert.Equal(1.75m, shift.OvertimeMultiplier);
        Assert.Equal(9, shift.GraceMinutes);
        Assert.Equal("Friday", shift.WeekendDays);
        Assert.Equal(3, shift.RestDayAllowance);

        var policy = (await configuration.ListItemPoliciesAsync())
            .Single(p => p.Id == absence.Id);
        Assert.True(PayrollSetupPreset.HasMissingDayKeys(policy));
        var parameters = PayrollItemPolicyParams.Parse(policy.Parameters);
        Assert.Equal(7.5m, parameters.HoursPerDay);
        Assert.Equal("Friday", parameters.WeekendDays);

        var rules = await validation.ListRulesAsync();
        Assert.All(rules.Where(r =>
                PayrollSetupPreset.BasicCheckCodes.Contains(r.CheckCode)),
            r =>
            {
                Assert.True(r.IsEnabled);
                Assert.Equal(PayrollIssueSeverities.Warning, r.Severity);
            });
        Assert.Equal(77m, rules.Single(r =>
            r.CheckCode == PayrollCheckCodes.SuspectDeductions).ThresholdValue);

        var after = await commissions.GetSettingsAsync();
        Assert.True(after.HoldUncollectedEnabled);
        Assert.False(after.IsEnabled); // لا تفعيل محرك من الإعداد الجاهز
        var rule = (await commissions.ListRulesAsync())
            .Single(r => r.ItemId == item.Id);
        Assert.Equal(33m, rule.EmployeePercent);
        Assert.Equal(80m, rule.ProfitPercent);
    }

    [Fact]
    public async Task Preset_without_shift_or_absence_policy_reports_missing()
    {
        var actor = await _db.AdminActorAsync();
        await EnsureAbsencePolicyAsync();
        var commissions = new PayrollCommissionRepository(_db.Factory);
        var settings = await commissions.GetSettingsAsync();
        var savedItemId = settings.PayrollItemId;
        try
        {
            await SqlAsync("UPDATE attendance_shifts SET is_active = false");
            await SqlAsync(
                "UPDATE payroll_item_policies SET is_active = false " +
                "WHERE method = 'absence'");
            settings.PayrollItemId = null;
            settings.HoldUncollectedEnabled = false;
            await commissions.SaveSettingsAsync(settings, actor.UserId);

            var preview = await Service().PreviewPresetAsync(actor);
            Assert.Contains(preview, p => p.IsMissing
                && p.Code == PayrollSetupPreviewCodes.ShiftsMissing);
            Assert.Contains(preview, p => p.IsMissing
                && p.Code == PayrollSetupPreviewCodes.MissingDayMissing);
            Assert.Contains(preview, p => p.IsMissing
                && p.Code == PayrollSetupPreviewCodes.HoldUncollectedMissing);

            var result = await Service().ApplyPresetAsync(actor);
            Assert.Equal(preview.Count, result.Count);
            Assert.False((await commissions.GetSettingsAsync())
                .HoldUncollectedEnabled);
        }
        finally
        {
            await SqlAsync("UPDATE attendance_shifts SET is_active = true");
            await SqlAsync(
                "UPDATE payroll_item_policies SET is_active = true " +
                "WHERE method = 'absence'");
            settings.PayrollItemId = savedItemId;
            await commissions.SaveSettingsAsync(settings, actor.UserId);
        }
    }

    [Fact]
    public async Task Steps_reflect_actual_data()
    {
        var actor = await _db.AdminActorAsync();
        await EnsureAbsencePolicyAsync();
        var shifts = new PayrollShiftRepository(_db.Factory);
        if (!(await shifts.ListAsync()).Any(s => s.IsActive))
            await shifts.UpsertAsync(new AttendanceShift
            {
                Code = "SETUP-2", NameAr = "وردية الخطوات",
                StartTime = "09:00", EndTime = "17:00", IsActive = true
            });
        var branch = await _db.CreateBranchAsync("SETUP-BR", "فرع الإعداد");
        await _db.EmployeeRepo.CreateAsync(Guid.CreateVersion7(), new EmployeeInput
        {
            Code = "SETUP-E1", NameAr = "موظف الإعداد", BranchId = branch,
            HireDate = new DateTime(2025, 1, 1), IsActive = true
        }, actor.UserId);
        var commissions = new PayrollCommissionRepository(_db.Factory);
        var settings = await commissions.GetSettingsAsync();
        settings.IsEnabled = false;
        await commissions.SaveSettingsAsync(settings, actor.UserId);

        await Service().ApplyPresetAsync(actor);
        var steps = (await Service().GetStepsAsync(actor))
            .ToDictionary(s => s.Code);

        Assert.Equal(8, steps.Count);
        Assert.True(steps[PayrollSetupStepCodes.ItemsPolicies].IsDone);
        Assert.False(steps[PayrollSetupStepCodes.Employees].IsDone);
        Assert.True(steps[PayrollSetupStepCodes.Employees].Counts
            .ActiveEmployees >= 1);
        Assert.True(steps[PayrollSetupStepCodes.AttendanceRules].IsDone);
        Assert.False(steps[PayrollSetupStepCodes.Commissions].IsDone);
        Assert.True(steps[PayrollSetupStepCodes.Validation].IsDone);
        Assert.Equal(9, steps[PayrollSetupStepCodes.Validation].Counts
            .EnabledChecks);
        // الإعداد الجاهز فعّل تقريب الصرف فخطوته تم بحالته الحقيقية.
        Assert.True(steps[PayrollSetupStepCodes.NetRounding].IsDone);
        Assert.True(steps[PayrollSetupStepCodes.NetRounding].Counts
            .NetRoundingEnabled);
        Assert.False(steps[PayrollSetupStepCodes.Permissions].IsDone);
    }

    [Fact]
    public async Task Net_rounding_step_and_preset_preview_reflect_real_state()
    {
        var actor = await _db.AdminActorAsync();
        var validation = new PayrollValidationRepository(_db.Factory);
        var output = await validation.GetOutputSettingsAsync();
        output.NetRoundingEnabled = false;
        output.NetRoundingStep = 10m;
        await validation.SaveOutputSettingsAsync(output, actor.UserId);

        // الخطوة تعكس الحالة الحقيقية: غير مفعّل بقيمة مضبوطة 10.
        var steps = (await Service().GetStepsAsync(actor))
            .ToDictionary(s => s.Code);
        Assert.False(steps[PayrollSetupStepCodes.NetRounding].IsDone);
        Assert.False(steps[PayrollSetupStepCodes.NetRounding].Counts
            .NetRoundingEnabled);
        Assert.Equal(10m, steps[PayrollSetupStepCodes.NetRounding].Counts
            .NetRoundingStep);

        // المعاينة تذكر التقريب بقيمته قبل التطبيق ولا تطبّقه صامتاً.
        var preview = await Service().PreviewPresetAsync(actor);
        var rounding = Assert.Single(preview, p =>
            p.Code == PayrollSetupPreviewCodes.NetRounding);
        Assert.Equal(10m, rounding.Value);
        Assert.False((await validation.GetOutputSettingsAsync())
            .NetRoundingEnabled);

        // التأكيد وحده يفعّله، بقيمته المضبوطة كما هي.
        await Service().ApplyPresetAsync(actor);
        var after = await validation.GetOutputSettingsAsync();
        Assert.True(after.NetRoundingEnabled);
        Assert.Equal(10m, after.NetRoundingStep);

        var previewAfter = await Service().PreviewPresetAsync(actor);
        Assert.Contains(previewAfter, p =>
            p.Code == PayrollSetupPreviewCodes.NetRoundingOn
            && p.Value == 10m);
    }

    [Fact]
    public async Task Preset_is_forbidden_without_permission()
    {
        var actor = new ActorContext
        {
            UserId = Guid.CreateVersion7(), Username = "setup-nobody",
            Name = "بلا صلاحية", IsAdmin = false, Language = "ar"
        };
        await Assert.ThrowsAsync<ForbiddenException>(
            () => Service().ApplyPresetAsync(actor));
        await Assert.ThrowsAsync<ForbiddenException>(
            () => Service().GetStepsAsync(actor));
    }
}
