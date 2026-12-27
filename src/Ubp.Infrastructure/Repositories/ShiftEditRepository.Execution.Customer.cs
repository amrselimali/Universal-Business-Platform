using Dapper;
using Npgsql;
using Ubp.Core.Models;
using Ubp.Core.Results;

namespace Ubp.Infrastructure.Repositories;

public sealed partial class ShiftEditRepository
{
    /// <summary>
    /// تغيير عميلة عملية التنفيذ المباشر من «تعديل بيانات الشفت» فقط،
    /// بصلاحية «تعديل خدمة منفذة» الحالية (تُفرض في الخدمة).
    ///
    /// الزيادة الأولى: خلية بحث واختيار العميلة الصحيحة في سطر التنفيذ
    /// المباشر وحده، والتحقق هنا من أن الصنف تنفيذ مباشر وأن العميلة
    /// الجديدة نشطة وضمن نطاق فرع الشفت. الحفظ بعميلة مختلفة يُرفض
    /// صراحة حتى تكتمل الزيادة التالية، فلا يتحرك نصف العملية وحده.
    ///
    /// تصميم الزيادة التالية — نقل العملية كلها في معاملة واحدة بلا
    /// ازدواج مخزون أو بلصات أو تحصيل، في الشفت المفتوح والمقفول
    /// بانتظار المراجعة والمعتمد:
    /// 1) الحجز: bookings.customer_id إلى العميلة الصحيحة، فيظهر في
    ///    «الخدمات المحجوزة» باسمها، وينتقل المستحق والمدفوع من رصيد
    ///    العميلة الأولى إليها في رصيد العميل من تقرير الشفت ومن
    ///    الخدمات المحجوزة معًا (مصدرهما الحجز وتخصيصاته).
    /// 2) التنفيذ: لا عميلة على التنفيذ نفسه؛ يتبع الحجز، فتظهر سطور
    ///    تقرير الشفت ورصيد العميلة فيه باسم الصحيحة. لقطة الشفت
    ///    المعتمد المجمدة لا تُمس؛ الفرق يظهر في الشفت المفتوح الحالي،
    ///    ولقطة المراجعة تتجدد داخل المعاملة كما في باقي التعديلات.
    /// 3) إيصال التحصيل المخصص على الحجز: party_id وparty_name إلى
    ///    الصحيحة، وتخصيصه على الحجز كما هو، فلا يتحرك مبلغ الخزينة
    ///    ولا حارس المتاح ولا عمولتا التحصيل.
    /// 4) قيود الإيراد والتكلفة والذمم المرتبطة بالتنفيذ والإيصال:
    ///    سطورها باسم العميلة الأولى تنتقل للصحيحة، فيسمع كشف حساب
    ///    العميلة وسندات القبض وتحصيلات مستحقة ومتابعات العملاء من
    ///    مصدرها نفسه، بلا قيد جديد ولا عكس مزدوج.
    /// 5) عمولات المرتبات: الموظف والكمية والبلصات والإيراد كما هي،
    ///    فلا تتغير العمولة؛ اسم العميلة في تفاصيلها يتبع الحجز، ودورة
    ///    محسوبة أو مصروفة لا تُعاد كتابتها.
    /// 6) سجل الأنشطة: يوثق التغيير من العميلة الأولى إلى الصحيحة،
    ///    ويبقى تاريخيًا كما حدث ولا يُعاد كتابته.
    /// ما يبقى تاريخيًا: لقطات الشفتات المعتمدة، وسجل الأنشطة، وأي
    /// دورة مرتبات محسوبة أو مصروفة، ومستندات لا ترتبط بهذه العملية.
    /// </summary>
    private static async Task<bool> ChangeExecutionCustomerAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, ShiftLineEditInput input,
        EditExecutionRow e, CancellationToken ct)
    {
        if (!ItemExecutionModes.IsDirect(e.ExecutionMode))
            throw new ValidationAppException("validation.review_field_not_editable");
        var newCustomerId = GuidOrNull(input.NewValue)
            ?? throw new ValidationAppException("validation.required_fields");
        if (newCustomerId == e.CustomerId) return true;

        var eligible = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT 1 FROM customers c
                WHERE c.id = @id AND c.is_active
                  AND (c.scope_type = 'COMPANY' OR c.branch_id = @branchId
                       OR EXISTS (SELECT 1 FROM customer_branches cb
                                  WHERE cb.customer_id = c.id
                                    AND cb.branch_id = @branchId)))
            """, new { id = newCustomerId, branchId = e.BranchId }, tx,
            cancellationToken: ct));
        if (!eligible)
            throw new ValidationAppException("validation.customer_not_in_branch");

        // النقل الكامل للعملية هو الزيادة التالية؛ حتى يكتمل يُرفض الحفظ
        // بعميلة مختلفة صراحة بدل نقل الحجز وحده وبقاء الإيصال والقيود
        // باسم العميلة الأولى.
        throw new ValidationAppException("validation.shift_edit_customer_transfer_pending");
    }
}
