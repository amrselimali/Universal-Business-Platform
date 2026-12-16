using Npgsql;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

/// <summary>حذف موظف بصلاحية حذف منفصلة خاصة بشاشة الموظفين.</summary>
public sealed partial class MasterDataService
{
    /// <summary>
    /// حذف الموظف نهائياً — يتطلب صلاحية «حذف» على شاشة الموظفين وحدها
    /// (لا تكفي صلاحية التعديل أو الإيقاف)، وداخل نطاق فروع المستخدم.
    /// موظف له سجلات مرتبطة (مرتبات/حضور/حجوزات…) يرفضه قيد قاعدة البيانات
    /// برسالة واضحة ويبقى كما هو؛ إيقافه هو البديل لحفظ تاريخه.
    /// </summary>
    public async Task DeleteEmployeeAsync(ActorContext actor, Guid id,
        CancellationToken ct = default)
    {
        await _permissions.RequireAsync(actor, ScreenCodes.Employees, ActionCodes.Delete, ct: ct);
        var old = await _employees.GetAsync(id, ct) ?? throw new NotFoundAppException();
        if (old.BranchId is { } branchId) BranchScope.Ensure(actor, branchId);
        else if (!actor.IsSuperAdmin) throw new ForbiddenException();

        bool deleted;
        try
        {
            deleted = await _employees.DeleteAsync(id, ct);
        }
        catch (PostgresException ex) when (
            ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new ValidationAppException("validation.employee_in_use");
        }
        if (!deleted) throw new NotFoundAppException();
        await _audit.WriteAsync(actor, "employees", id.ToString(), "DELETE", old, null, ct);
    }
}
