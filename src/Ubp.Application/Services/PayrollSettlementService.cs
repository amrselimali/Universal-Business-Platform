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
public sealed class PayrollSettlementService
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

    public PayrollSettlementService(PayrollNetCalculationService netCalculation,
        IPayrollOperationsRepository operations, IPayrollSettlementRepository settlements,
        IPayrollStatutoryRepository statutory, PayrollAuditWriter audit,
        IPayrollRunRepository runs, IEmployeeRepository employees,
        IPayrollFoundationRepository foundation, IAccountingSettingsRepository settings,
        IJournalRepository journals, IJournalEntryRepository entries,
        IJournalPostingRepository posting, IEmployeeAdvanceRepository advances,
        IPayrollPaymentPostingRepository paymentPosting, ITreasuryRepository treasuries,
        PermissionService permissions, IDbConnectionFactory factory)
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
    }

    public async Task<PayrollSettlementComputation> CalculateAsync(Guid employeeId,
        DateOnly terminationDate, decimal leaveDays, decimal gratuity = 0m,
        CancellationToken ct = default)
    {
        if (terminationDate == default) terminationDate = DateOnly.FromDateTime(DateTime.UtcNow);
        // محاكاة شهر الإنهاء منسَّبة إلى تاريخ الإنهاء نفسه (تجاوز نهاية الخدمة)،
        // فيمثل صافيها أجر الشهر الجزئي الفعلي — لا شهراً كاملاً.
        var simulation = await _netCalculation.SimulateAsync(new PayrollSimulationRequest
        {
            EmployeeId = employeeId, Mode = "historical", AsOfDate = terminationDate,
            ServiceEndDateOverride = terminationDate
        }, ct);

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
        var proration = PayrollProration.Calculate(monthFrom, monthTo, hireDate, terminationDate);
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

    /// <summary>
    /// حفظ التسوية؛ وعند الاعتماد تُنفَّذ كل آثار الاعتماد في نفس معاملة الحفظ:
    /// قيد الاستحقاق + تصفير القائم مع قيد تصفيته + قيد المطالبة عند الحاجة
    /// + إنهاء خدمة الموظف. فصل المهام (البند 5): المعتمِد لا يكون من حسب التسوية
    /// إلا سوبر أدمن — يُفحص مقابل <c>CalculatedBy</c> الذي تثبّته الصفحة عند الحساب.
    /// </summary>
    public async Task<Guid> SaveAsync(PayrollSettlementComputation computation, ActorContext actor,
        bool approve, string? note = null, CancellationToken ct = default)
    {
        if (approve)
        {
            if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollFinalSettlement,
                    ActionCodes.Approve, ct))
                throw new ForbiddenException();
            if (computation.CalculatedBy is { } calculatedBy && calculatedBy == actor.UserId
                && !actor.IsSuperAdmin)
                throw new ForbiddenException();
            if (await _settlements.HasApprovedAsync(computation.EmployeeId, ct))
                throw new ValidationAppException("validation.payroll_settlement_already_approved");
        }

        var companyId = await _statutory.GetCompanyIdAsync(ct);
        var status = approve ? "approved" : "calculated";
        var settlementDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var lines = computation.Lines.Select(line => new PayrollSettlementLineInput
        {
            LineType = line.Kind switch
            {
                PayrollLineKinds.Deduction => "DEDUCTION",
                PayrollLineKinds.Tax => "TAX",
                PayrollLineKinds.Insurance or PayrollLineKinds.HealthInsurance => "INSURANCE",
                _ => "EARNING"
            },
            Description = line.NameAr, Amount = line.Amount, CalculationBasis = line.Explanation
        }).ToArray();

        Guid branchId = Guid.Empty;
        if (approve)
        {
            var employee = await _employees.GetAsync(computation.EmployeeId, ct)
                ?? throw new ValidationAppException("validation.payroll_result_not_found");
            if (employee.BranchId is not { } branch)
                throw new ValidationAppException("validation.payroll_employee_no_branch",
                    new Dictionary<string, string> { ["employee"] = employee.NameAr });
            branchId = branch;
            // فحص الفترة المغلقة بتاريخ التسوية قبل أي كتابة (البند 3).
            await _runs.AssertPeriodOpenAsync(settlementDate, branchId, ct);
        }

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            var id = await _settlements.SaveAsync(connection, tx, companyId,
                new PayrollSettlementSave
                {
                    EmployeeId = computation.EmployeeId,
                    TerminationDate = computation.TerminationDate,
                    SettlementDate = settlementDate,
                    SettlementType = "END_OF_SERVICE",
                    TotalEntitlements = computation.TotalEntitlements,
                    TotalDeductions = computation.TotalDeductions,
                    NetSettlement = computation.NetSettlement,
                    LeavePayment = computation.LeavePayment,
                    GratuityAmount = computation.Gratuity,
                    TaxAmount = computation.Tax,
                    InsuranceAmount = computation.Insurance,
                    Note = note,
                    ApprovedBy = approve ? actor.UserId : null,
                    CreatedBy = actor.UserId,
                    Lines = lines
                }, status, ct);

            if (approve)
            {
                var (accrualEntryId, clearingEntryId) = await PostApprovalAsync(connection, tx,
                    id, computation.EmployeeId, branchId, settlementDate,
                    computation.TerminationDate, computation.LeavePayment, computation.Gratuity,
                    computation.TotalEntitlements, actor.UserId, ct);
                await _settlements.ApplyApprovalAsync(connection, tx, id, accrualEntryId,
                    clearingEntryId, actor.UserId, note, ct);
            }

            await tx.CommitAsync(ct);

            await _audit.WriteAsync(actor, "payroll_final_settlements", id.ToString(),
                approve ? "APPROVE" : "CALCULATE", null,
                new { employee_id = computation.EmployeeId, net = computation.NetSettlement, status }, ct);
            return id;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// اعتماد تسوية محفوظة محسوبة (المسار الرئيسي لفصل المهام — البند 5، سيناريو 7):
    /// المعتمِد لا يكون منشئ التسوية (<c>created_by</c>) إلا سوبر أدمن؛ ويُمنع
    /// اعتماد تسوية ثانية لنفس الموظف ما دامت توجد تسوية معتمدة قائمة. كل آثار
    /// الاعتماد (قيود + تصفير + مطالبة + إنهاء خدمة) في معاملة واحدة.
    /// </summary>
    public async Task<Guid> ApproveAsync(Guid settlementId, ActorContext actor,
        string? note = null, CancellationToken ct = default)
    {
        if (!await _permissions.HasAsync(actor, ScreenCodes.PayrollFinalSettlement,
                ActionCodes.Approve, ct))
            throw new ForbiddenException();

        var settlement = await _settlements.GetAsync(settlementId, ct)
            ?? throw new KeyNotFoundException($"Payroll settlement '{settlementId}' was not found.");
        if (settlement.Status != "calculated")
            throw new ValidationAppException("validation.payroll_settlement_approve_invalid");
        if (settlement.CreatedBy is { } createdBy && createdBy == actor.UserId
            && !actor.IsSuperAdmin)
            throw new ForbiddenException();
        if (await _settlements.HasApprovedAsync(settlement.EmployeeId, ct))
            throw new ValidationAppException("validation.payroll_settlement_already_approved");

        var employee = await _employees.GetAsync(settlement.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        // فحص الفترة المغلقة بتاريخ التسوية قبل أي كتابة (البند 3).
        await _runs.AssertPeriodOpenAsync(settlement.SettlementDate, branchId, ct);

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            var (accrualEntryId, clearingEntryId) = await PostApprovalAsync(connection, tx,
                settlementId, settlement.EmployeeId, branchId, settlement.SettlementDate,
                settlement.TerminationDate, settlement.LeavePayment, settlement.GratuityAmount,
                settlement.TotalEntitlements, actor.UserId, ct);
            await _settlements.ApplyApprovalAsync(connection, tx, settlementId, accrualEntryId,
                clearingEntryId, actor.UserId, note, ct);
            await tx.CommitAsync(ct);

            await _audit.WriteAsync(actor, "payroll_final_settlements", settlementId.ToString(),
                "APPROVE", new { status = settlement.Status },
                new { status = "approved", net = settlement.NetSettlement }, ct);
            return settlementId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// آثار الاعتماد المحاسبية والإدارية داخل معاملة الحفظ/الاعتماد (البند 5) —
    /// تُستدعى من <c>SaveAsync(approve: true)</c> ومن <c>ApproveAsync</c>:
    /// (أ) قيد الاستحقاق؛ (ب) تصفير القائم + قيد تصفيته؛ (ج) قيد المطالبة عند
    /// الحاجة؛ (د) إنهاء خدمة الموظف. يعيد معرّفَي قيد الاستحقاق والتصفية.
    /// لا يُعاد إنشاء قيد الاستحقاق الشهري — الصافي المحاكى سبق ترحيله في دورته.
    /// </summary>
    private async Task<(Guid? AccrualEntryId, Guid? ClearingEntryId)> PostApprovalAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid settlementId, Guid employeeId,
        Guid branchId, DateOnly settlementDate, DateOnly terminationDate, decimal leavePayment,
        decimal gratuity, decimal totalEntitlements, Guid userId, CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        var payableAccount = Need(defaults, PostingKeys.PayrollPayable);
        var deductionsAccount = Need(defaults, PostingKeys.PayrollDeductionsPayable);
        var salaryExpense = Need(defaults, PostingKeys.PayrollSalaryExpense);
        var leaveExpense = Optional(defaults, PostingKeys.PayrollLeaveExpense) ?? salaryExpense;
        var gratuityExpense = Optional(defaults, PostingKeys.PayrollGratuityExpense) ?? salaryExpense;

        var journal = await _journals.GetByCodeAsync("GEN", ct)
            ?? throw new InvalidOperationException("The general journal is not configured.");

        // (ب) تصفير السلف والجزاءات القائمة أولاً — صفوف التسوية تحدد مبلغ التصفية
        // الفعلي (الجزاء بلا سطر قيد يُترك كما هو ولا يدخل المبلغ).
        var clearedRows = await _operations.CloseOutstandingForFinalSettlementAsync(
            connection, tx, employeeId, settlementDate, userId, ct);
        var loansTotal = clearedRows.Sum(r => r.Amount);

        // (أ) قيد الاستحقاق — قيد واحد بكل السطور (قرار التنفيذ: قيدان منفصلان —
        // استحقاق + تصفية — لوضوح التتبع؛ قيد المطالبة ثالث عند الحاجة):
        // مدين مصروف الإجازات/المكافأة + مدين/دائن المستحق بإشارة صافي الاستحقاق
        // (بدل الإجازات + المكافأة − السلف/الجزاءات المصفّاة) + دائن خصومات مستحقة
        // بالسلف/الجزاءات (حجزها من مستحقات الموظف — يصفّيه قيد التصفية).
        // الأثر الصافي على المستحق = (بدل الإجازات + المكافأة) − المصفّى، فيصبح
        // رصيد المستحق للموظف بعد الاعتماد = الصافي المعتمد (بافتراض ترحيل صافي
        // الشهر المحاكى في دورته — نص الخطة)، أو سالباً بمقدار المطالبة فيصلحه (ج).
        Guid? accrualEntryId = null;
        var netAccrual = leavePayment + gratuity - loansTotal;
        if (leavePayment != 0 || gratuity != 0 || loansTotal != 0)
        {
            var lines = new List<JournalEntryLineInput>();
            void AddSigned(Guid account, decimal amount, string description, bool credit)
            {
                if (amount == 0) return;
                var asCredit = credit ? amount > 0 : amount < 0;
                lines.Add(new JournalEntryLineInput
                {
                    AccountId = account,
                    Debit = asCredit ? 0 : Math.Abs(amount),
                    Credit = asCredit ? Math.Abs(amount) : 0,
                    Description = description
                });
            }

            AddSigned(leaveExpense, leavePayment, "Payroll leave balance payment", credit: false);
            AddSigned(gratuityExpense, gratuity, "Payroll end of service gratuity", credit: false);
            AddSigned(deductionsAccount, loansTotal, "Settlement withholding of outstanding advances/penalties", credit: true);
            AddSigned(payableAccount, netAccrual, "Final settlement net accrual", credit: true);

            accrualEntryId = Guid.CreateVersion7();
            await _entries.CreateDraftAsync(connection, tx, accrualEntryId.Value,
                new JournalEntryInput
                {
                    JournalId = journal.Id,
                    BranchId = branchId,
                    EntryDate = settlementDate.ToDateTime(TimeOnly.MinValue),
                    Reference = $"PAYROLL-STL-{settlementId:N}",
                    Description = $"Final settlement accrual / {employeeId}",
                    Lines = lines
                }, userId, EntrySources.Payroll, settlementId, ct);
            await _posting.PostAsync(connection, tx, accrualEntryId.Value, userId, ct);
        }

        // (ب) قيد التصفية بمحدد التسوية: مدين خصومات مستحقة / دائن حساب السلفة أو الجزاء.
        var clearingEntryIds = await _advances.PostFinalSettlementClearingAsync(
            connection, tx, settlementId, clearedRows, deductionsAccount, userId, ct);
        var clearingEntryId = clearingEntryIds.Count > 0 ? (Guid?)clearingEntryIds[0] : null;

        // (ج) المطالبة (القرار 2): الفائض فوق المستحقات صف سلفة بقيدها أولاً —
        // مدين حساب السلفة / دائن المستحق — فيدخل دورة السلف ويُخصم تلقائياً من
        // أي مرتب لاحق، ويعيد المستحق إلى الصفر (الصافي مقفول عند الصفر أصلاً).
        var claim = Math.Max(0, loansTotal - totalEntitlements);
        if (claim > 0)
        {
            var advancesAccount = Need(defaults, PostingKeys.EmployeeAdvances);
            await _advances.CreateSettlementClaimAdvanceAsync(connection, tx, branchId,
                employeeId, claim, settlementDate, advancesAccount, payableAccount, userId, ct);
        }

        // (د) ربط إنهاء الخدمة (القرار 3 — الاثنان معاً في نفس المعاملة):
        // حالة ملف المرتب Terminated بتاريخ الانتهاء (يفحصها المحرك فيستبعد الموظف
        // من الدورات العادية) + Employees.IsActive = false (الملف العام).
        // التحديث upsert — ينشئ الملف إن لم يكن موجوداً داخل المعاملة نفسها.
        await _foundation.UpdateProfileStatusAsync(connection, tx, employeeId,
            PayrollEmployeeStatuses.Terminated, terminationDate, ct);
        await _employees.SetActiveAsync(connection, tx, employeeId, false, userId, ct);

        return (accrualEntryId, clearingEntryId);
    }

    /// <summary>
    /// صرف التسوية المعتمدة (إجراء مستقل بعد الاعتماد — القرار 4): يعيد استخدام
    /// روتين الصرف من البند 1 (طريقة فرع حقيقية + فحص رصيد مانع + قيد مدين
    /// <c>payroll_payable</c> / دائن حساب الخزينة أو المقاصة + بوابة الشفت) —
    /// ويُسجَّل الصرف في <c>payroll_payments</c> بمرجع التسوية. لا يُصرف إلا
    /// الصافي المعتمد (<c>net_settlement</c> — مقفول عند الصفر أصلاً).
    /// </summary>
    public async Task<Guid> PaySettlementAsync(Guid settlementId, string paymentMethodCode,
        ActorContext? actor = null, DateTime? payDate = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodCode))
            throw new ValidationAppException("validation.payment_method_required");
        if (actor is not null && !await _permissions.HasAsync(actor,
                ScreenCodes.PayrollFinalSettlement, ActionCodes.Pay, ct))
            throw new ForbiddenException();

        var settlement = await _settlements.GetAsync(settlementId, ct)
            ?? throw new KeyNotFoundException($"Payroll settlement '{settlementId}' was not found.");
        if (settlement.Status != "approved")
            throw new ValidationAppException("validation.payroll_settlement_not_approved");
        if (settlement.PaidAt is not null)
            throw new ValidationAppException("validation.payroll_settlement_already_paid");
        if (settlement.NetSettlement <= 0)
            throw new ValidationAppException("validation.payment_amount_invalid");

        var employee = await _employees.GetAsync(settlement.EmployeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        var method = await _paymentPosting.GetBranchMethodAsync(branchId,
                paymentMethodCode.Trim(), ct)
            ?? throw new ValidationAppException("validation.payroll_payment_method_invalid",
                new Dictionary<string, string> { ["method"] = paymentMethodCode });
        var creditAccount = method.IsCashTreasury
            ? method.TreasuryAccountId
            : method.ClearingAccountId ?? method.TreasuryAccountId;
        var payableAccount = await GetPayrollPayableAccountAsync(ct);
        var entryDate = (payDate ?? DateTime.Today).Date;
        var userId = actor?.UserId ?? settlement.ApprovedBy
            ?? throw new InvalidOperationException("Settlement payment requires a user.");
        // عملة الدفعة من عقد الموظف المعتمد الأحدث (نفس مصدر عملة نتائج الدورات)؛
        // وإن لم يوجد عقد فعملة المخطط الافتراضية 'EGP' (0024 — currency DEFAULT 'EGP').
        var currencyCode = (await _foundation.ListContractsAsync(settlement.EmployeeId, ct))
            .Where(c => c.IsApproved && !string.IsNullOrWhiteSpace(c.CurrencyCode))
            .OrderByDescending(c => c.EffectiveFrom)
            .FirstOrDefault()?.CurrencyCode ?? "EGP";

        // فحص الفترة المسبق بتاريخ الصرف قبل أي كتابة (البند 3).
        await _runs.AssertPeriodOpenAsync(DateOnly.FromDateTime(entryDate), branchId, ct);

        await using var connection = await _factory.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // فحص الرصيد مانعاً للخزينة النقدية قبل تسجيل الدفعة (البند 1).
            if (method.IsCashTreasury)
                await _paymentPosting.EnsureTreasuryCoversAsync(connection, tx,
                    method.TreasuryId, settlement.NetSettlement, ct);

            var paymentId = Guid.CreateVersion7();
            var storedId = await _runs.AddPaymentAsync(connection, tx, new PayrollPayment
            {
                Id = paymentId,
                EmployeeId = settlement.EmployeeId,
                PaymentMethodCode = paymentMethodCode.Trim(),
                Amount = settlement.NetSettlement,
                CurrencyCode = currencyCode,
                Status = "paid",
                TreasuryId = method.TreasuryId,
                PaidAt = entryDate,
                SettlementId = settlementId,
                IdempotencyKey = $"settlement:{settlementId:N}"
            }, ct);
            if (storedId != paymentId)
                throw new ValidationAppException("validation.payroll_settlement_already_paid");

            var entryId = await _paymentPosting.CreatePaymentEntryAsync(connection, tx,
                new PayrollPaymentEntryInput(paymentId, branchId, entryDate,
                    $"PAYROLL-STL-PAY-{settlementId:N}",
                    $"Final settlement payment / {settlement.EmployeeId}",
                    payableAccount, creditAccount, settlement.NetSettlement,
                    method.TreasuryType),
                userId, ct);
            await _runs.SetPaymentJournalAsync(connection, tx, paymentId, entryId, ct);
            await _settlements.MarkPaidAsync(connection, tx, settlementId, entryDate, entryId, ct);
            await tx.CommitAsync(ct);

            if (actor is not null)
                await _audit.WriteAsync(actor, "payroll_final_settlements",
                    settlementId.ToString(), "PAY", new { status = settlement.Status },
                    new { status = "approved", paid = settlement.NetSettlement, method = paymentMethodCode }, ct);
            return paymentId;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public Task<PayrollSettlementDetail?> GetAsync(Guid settlementId,
        CancellationToken ct = default) => _settlements.GetAsync(settlementId, ct);

    /// <summary>طرق الدفع الحقيقية لصرف التسوية: طرق خزائن فرع الموظف (نفس مصدر أزرار نقطة البيع).</summary>
    public async Task<IReadOnlyList<TreasuryMethod>> ListPaymentMethodsAsync(Guid employeeId,
        CancellationToken ct = default)
    {
        var employee = await _employees.GetAsync(employeeId, ct)
            ?? throw new ValidationAppException("validation.payroll_result_not_found");
        if (employee.BranchId is not { } branchId)
            throw new ValidationAppException("validation.payroll_employee_no_branch",
                new Dictionary<string, string> { ["employee"] = employee.NameAr });
        return await _treasuries.ListBranchMethodsAsync(branchId, ct);
    }

    private async Task<Guid> GetPayrollPayableAccountAsync(CancellationToken ct)
    {
        var defaults = (await _settings.ListDefaultsAsync(ct))
            .Where(x => x.AccountId.HasValue)
            .ToDictionary(x => x.SettingKey, x => x.AccountId!.Value,
                StringComparer.OrdinalIgnoreCase);
        return Need(defaults, PostingKeys.PayrollPayable);
    }

    private static Guid Need(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id)
            ? id
            : throw new ValidationAppException("validation.posting_account_missing",
                new Dictionary<string, string> { ["key"] = key, ["module"] = "payroll" });

    private static Guid? Optional(IReadOnlyDictionary<string, Guid> defaults, string key) =>
        defaults.TryGetValue(key, out var id) ? id : null;

    public Task<IReadOnlyList<PayrollSettlementSummary>> ListAsync(Guid? employeeId,
        CancellationToken ct = default) => _settlements.ListAsync(employeeId, ct);
}
