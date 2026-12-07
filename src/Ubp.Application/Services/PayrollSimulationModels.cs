using Ubp.Core.Models;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed class PayrollSimulationRequest
{
    public Guid EmployeeId { get; init; }
    /// <summary>current | historical | temporary</summary>
    public string Mode { get; init; } = "current";
    public DateOnly AsOfDate { get; init; }
    public Guid? RunId { get; init; }
    public decimal? ContractGrossOverride { get; init; }
    public decimal? DeductionOverride { get; init; }
    public IReadOnlyDictionary<string, decimal>? ItemOverrides { get; init; }
    /// <summary>
    /// نهاية خدمة مفروضة للتنسيب (تستخدمها التسوية النهائية: تاريخ الإنهاء هو نهاية
    /// الخدمة الفعلية قبل أن تُثبَّت على الملف عند الاعتماد) — وإلا تاريخ نهاية الخدمة في الملف.
    /// </summary>
    public DateOnly? ServiceEndDateOverride { get; init; }
}

public sealed class PayrollSimulationDifference
{
    public string Code { get; init; } = "";
    public decimal Original { get; init; }
    public decimal Simulated { get; init; }
    public decimal Difference => Simulated - Original;
}

public sealed class PayrollSimulationResult
{
    public string Mode { get; init; } = "current";
    public PayrollCalculationBreakdown Breakdown { get; init; } = new();
    public PayrollCalculationBreakdown? Original { get; init; }
    public IReadOnlyList<PayrollSimulationDifference> Differences { get; init; } =
        Array.Empty<PayrollSimulationDifference>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}
