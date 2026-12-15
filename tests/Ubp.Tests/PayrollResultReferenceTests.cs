using System.Reflection;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// 0296 — أثر الحساب المكتوب في payroll_result_details.formula_reference محدود
/// بـ 100 حرف: بند خصم التأخير يُحوَّل إلى نسخة «إدخال» زي بند الغياب، وأي نص
/// أطول من الحد يُكتب تعريف السطر فقط بدل أن يفشل حساب الموظف بـ 22001.
/// </summary>
public sealed class PayrollResultReferenceTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    private static string? BuildReference(string? formulaCode, string itemCode, string? explanation)
    {
        var method = typeof(PayrollRunCalculationService).GetMethod("ResultReference",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var line = new PayrollCalculationLine
        {
            Code = itemCode, Amount = 0m, FormulaCode = formulaCode, Explanation = explanation
        };
        return (string?)method!.Invoke(null, new object?[] { line });
    }

    [Fact]
    public void A_short_reference_is_written_as_before()
    {
        var reference = BuildReference("ABSENCE_DEDUCTION_F", "ABSENCE_DEDUCTION", "input:150.00");

        Assert.Equal("ABSENCE_DEDUCTION_F;input:150.00", reference);
    }

    [Fact]
    public void A_long_reference_falls_back_to_the_line_identity_within_the_limit()
    {
        var longExplanation = "formula:LATE_DEDUCTION;vars:LATE_DEDUCTION=1234.56;min:0.00;max:9999.99"
                              + ";extra:padding-to-push-it-well-over-the-column-limit";
        var reference = BuildReference("LATE_DEDUCTION_F", "LATE_DEDUCTION", longExplanation);

        Assert.NotNull(reference);
        Assert.True(reference!.Length <= 100, $"reference is {reference.Length} chars");
        Assert.Equal("LATE_DEDUCTION_F;item:LATE_DEDUCTION", reference);
    }

    [Fact]
    public void Late_item_version_becomes_a_manual_version_like_absence()
    {
        var sql = Read("src", "Ubp.Infrastructure", "Migrations", "Scripts",
            "0296_payroll_late_item_manual_version.sql");

        Assert.Contains("calculation_type = 'manual'", sql);
        Assert.Contains("LATE_DEDUCTION", sql);
        Assert.DoesNotContain("TYPE text", sql);
    }

    [Fact]
    public void Lateness_detail_keeps_short_lines_only()
    {
        var file = Read("src", "Ubp.Application", "Services",
            "PayrollAmountDetailService.Attendance.Lateness.cs");

        Assert.Contains("تأخير اليوم", file);
        Assert.DoesNotContain("معطّل في سياسة الوردية", file);
        Assert.DoesNotContain("لا ساعات تأخير مسجّلة", file);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
