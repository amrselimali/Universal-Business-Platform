using Ubp.Core.Models;

namespace Ubp.Infrastructure.Repositories;

/// <summary>واجهة مستودع عمليات المرتبات (حضور/إجازات/تسويات/سلف/جزاءات) — ملف مستقل لسقف 300 سطر.</summary>
public interface IPayrollOperationsRepository
{
    Task<IReadOnlyList<PayrollAttendanceDaily>> ListAttendanceAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    /// <summary>يوميات العرض بفلترة الفرع/الموظفين — نطاق التراجع عن الاعتماد المعروض.</summary>
    Task<IReadOnlyList<PayrollAttendanceDayRow>> ListAttendanceDaysAsync(DateOnly from, DateOnly to,
        Guid? branchId = null, IReadOnlyCollection<Guid>? employeeIds = null,
        CancellationToken ct = default);
    /// <summary>overrideApproved لتفريغ يوميات دفعة استيراد ملغاة فقط.</summary>
    Task UpsertAttendanceAsync(PayrollAttendanceDaily attendance, CancellationToken ct = default,
        bool overrideApproved = false);
    /// <summary>(0298) إجمالي وحدات العدّاد المنفذة للموظف في نافذة المتغيرات —
    /// بنفس شروط سطور عمولات التنفيذ (مرحَّل، غير معكوس، منسوب للموظف، داخل النافذة).</summary>
    Task<decimal> MeterUnitsTotalAsync(Guid employeeId, DateOnly from, DateOnly to,
        CancellationToken ct = default);
    /// <summary>حالات البصمة الناقصة قبل الحساب (0286).</summary>
    Task<IReadOnlyList<PayrollIncompletePunchCase>> ListIncompletePunchCasesAsync(
        DateOnly from, DateOnly to, Guid? branchId = null, Guid? employeeId = null,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollLeaveRequest>> ListLeavesAsync(DateOnly from, DateOnly to, Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateLeaveAsync(PayrollLeaveRequest leave, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollLeaveType>> ListLeaveTypesAsync(CancellationToken ct = default);
    Task UpsertLeaveTypeAsync(PayrollLeaveType type, CancellationToken ct = default);
    Task<PayrollLeaveRequest?> GetLeaveAsync(Guid leaveId, CancellationToken ct = default);
    /// <summary>اعتماد طلب إجازة (يحوّل الحالة إلى approved) — صاحب صلاحية اعتماد الإجازات.</summary>
    Task<bool> ApproveLeaveAsync(Guid leaveId, Guid userId, CancellationToken ct = default);
    /// <summary>اعتماد يوميات الحضور في نطاق تاريخي (لا تُعدَّل بعد الاعتماد بصمت).</summary>
    Task<int> ApproveAttendanceAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds, Guid userId,
        Guid? branchId = null, CancellationToken ct = default);
    /// <summary>هل اليوم داخل دورة مرتبات معتمدة/مرحّلة للموظف؟ (0292)</summary>
    Task<bool> IsAttendanceLockedByPayrollAsync(Guid employeeId, DateOnly workDate,
        CancellationToken ct = default);
    Task<bool> DeleteAttendanceDayAsync(Guid employeeId, DateOnly workDate,
        CancellationToken ct = default);
    /// <summary>تراجع اعتماد يوميات في نطاق إلى processed/raw (0292).</summary>
    Task<int> UnapproveAttendanceAsync(DateOnly from, DateOnly to,
        IReadOnlyCollection<Guid>? employeeIds,
        Guid? branchId = null, CancellationToken ct = default);
    /// <summary>تسويات فترة الحساب: المعتمدة، ومعها المحسوبة في الدورة الممرَّرة (0303).</summary>
    Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(DateOnly from, DateOnly to, Guid? employeeId = null, Guid? includeCalculatedRunId = null, CancellationToken ct = default);
    Task<PayrollAdjustment?> GetAdjustmentAsync(Guid id, CancellationToken ct = default);
    /// <summary>سجل التسويات بفلاتر الموظف/البند/الحالة/الفترة (0303).</summary>
    Task<IReadOnlyList<PayrollAdjustment>> ListAdjustmentsAsync(PayrollAdjustmentFilter filter, CancellationToken ct = default);
    Task<Guid> CreateAdjustmentAsync(PayrollAdjustment adjustment, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    /// <summary>تعديل مسودة فقط؛ غير المسودة يعيد false (0303).</summary>
    Task<bool> UpdateAdjustmentAsync(PayrollAdjustment adjustment, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    /// <summary>حذف مسودة فقط؛ سطر التدقيق يبقى بعد الحذف (0303).</summary>
    Task<bool> DeleteAdjustmentAsync(Guid id, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    Task<bool> ApproveAdjustmentAsync(Guid id, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    /// <summary>إلغاء معتمد قبل الحساب فقط (0303).</summary>
    Task<bool> CancelAdjustmentAsync(Guid id, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    /// <summary>تعليم التسويات التي دخلت الحساب: calculated + رقم الدورة (0303).</summary>
    /// <summary>قفل حساب المرتبات قبل بدء حساب أي دورة: يمنع دورتين
    /// متزامنتين من قراءة نفس التسوية المعتمدة وحسابها مرتين. يعيد null
    /// إن كان حساب آخر جارياً، ويُحرَّر القفل بالتخلص من المعاد.</summary>
    Task<IAsyncDisposable?> TryAcquirePayrollCalculationLockAsync(
        CancellationToken ct = default);
    Task<int> MarkAdjustmentsCalculatedAsync(IReadOnlyCollection<Guid> ids, Guid runId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollAdjustmentAuditRow>> ListAdjustmentAuditAsync(Guid adjustmentId, CancellationToken ct = default);
    /// <summary>إلغاء دورة: تسوياتها المحسوبة ترجع مسودة (0303).</summary>
    Task<int> ReleaseAdjustmentsFromRunAsync(Guid runId, Guid? actorUserId = null, string? actorName = null, CancellationToken ct = default);
    Task<IReadOnlyList<EmployeeLoan>> ListLoansAsync(Guid? employeeId = null, CancellationToken ct = default);
    Task<Guid> CreateLoanAsync(EmployeeLoan loan, CancellationToken ct = default);
    /// <summary>أقساط سلف مستحقة في فترة (posted، غير مسواة بالكامل، superseded_at فارغ) — الإصلاح 1.
    /// عند تمرير payrollRunId تُضاف الأقساط التي استهلكتها هذه الدورة نفسها (صف تسوية
    /// origin='engine' عليها) بمبلغ الاستهلاك السابق، فيعيد حساب الدورة نفس الخصم بدل 0.
    /// الدمج نفسه يستبعد السلفة الملغاة (0256) فلا يُعاد خصمها عند إعادة حساب الدورة.</summary>
    Task<IReadOnlyList<DueAdvanceInstallmentRow>> ListDueAdvanceInstallmentsAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default);
    /// <summary>جزاءات مستحقة في فترة (بلا خطة: المتبقي كاملاً؛ وبخطة: الأقساط المستحقة) — الإصلاح 1.
    /// عند تمرير payrollRunId تُضاف الجزاءات/الأقساط التي استهلكتها هذه الدورة نفسها
    /// (صف تسوية origin='engine' عليها) بمبلغ الاستهلاك السابق.</summary>
    Task<IReadOnlyList<DuePenaltyRow>> ListDuePenaltiesAsync(Guid employeeId,
        DateOnly from, DateOnly to, Guid? payrollRunId = null, CancellationToken ct = default);
    /// <summary>جلسات موظف مرحّلة غير مسوّاة حتى نهاية فترة المتغيرات (0301):
    /// تُخصم في الدورة نفسها، وما تأخر ترحيله يدخل أول دورة بعد ترحيله فلا
    /// يضيع. عند تمرير payrollRunId تُستثنى تسويات هذه الدورة نفسها من
    /// المتبقي فيعيد حسابها نفس الخصم بدل صفر.</summary>
    Task<IReadOnlyList<DueEmployeeSessionRow>> ListDueEmployeeSessionsAsync(
        Guid employeeId, DateOnly to, Guid? payrollRunId = null,
        CancellationToken ct = default);
    /// <summary>التسويات اليدوية «ضمن المرتب» المرتبطة بالدورة والموظف وبند:
    /// تُجمع فوق مبلغ بندها في احتساب الدورة؛ استهلاك المحرك مستبعد.</summary>
    Task<IReadOnlyList<RunPayrollSettlementRow>> ListRunPayrollSettlementsAsync(
        Guid payrollRunId, Guid employeeId, CancellationToken ct = default);
    /// <summary>كل تسويات «ضمن المرتب» المرتبطة بالدورة مع دليل دخولها
    /// احتسابها — لفحص ملاحظات الدورة المسمّي لما لم يدخل وسببه.</summary>
    Task<IReadOnlyList<RunPayrollSettlementCheckRow>>
        ListRunPayrollSettlementChecksAsync(Guid payrollRunId,
            CancellationToken ct = default);
    /// <summary>كل الموظفين الذين عليهم مستحق خصم في الفترة (سلفة/جلسة/
    /// علاج/جزاء) بلا قيد ملف مرتبات أو فرع أو نشاط — لفحص غير المحسوبين.</summary>
    Task<IReadOnlyList<Employee>> ListEmployeesWithDueDeductionsAsync(
        DateOnly from, DateOnly to, Guid payrollRunId,
        CancellationToken ct = default);
    /// <summary>السلف القائمة (المتبقي) لموظف — للتسوية النهائية.</summary>
    Task<IReadOnlyList<OutstandingAdvanceRow>> ListOutstandingAdvancesAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>الجزاءات القائمة (المتبقي) لموظف — للتسوية النهائية.</summary>
    Task<IReadOnlyList<OutstandingPenaltyRow>> ListOutstandingPenaltiesAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>تصفير/إغلاق السلف والجزاءات القائمة بتسويات بعد اعتماد تسوية نهائية — بلا حذف.</summary>
    Task<int> CloseOutstandingForFinalSettlementAsync(Guid employeeId, DateOnly settleDate,
        Guid userId, CancellationToken ct = default);
    /// <summary>تصفير القائم داخل اتصال/معاملة خارجية — ليتحد مع قيد التصفية وإنهاء
    /// الخدمة في معاملة الاعتماد الواحدة (البند 5)؛ يعيد صفوف التسوية المنشأة.</summary>
    Task<IReadOnlyList<FinalSettlementClearingRow>> CloseOutstandingForFinalSettlementAsync(
        Npgsql.NpgsqlConnection? connection, Npgsql.NpgsqlTransaction? tx, Guid employeeId,
        DateOnly settleDate, Guid userId, CancellationToken ct = default);
}

