using Ubp.Core.Models;

namespace Ubp.Application.Services;

/// <summary>
/// Gross-up بحسب سياسة محفوظة (payroll_gross_up_policies): طريقة الحل والتفاوت
/// والحد الأقصى للتكرارات تُؤخذ من السياسة لا من ثوابت مكوّدة. الطريقتان القديمتان
/// SolveNetToGross / CalculateGrossUp باقيتان كما هما للتوافق الخلفي — التفاوت
/// والحد الأقصى فيهما معاملان، فهاتان الطريقتان تمرّران قيم السياسة إليهما.
/// </summary>
public sealed partial class PayrollCalculationEngines
{
    /// <summary>طريقة الحل الوحيدة المدعومة حالياً — نفس قيمة SolverCode الافتراضية في النموذج.</summary>
    public const string GrossUpSolverBisection = "bisection";

    /// <summary>
    /// حل Net-to-Gross بسياسة: يكرّر الإجمالي حتى يطابق الصافي المحسوب الصافي
    /// المستهدف ضمن تفاوت السياسة وحدّ تكراراتها. يعيد استخدام SolveNetToGross
    /// (البحث الثنائي) — لا منطق ضريبة/تأمين مكرر هنا.
    /// </summary>
    public NetToGrossSolution SolveNetToGrossWithPolicy(decimal targetNet, decimal fixedDeductions,
        Func<decimal, decimal> netForGross, PayrollGrossUpPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ValidateGrossUpPolicy(policy);
        return SolveNetToGross(targetNet, fixedDeductions, netForGross,
            policy.Tolerance, policy.MaxIterations);
    }

    /// <summary>
    /// Gross-up بسياسة عبر دالة الخصومات لكل إجمالي — يعيد استخدام CalculateGrossUp
    /// مع تفاوت السياسة وحدّ تكراراتها.
    /// </summary>
    public decimal CalculateGrossUpWithPolicy(decimal targetNet, decimal fixedDeductions,
        Func<decimal, decimal> deductionsForGross, PayrollGrossUpPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ValidateGrossUpPolicy(policy);
        return CalculateGrossUp(targetNet, fixedDeductions, deductionsForGross,
            policy.Tolerance, policy.MaxIterations);
    }

    private static void ValidateGrossUpPolicy(PayrollGrossUpPolicy policy)
    {
        if (!string.Equals(policy.SolverCode?.Trim(), GrossUpSolverBisection,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"PAYROLL_GROSS_UP_SOLVER_UNKNOWN: solver '{policy.SolverCode}' is not supported.");
        if (policy.Tolerance <= 0 || policy.MaxIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(policy),
                "Gross-up policy tolerance and max iterations must be positive.");
    }
}
