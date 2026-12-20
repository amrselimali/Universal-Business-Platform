using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Results;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// علامة Audit لصف واحد في تقرير الشفت المغلق تحت المراجعة — 0317.
/// الحفظ فوري في السيرفر بلا زر حفظ، ويمكن الإلغاء قبل اعتماد المراجعة؛
/// بعد الاعتماد تصل Disabled فتبقى ظاهرة مقفلة. التلميح يبين من علّم/ألغى ومتى.
/// </summary>
public partial class ShiftAuditCheckbox
{
    [Parameter] public Guid ShiftId { get; set; }
    [Parameter] public string Section { get; set; } = "";
    [Parameter] public string RowKey { get; set; } = "";
    [Parameter] public bool Marked { get; set; }
    [Parameter] public string? MarkedByName { get; set; }
    [Parameter] public DateTimeOffset? MarkedAt { get; set; }
    /// <summary>مقفلة بعد اعتماد مراجعة الشفت.</summary>
    [Parameter] public bool Disabled { get; set; }

    [Inject] private TreasuryService Treasury { get; set; } = default!;
    [Inject] private UserContext UserContext { get; set; } = default!;
    [Inject] private UiCulture T { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private bool _marked;
    private bool _saving;
    private string? _byName;
    private DateTimeOffset? _at;

    protected override void OnParametersSet()
    {
        if (_saving) return;
        _marked = Marked;
        _byName = MarkedByName;
        _at = MarkedAt;
    }

    private string TooltipText => _byName is not null && _at is not null
        ? T.T(_marked ? "treasury.audit_marked_by" : "treasury.audit_unmarked_by",
            _byName, _at.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm"))
        : T.T("action.audit");

    private async Task OnChangedAsync(bool value)
    {
        if (Disabled || _saving) return;
        _saving = true;
        try
        {
            var actor = await UserContext.RequireAsync();
            var mark = await Treasury.SetShiftAuditMarkAsync(actor, ShiftId, Section,
                RowKey, value);
            _marked = mark.IsMarked;
            _byName = mark.MarkedByName;
            _at = mark.MarkedAt;
        }
        catch (AppException ex)
        {
            Snackbar.Add(T.T(ex.Code), Severity.Error);
        }
        catch (Exception)
        {
            Snackbar.Add(T.T("error.generic"), Severity.Error);
        }
        finally
        {
            _saving = false;
        }
    }
}
