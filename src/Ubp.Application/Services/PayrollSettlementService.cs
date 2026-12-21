using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Infrastructure.Data;
using Ubp.Infrastructure.Repositories;

namespace Ubp.Application.Services;

public sealed class PayrollSettlementComputation
{
    public Guid EmployeeId { get; init; }
    public DateOnly TerminationDate { get; init; }
    public decimal NetSalary { get; init; }
    public decimal Tax { get; init; }
    public decimal Insurance { get; init; }
    public decimal LeaveDays { get; init; }
    public decimal LeavePayment { get; init; }
    public decimal Gratuity { get; init; }
    public decimal LoansOutstanding { get; init; }
    public decimal TotalEntitlements { get; init; }
    public decimal TotalDeductions { get; init; }
    public decimal NetSettlement { get; init; }
    public IReadOnlyList<PayrollCalculationLine> Lines { get; init; } = Array.Empty<PayrollCalculationLine>();
    /// <summary>من حسب التسوية في الجلسة (لزوم فصل المهام عند الاعتماد المدمج — البند 5).</summary>
    public Guid? CalculatedBy { get; set; }
}

/// <summary>
/// التسوية النهائية عند انتهاء الخدمة (بند 13.3): تُحسب بنفس محرك المرتبات وبضوابط
/// الاعتماد نفسها، وتُحفظ في payroll_final_settlements + السطور التفصيلية.
/// الاعتماد (البند 5): يرحّل في نفس معاملة الحفظ المعتمد قيد الاستحقاق
/// (بدل الإجازات + المكافأة) وقيد تصفية السلف/الجزاءات القائمة وقيد المطالبة
/// عند الحاجة، ويربط إنهاء خدمة الموظف — ولا يُعاد إنشاء قيد الاستحقاق الشهري.
/// </summary>
public sealed partial class PayrollSettlementService
{
    private readonly PayrollNetCalculationService _netCalculation;
    private readonly IPayrollOperationsRepository _operations;
    private readonly IPayrollSettlementRepository _settlements;
    private readonly IPayrollStatutoryRepository _statutory;
    private readonly PayrollAuditWriter _audit;
    private readonly IPayrollRunRepository _runs;
    private readonly IEmployeeRepository _employees;
    private readonly IPayrollFoundationRepository _foundation;
    private readonly IAccountingSettingsRepository _settings;
    private readonly IJournalRepository _journals;
    private readonly IJournalEntryRepository _entries;
    private readonly IJournalPostingRepository _posting;
    private readonly IEmployeeAdvanceRepository _advances;
    private readonly IPayrollPaymentPostingRepository _paymentPosting;
    private readonly ITreasuryRepository _treasuries;
    private readonly PermissionService _permissions;
    private readonly IDbConnectionFactory _factory;
    private readonly IPayrollConfigurationRepository _configuration;
    private readonly SeniorVisibilityGuard? _seniorGuard;
    private readonly SeniorVisibilityContext? _seniorContext;

    public PayrollSettlementService(PayrollNetCalculationService netCalculation,
        IPayrollOperationsRepository operations, IPayrollSettlementRepository settlements,
        IPayrollStatutoryRepository statutory, PayrollAuditWriter audit,
        IPayrollRunRepository runs, IEmployeeRepository employees,
        IPayrollFoundationRepository foundation, IAccountingSettingsRepository settings,
        IJournalRepository journals, IJournalEntryRepository entries,
        IJournalPostingRepository posting, IEmployeeAdvanceRepository advances,
        IPayrollPaymentPostingRepository paymentPosting, ITreasuryRepository treasuries,
        PermissionService permissions, IDbConnectionFactory factory,
        IPayrollConfigurationRepository configuration,
        SeniorVisibilityGuard? seniorGuard = null,
        SeniorVisibilityContext? seniorContext = null)
    {
        _netCalculation = netCalculation;
        _operations = operations;
        _settlements = settlements;
        _statutory = statutory;
        _audit = audit;
        _runs = runs;
        _employees = employees;
        _foundation = foundation;
        _settings = settings;
        _journals = journals;
        _entries = entries;
        _posting = posting;
        _advances = advances;
        _paymentPosting = paymentPosting;
        _treasuries = treasuries;
        _permissions = permissions;
        _factory = factory;
        _configuration = configuration;
        _seniorGuard = seniorGuard;
        _seniorContext = seniorContext;
    }

    // حجب الإدارة العليا (0326): عملية مباشرة على محجوب تُرفض كغير موجود.
    private Task EnsureNotHiddenAsync(ActorContext actor, Guid employeeId,
        CancellationToken ct) => PayrollSeniorVisibility.EnsureNotHiddenAsync(
            _seniorGuard, _employees, actor, employeeId, ct);

    private Task ResolveSeniorAsync(ActorContext? actor, CancellationToken ct) =>
        PayrollSeniorVisibility.ResolveAsync(_seniorGuard, _seniorContext, actor, ct);

    public async Task<PayrollSettlementComputation> CalculateAsync(Guid employeeId,
        DateOnly terminationDate, decimal leaveDays, decimal gratuity = 0m,
        CancellationToken ct = default, ActorContext? actor = null)
    {
        if (actor is not null) await EnsureNotHiddenAsync(actor, employeeId, ct);
        if (terminationDate == default) terminationDate = DateOnly.FromDateTime(DateTime.UtcNow);
        // محاكاة شهر الإنهاء منسَّبة إلى تاريخ الإنهاء نفسه (تجاوز نهاية الخدمة)،
        // فيمثل صافيها أجر الشهر الجزئي الفعلي — لا شهراً كاملاً.
        var simulation = await _netCalculation.SimulateAsync(new PayrollSimulationRequest
        {
            EmployeeId = employeeId, Mode = "historical", AsOfDate = terminationDate,
            ServiceEndDateOverride = terminationDate
        }, ct, actor);

        var breakdown = simulation.Breakdown;
        // الرصيد القائم = متبقي السلف الحية + متبقي الجزاءات (المقسّط بمتبقّيه الكامل) — الإصلاح 1.
        var outstandingAdvances = await _operations.ListOutstandingAdvancesAsync(employeeId, ct);
        var outstandingPenalties = await _operations.ListOutstandingPenaltiesAsync(employeeId, ct);
        var loansOutstanding = outstandingAdvances.Sum(x => x.RemainingAmount)
            + outstandingPenalties.Sum(x => x.RemainingAmount);

        // الأجر اليومي بقاسم أيام الفترة التي يغطيها الصافي المحاكى (الأيام القابلة
        // للاحتساب في شهر الإنهاء حتى تاريخه)، لا بأيام شهر الإنهاء كاملةً —
        // وإلا قُسّم صافي شهر جزئي على شهر كامل فانخفض بدل الإجازات دون وجه حق.
        var employee = await _employees.GetAsync(employeeId, ct);
        var hireDate = employee?.HireDate is { } hire ? DateOnly.FromDateTime(hire) : (DateOnly?)null;
        var monthFrom = new DateOnly(terminationDate.Year, terminationDate.Month, 1);
        var monthTo = monthFrom.AddMonths(1).AddDays(-1);
        // قاسم الأجر اليومي بطريقة تنسيب **سياسة وردية الموظف** وأيام عطلتها (0276).
        var shiftPolicy = await _configuration.GetEmployeeAttendancePolicyAsync(
            employeeId, terminationDate, ct);
        var proration = PayrollProration.Calculate(monthFrom, monthTo, hireDate, terminationDate,
            PayrollProration.ResolveMethod(shiftPolicy.ProrationMethod),
            PayrollProration.ParseWeekendDays(shiftPolicy.WeekendDays));
        var denominatorDays = proration.ApplicableDays > 0 ? proration.ApplicableDays : proration.PeriodDays;
        var dailyRate = denominatorDays == 0 ? 0m : breakdown.NetAmount / denominatorDays;
        var leavePayment = decimal.Round(dailyRate * Math.Max(0, leaveDays), 2);
        // الصافي المحاكى خصم أقساط الشهر والجزاءات أصلاً، والتسوية تخصم القائم
        // كاملاً مرة واحدة أدناه — فتُعاد مبالغ بندَي الخصم في المحاكاة إلى
        // المستحقات قبل خصم القائم، وإلا خُصم القسط/الجزاء مرتين (إصلاح ب).
        // الضريبة والتأمينات تبقيان كما في المحاكاة (لا إعادة حساب).
        var simulatedLoanDeduction = breakdown.Lines
            .Where(x => string.Equals(x.Code, "LOAN_DEDUCTION", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Amount);
        var simulatedPenaltyDeduction = breakdown.Lines
            .Where(x => string.Equals(x.Code, "PENALTY_DEDUCTION", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Amount);
        var entitlements = breakdown.NetAmount + simulatedLoanDeduction + simulatedPenaltyDeduction
            + leavePayment + Math.Max(0, gratuity);
        // الصافي المحاكى مخصوم منه الضريبة والتأمينات أصلاً — لا تُخصما مرة ثانية.
        var deductions = loansOutstanding;
        // سقف الصافي عند الصفر؛ الفائض مطالبة/ذمة على الموظف (سطر جديد)، لا صافي سالب.
        var netSettlement = Math.Max(0, entitlements - deductions);
        var claim = Math.Max(0, deductions - entitlements);

        var lines = breakdown.Lines
            .Where(x => x.Kind is not PayrollLineKinds.Informational)
            .Concat(new[]
            {
                new PayrollCalculationLine
                {
                    Code = "LEAVE_PAYMENT", NameAr = "بدل رصيد الإجازات",
                    Kind = PayrollLineKinds.Earning, Amount = leavePayment,
                    Explanation = $"days:{leaveDays};daily:{dailyRate:0.00};period_days:{denominatorDays}"
                },
                new PayrollCalculationLine
                {
                    Code = "GRATUITY", NameAr = "مكافأة نهاية الخدمة",
                    Kind = PayrollLineKinds.Earning, Amount = Math.Max(0, gratuity),
                    Explanation = "configured"
                },
                new PayrollCalculationLine
                {
                    Code = "LOAN_OUTSTANDING", NameAr = "رصيد السلف والجزاءات المتبقي",
                    Kind = PayrollLineKinds.Deduction, Amount = loansOutstanding,
                    Explanation = "employee_advances+employee_penalties"
                }
            })
            .Concat(claim > 0
                ? new[]
                {
                    new PayrollCalculationLine
                    {
                        Code = "SETTLEMENT_CLAIM", NameAr = "مطالبة على الموظف",
                        Kind = PayrollLineKinds.Deduction, Amount = claim,
                        Explanation = "settlement-claim: uncovered shortfall over entitlements, not an additional deduction"
                    }
                }
                : Array.Empty<PayrollCalculationLine>()).ToArray();

        return new PayrollSettlementComputation
        {
            EmployeeId = employeeId,
            TerminationDate = terminationDate,
            NetSalary = breakdown.NetAmount,
            Tax = breakdown.TaxCurrent,
            Insurance = breakdown.EmployeeInsurance,
            LeaveDays = Math.Max(0, leaveDays),
            LeavePayment = leavePayment,
            Gratuity = Math.Max(0, gratuity),
            LoansOutstanding = loansOutstanding,
            TotalEntitlements = decimal.Round(entitlements, 2),
            TotalDeductions = decimal.Round(deductions, 2),
            NetSettlement = decimal.Round(netSettlement, 2),
            Lines = lines
        };
    }

}
