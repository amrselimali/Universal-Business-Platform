namespace Ubp.Core.Models;

public sealed class PayrollSettlementLineInput
{
    public string LineType { get; init; } = "EARNING";
    public string Description { get; init; } = "";
    public decimal Amount { get; init; }
    public string? CalculationBasis { get; init; }
}
