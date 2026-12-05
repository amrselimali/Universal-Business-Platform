using System.Text.RegularExpressions;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// بوابة نظافة مخطط المرتبات (توصية مراجعة دورة المرتبات 2026-12-05):
/// كل جدول يُنشئه ترحيل مرتبات/سلف/حضور لا بد أن يكون له مرجع فعلي في الكود،
/// أو أن يكون مسجَّلاً في خط الأساس <c>docs/payroll-schema-baseline.txt</c>
/// (الدين القائم من 0115–0259). أي جدول *جديد* بلا مرجع يُفشل الاختبار، فلا
/// يتضخم المخطط بجداول مواصفات/لوحات/QA/ترحيل بيانات لا يقرأها كود.
/// </summary>
public sealed class PayrollSchemaHygieneTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static readonly Regex CreateTable = new(
        @"CREATE\s+TABLE(?:\s+IF\s+NOT\s+EXISTS)?\s+([a-z_0-9]+)", RegexOptions.IgnoreCase);

    private static readonly Regex PayrollScriptName = new(
        "payroll|advance|penalt|attendance|settlement|loan|employee", RegexOptions.IgnoreCase);

    [Fact]
    public void New_payroll_tables_are_referenced_in_code_or_baselined()
    {
        var scripts = Path.Combine(RepoRoot, "src", "Ubp.Infrastructure", "Migrations", "Scripts");
        var baseline = ReadBaseline();
        var code = ReadAllSource().ToLowerInvariant();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(scripts, "*.sql"))
        {
            if (!PayrollScriptName.IsMatch(Path.GetFileName(file))) continue;
            foreach (Match match in CreateTable.Matches(File.ReadAllText(file)))
            {
                var table = match.Groups[1].Value.ToLowerInvariant();
                if (baseline.Contains(table) || code.Contains(table)) continue;
                var entry = $"{table} ({Path.GetFileName(file)})";
                if (!offenders.Contains(entry)) offenders.Add(entry);
            }
        }

        Assert.True(offenders.Count == 0,
            "جداول مرتبات بلا مرجع في الكود. اربطها بمستودع/خدمة، أو سجّلها بقرار موثّق " +
            "في docs/payroll-schema-baseline.txt: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Schema_baseline_file_is_present_and_parsable()
    {
        var baseline = ReadBaseline();
        Assert.True(baseline.Count > 0, "docs/payroll-schema-baseline.txt مفقود أو فارغ.");
        Assert.All(baseline, name => Assert.Matches("^[a-z_0-9]+$", name));
    }

    private static HashSet<string> ReadBaseline()
    {
        var path = Path.Combine(RepoRoot, "docs", "payroll-schema-baseline.txt");
        if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return File.ReadLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string ReadAllSource()
    {
        var text = new System.Text.StringBuilder();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot, "src"), "*.*",
                     SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;
            text.AppendLine(File.ReadAllText(file));
        }
        return text.ToString();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
