using Ubp.Core.Models;
using Ubp.Core.Paging;

namespace Ubp.Core.Contracts;

/// <summary>واجهات إعدادات المرتبات (نقل من Infrastructure إلى Core ليفصل الواجهة عن التخزين).</summary>
public interface IPayrollConfigurationRepository
{
    Task<IReadOnlyList<PayrollItem>> ListItemsAsync(bool includeInactive = false, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollItemVersion>> ListItemVersionsAsync(Guid itemId, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollDataSource>> ListDataSourcesAsync(bool includeInactive = false,
        CancellationToken ct = default);
    Task<IReadOnlyList<PayrollFormula>> ListFormulasAsync(CancellationToken ct = default);
    /// <summary>سياسات المرتبات (payroll_policies) كلها — يحلّها PayrollPolicyResolver لكل موظف أثناء الحساب.</summary>
    Task<IReadOnlyList<PayrollPolicy>> ListPoliciesAsync(CancellationToken ct = default);
    /// <summary>قاعدة خصم الغياب والإضافي — الصف الواحد، أو الافتراضيات عند غيابه.</summary>
    Task<PayrollAttendanceSettings> GetAttendanceSettingsAsync(CancellationToken ct = default);
    /// <summary>حفظ قاعدة خصم الغياب والإضافي (الصف الواحد: تحديث أو إدراج).</summary>
    Task<PayrollAttendanceSettings> SaveAttendanceSettingsAsync(PayrollAttendanceSettings settings,
        Guid userId, CancellationToken ct = default);
    Task<Guid> CreateItemAsync(PayrollItem item, CancellationToken ct = default);
    /// <summary>تعديل طبيعة البند وحسابه المربوط من شجرة الحسابات — 0236.</summary>
    Task UpdateItemAccountingAsync(Guid itemId, string nature, Guid? accountId,
        CancellationToken ct = default);
    /// <summary>
    /// مزامنة حسابات بنود المرتبات المزروعة مع افتراضيات الترحيل الحية عند ضبطها
    /// من شاشة الإعدادات (فخ 0260: بذر 0239/0240 بلا افتراضيات يترك الحساب NULL
    /// إلى الأبد). تتبع البنودُ الحسابَ الحي: بنود الخصم المزروعة (LOAN / PENALTY /
    /// ABSENCE) تتبع COALESCE(payroll_deductions_payable, payroll_payable)،
    /// وOVERTIME يتبع payroll_salary_expense — لكن فقط حيث كان المخزّن NULL أو
    /// مساوياً للحساب الحي السابق، فربط يدوي مختلف لا يُمسّ. تعيد عدد الصفوف المحدَّثة.
    /// </summary>
    Task<int> SyncSeededItemAccountsAsync(Guid? previousLiveDeduction, Guid? liveDeduction,
        Guid? previousSalaryExpense, Guid? salaryExpense, CancellationToken ct = default);
    Task<Guid> AddItemVersionAsync(PayrollItemVersion version, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollGroup>> ListGroupsAsync(CancellationToken ct = default);
    Task<Guid> CreateGroupAsync(PayrollGroup group, CancellationToken ct = default);
    Task<Guid> CreateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default);
    /// <summary>تعديل مصدر (الاسم/المزود/التجميع/تضمين الملغي) — الكود ثابت بعد الإنشاء.</summary>
    Task UpdateDataSourceAsync(PayrollDataSource source, CancellationToken ct = default);
    /// <summary>تعطيل/تفعيل مصدر بدل حذفه (لا DELETE) — مصدر معطَّل لا يغذي أي دورة.</summary>
    Task SetDataSourceActiveAsync(Guid sourceId, bool isActive, CancellationToken ct = default);
    /// <summary>حذف مصدر فعلياً فقط إن لم تُنشأ له أي لقطة/تخصيصات أبداً؛
    /// وإلا يُرفض برسالة تقترح التعطيل (لا تحذف بيانات مستخدمة).</summary>
    Task DeleteDataSourceAsync(Guid sourceId, CancellationToken ct = default);
    Task<Guid> CreateFormulaAsync(PayrollFormula formula, CancellationToken ct = default);
    Task<IReadOnlyList<PayrollSourceAllocation>> ListSourceAllocationsAsync(Guid? snapshotId = null,
        CancellationToken ct = default);

    /// <summary>لقطة مصدر موجودة لدورة وفترة (لإعادة الحساب دون تكرار اللقطة).</summary>
    Task<PayrollSourceSnapshot?> FindSourceSnapshotAsync(Guid dataSourceId, DateOnly periodFrom,
        DateOnly periodTo, string? sourceReference, CancellationToken ct = default);
    /// <summary>إنشاء لقطة مصدر جديدة.</summary>
    Task<Guid> CreateSourceSnapshotAsync(PayrollSourceSnapshot snapshot, CancellationToken ct = default);
    /// <summary>عدد صفوف التوزيع على لقطة (لحماية إعادة الحساب من التكرار).</summary>
    Task<int> CountSourceAllocationsAsync(Guid snapshotId, CancellationToken ct = default);
    /// <summary>إدراج صفوف توزيع لقطة دفعة واحدة (بلا حذف).</summary>
    Task CreateSourceAllocationsAsync(Guid snapshotId,
        IReadOnlyList<PayrollSourceAllocation> allocations, CancellationToken ct = default);

    Task<IReadOnlyList<PayrollDistributionRule>> ListDistributionRulesAsync(CancellationToken ct = default);
    Task<Guid> CreateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default);
    /// <summary>تعديل قاعدة (الاسم/الطريقة/البارامترات/الحالة) مع رفع الإصدار +1 — الكود ثابت بعد الإنشاء.</summary>
    Task UpdateDistributionRuleAsync(PayrollDistributionRule rule, CancellationToken ct = default);
    /// <summary>تعطيل/تفعيل قاعدة بدل حذفها (لا DELETE إطلاقاً) مع رفع الإصدار +1.</summary>
    Task SetDistributionRuleActiveAsync(Guid ruleId, bool isActive, Guid? updatedBy = null,
        CancellationToken ct = default);
}
