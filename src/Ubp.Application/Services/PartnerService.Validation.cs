using System.Globalization;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Application.Services;

public sealed partial class PartnerService
{
    /// <summary>
    /// الحقول المعلَّمة «لا يتكرر داخل الفرع» (مثل الكود الورقي) — 0224. كان الفحص يعتمد على وجود
    /// كلمة paper في مفتاح الحقل، فلم يعمل مع مفاتيح مثل manual_code.
    /// </summary>
    private async Task EnsureUniqueCustomFieldsAsync(PartnerKind kind, string entity,
        PartnerInput input, Guid? excludeId, CancellationToken ct)
    {
        var uniqueFields = (await _customFields.ListActiveAsync(entity, ct))
            .Where(d => d.IsUniqueInBranch).ToList();
        foreach (var definition in uniqueFields)
        {
            if (!input.CustomFields.TryGetValue(definition.FieldKey, out var raw)) continue;
            var value = Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (await _repository.CustomFieldExistsAsync(kind, definition.FieldKey, value.Trim(),
                    input.ScopeType, input.BranchId, excludeId, ct))
                throw PartnerCustomFieldRules.IsPaperCode(definition)
                    ? new ValidationAppException("validation.customer_paper_code_duplicate")
                    : new ValidationAppException("validation.custom_field_value_duplicate",
                        new Dictionary<string, string> { ["field"] = definition.LabelAr });
        }
    }

    private static void EnsureAccess(ActorContext actor, Partner partner)
    {
        // يكفي أن يكون أحد الفروع المرتبطة ضمن فروع المستخدم — 0327.
        if (partner.ScopeType == "BRANCH"
            && !(partner.BranchId is { } primary && actor.CanAccessBranch(primary))
            && !partner.BranchIds.Any(actor.CanAccessBranch))
            throw new ForbiddenException("error.branch_not_allowed");
    }

    private static void NormalizeCategory(PartnerCategoryInput input)
    {
        input.Code = (input.Code ?? "").Trim().ToUpperInvariant();
        input.NameAr = (input.NameAr ?? "").Trim();
        input.NameEn = string.IsNullOrWhiteSpace(input.NameEn) ? null : input.NameEn.Trim();
        if (input.Code.Length == 0 || input.Code.Length > 30)
            throw new ValidationAppException("validation.code_required");
        if (input.NameAr.Length == 0 || input.NameAr.Length > 255)
            throw new ValidationAppException("validation.name_required");
    }
}
