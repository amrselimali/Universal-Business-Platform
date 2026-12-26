using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// معاينة إيصال الدفعة المقدمة: تعبير Razor المحصور بين قوسين ينتهي
/// عند قوسه، فكتابة ToString بعده تعرضها حرفيًا بجانب المبلغ.
/// الحارس يمنع عودة النمط في أي شاشة، والقيم هي حالة صاحب المشروع.
/// </summary>
public sealed class ReceiptPreviewFormatTests
{
    [Fact]
    public void Advance_receipt_preview_formats_net_fee_and_total()
    {
        var amount = 1000.00m;
        var fee = 9.90m;
        Assert.Equal("990.10",
            (amount - fee).ToString("N2", CultureInfo.InvariantCulture));
        Assert.Equal("9.90", fee.ToString("N2", CultureInfo.InvariantCulture));
        Assert.Equal("1,000.00",
            amount.ToString("N2", CultureInfo.InvariantCulture));

        var root = FindRepoRoot();
        var broken = new Regex(@"@\([^()<\n]*\)\.ToString");
        var offenders = Directory
            .EnumerateFiles(Path.Combine(root, "src", "Ubp.Web"), "*.razor",
                SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => broken.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(root, f))
            .ToList();
        Assert.True(offenders.Count == 0,
            "Broken Razor amount format: " + string.Join(", ", offenders));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !File.Exists(Path.Combine(dir.FullName,
                   "UniversalBusinessPlatform.slnx")))
            dir = dir.Parent;
        return dir?.FullName
               ?? throw new InvalidOperationException("Repo root not found");
    }
}
