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
    /// <summary>
    /// سياسة الحضور الفعالة للموظف من الوردية السارية في التاريخ (0276) — بديل القاعدة
    /// الواحدة الملغاة: خصم الغياب وأساسه، ساعات يوم العمل المشتقة من الوردية، معامل
    /// الإضافي، طريقة التنسيب، وأيام العطلة. بلا إسناد وردية تُستعمل القيم الافتراضية.
    /// </summary>
    Task<PayrollAttendanceSettings> GetEmployeeAttendancePolicyAsync(Guid employeeId, DateOnly asOf,
        CancellationToken ct = default);
    /// <summary>
    /// مفتاح «خصم التأخيرات» لوردية الموظف السارية في التاريخ (0295). منفصل عن
    /// قاعدة الأسعار لأن المفاتيح كلها على الوردية لا على قاعدة الحساب (0275)؛
    /// وبلا إسناد وردية يبقى مفعّلاً (الافتراضي) فلا يتغير سلوك قائم.
    /// </summary>
    Task<bool> GetEmployeeLatenessDeductionEnabledAsync(Guid employeeId, DateOnly asOf,
        CancellationToken ct = default);
    Task<Guid> CreateItemAsync(PayrollItem item, CancellationToken ct = default);
    /// <summary>تعديل طبيعة البند وحسابه المربوط من شجرة الحسابات — 0236،
    /// وكوده اليدوي لترتيب الأعمدة والكشوف (0293: فارغ = بلا ترقيم).</summary>
    Task UpdateItemAccountingAsync(Guid itemId, string nature, Guid? accountId,
        int? manualSortCode, CancellationToken ct = default);
    /// <summary>
    /// حفظ الكود اليدوي وحده (0293): لا يمسّ الطبيعة ولا الحساب المربوط إطلاقاً،
    /// فلا يمسحه إعادة رسم الواجهة عند تغيير الكود.
    /// </summary>
    /// <summary>علم «تجاهل نسبة ربح الصنف» على بند المرتبات (0302).</summary>
    Task UpdateItemCommissionIgnoreProfitAsync(Guid itemId, bool ignore,
        CancellationToken ct = default);
    Task UpdateItemManualSortCodeAsync(Guid itemId, int? manualSortCode,
        CancellationToken ct = default);
    /// <summary>
    /// تصحيح تصنيف البند وحده (استحقاق/خصم فقط): مكان إصلاح التصنيف
    /// غير المعروف الذي تنبّه عليه ملاحظات الدورة — لا يمسّ طبيعة ولا
    /// حساباً ولا أي قيمة أخرى، وتصنيف غير معروف يُرفض فلا يُكتب جديداً.
    /// </summary>
    Task UpdateItemCategoryAsync(Guid itemId, string categoryCode,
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

    /// <summary>بنود موظف (payroll_employee_items): التفعيل + قيمة الخلية — 0270.</summary>
    Task<IReadOnlyList<PayrollEmployeeItem>> ListEmployeeItemsAsync(Guid employeeId,
        CancellationToken ct = default);
    /// <summary>إنشاء صفوف بنود الموظف الناقصة (غير مفعّلة، قيمة 0) لكل بند غير نظامي — 0270.</summary>
    Task<IReadOnlyList<PayrollEmployeeItem>> EnsureEmployeeItemsAsync(Guid employeeId,
        Guid? userId, CancellationToken ct = default);
    /// <summary>حفظ تفعيل/قيم بنود موظف (upsert معاملي — بلا حذف) — 0270.</summary>
    Task SaveEmployeeItemsAsync(Guid employeeId, IReadOnlyList<PayrollEmployeeItem> rows,
        Guid? userId, CancellationToken ct = default);
    /// <summary>نسخ بنود موظف (تفعيل + قيم) إلى موظف آخر (upsert — بلا حذف) — 0270.</summary>
    Task<int> CopyEmployeeItemsAsync(Guid sourceEmployeeId, Guid targetEmployeeId,
        CancellationToken ct = default);

    /// <summary>سياسات حساب البنود (payroll_item_policies) — كلها أو لبند واحد — 0270.</summary>
    Task<IReadOnlyList<PayrollItemPolicy>> ListItemPoliciesAsync(Guid? itemId = null,
        CancellationToken ct = default);
    /// <summary>حفظ سياسة بند (نفس effective_from = تحديث موضعي، وإلا إدراج) — 0270.</summary>
    Task<Guid> SaveItemPolicyAsync(PayrollItemPolicy policy, Guid? userId,
        CancellationToken ct = default);
    /// <summary>تفعيل/تعطيل سياسة بند بدل حذفها (لا DELETE) — 0270.</summary>
    Task SetItemPolicyActiveAsync(Guid policyId, bool isActive, Guid? userId,
        CancellationToken ct = default);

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
