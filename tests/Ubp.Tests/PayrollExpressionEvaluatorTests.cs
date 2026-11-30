using Ubp.Application.Services;
using Xunit;

namespace Ubp.Tests;

/// <summary>
/// مقيّم معادلات المرتبات يعمل مثل Excel: IF يحسب الفرع المأخوذ فقط، و&&/|| يقرأان الطرفين دائمًا.
/// </summary>
public sealed class PayrollExpressionEvaluatorTests
{
    private static readonly Dictionary<string, decimal> Vars =
        new(StringComparer.OrdinalIgnoreCase) { ["X"] = 0, ["Y"] = 10, ["M"] = 1 };

    [Theory]
    [InlineData("IF(X = 0, 0, Y / X)", 0)]
    [InlineData("IF(M = 1, Y * 2, Y / X)", 20)]
    [InlineData("IF(X, 1, IF(M, 2, 3))", 2)]
    [InlineData("X && Y > 5", 0)]
    [InlineData("M && Y > 5", 1)]
    [InlineData("M || Y / X", 1)]
    [InlineData("(X && Y) + 3", 3)]
    public void Untaken_branches_are_consumed_without_raising(string formula, double expected) =>
        Assert.Equal((decimal)expected, new PayrollExpressionEvaluator().Evaluate(formula, Vars));

    [Fact]
    public void Division_by_zero_on_the_taken_path_still_throws() =>
        Assert.Throws<DivideByZeroException>(() =>
            new PayrollExpressionEvaluator().Evaluate("IF(M, Y / X, 0)", Vars));

    [Fact]
    public void If_still_requires_three_arguments() =>
        Assert.Throws<FormatException>(() =>
            new PayrollExpressionEvaluator().Evaluate("IF(1, 2)", Vars));
}
