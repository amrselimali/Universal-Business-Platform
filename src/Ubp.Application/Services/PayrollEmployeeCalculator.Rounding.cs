using Ubp.Core.Models;

namespace Ubp.Application.Services;

public sealed partial class PayrollEmployeeCalculator
{
    /// <summary>
    /// تقريب صرف فعلي (0294): الصافي يُقرَّب لأقرب مضاعف لخطوة
    /// التقريب المضبوطة من الشاشة فيكون هو مبلغ الصرف والقيود،
    /// وفرق التقريب سطر استحقاق بإشارته يدخل الإجمالي وتكلفة
    /// صاحب العمل فيبقى الإجمالي − الخصومات = الصافي المقرب
    /// والقيد متوازناً بلا مبلغ مخفي في خصومات أخرى.
    /// خطوة صفر أو أقل = بلا تقريب كما قبل.
    /// </summary>
    private static (decimal Gross, decimal Net) ApplyNetRounding(
        decimal gross, decimal net, decimal step,
        List<PayrollCalculationLine> lines)
    {
        if (step <= 0) return (gross, net);
        // صافي غير موجب لا يُصرف (الصرف يستثني الصوافي ≤ 0) فلا معنى لتقريبه:
        // تقريب صافي سالب بعيداً عن الصفر يجعل سطر «فرق التقريب» سالباً فيقلّ
        // الإجمالي عن صفر — وكان يرمي «Payroll amounts cannot be negative»
        // ويُفشل الموظف في الدورة (حالة إجمالي 0 وخصم 833.35).
        if (net <= 0) return (gross, net);
        var roundedNet = PayrollResultColumns.RoundNet(net, step);
        var roundingDifference = roundedNet - decimal.Round(net, 2);
        if (roundingDifference != 0)
        {
            gross += roundingDifference;
            lines.Add(new PayrollCalculationLine
            {
                Code = "NET_ROUNDING", NameAr = "فرق تقريب الصافي",
                Kind = PayrollLineKinds.Earning, Amount = roundingDifference,
                CostAmount = roundingDifference,
                Explanation = $"net-rounding-step:{step}"
            });
        }
        return (gross, roundedNet);
    }
}
