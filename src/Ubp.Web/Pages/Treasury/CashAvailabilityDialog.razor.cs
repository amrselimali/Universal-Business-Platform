using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Treasury;

/// <summary>
/// فحص النقدية المتاحة: الضغط على أي رقم يجلب تفصيله ومستنداته من
/// الخادم بنفس حساب حارس الخزينة وصلاحية الفحص، مع تدرّج من آخر
/// المدة إلى مكوّناته ثم مستندات كل مكوّن ورجوع خطوة خطوة.
/// </summary>
public partial class CashAvailabilityDialog
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public IReadOnlyList<BranchCashAvailability> Branches { get; set; } =
        Array.Empty<BranchCashAvailability>();
    [Parameter] public ActorContext? Actor { get; set; }

    [Inject] private UiCulture T { get; set; } = default!;

    private CashAvailabilityDetail? _detail;
    private bool _detailLoading;
    private string? _error;
    // مسار التدرّج: آخر المدة ← مكوّن ← مستنداته، والرجوع خطوة خطوة.
    private readonly List<(Guid BranchId, Guid TreasuryId, string Key)> _path = new();

    private async Task ShowDetailAsync(Guid branchId, Guid treasuryId, string key)
    {
        _path.Add((branchId, treasuryId, key));
        await LoadDetailAsync();
    }

    private async Task BackAsync()
    {
        if (_path.Count > 0) _path.RemoveAt(_path.Count - 1);
        if (_path.Count == 0)
        {
            _detail = null;
            return;
        }
        await LoadDetailAsync();
    }

    private async Task LoadDetailAsync()
    {
        if (Actor is null || _path.Count == 0) return;
        var (branchId, treasuryId, key) = _path[^1];
        _detailLoading = true;
        _error = null;
        try
        {
            _detail = await Treasury.CashAvailabilityDetailAsync(
                Actor, branchId, treasuryId, key);
        }
        catch (AppException ex)
        {
            _detail = null;
            _path.Clear();
            _error = T.T(ex.Code);
        }
        finally
        {
            _detailLoading = false;
        }
    }

    private string LineDescription(CashAvailabilityDetailLine line) =>
        !string.IsNullOrWhiteSpace(line.DescriptionKey)
            ? T.T(line.DescriptionKey, line.DescriptionArgs.Cast<object>().ToArray())
            : line.Description;

    private string LineNote(CashAvailabilityDetailLine line)
    {
        var parts = new[] { line.NoteKey, line.StatusKey }
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => T.T(k));
        return string.Join(" — ", parts);
    }

    /// <summary>اسم يوم التاريخ تحت التاريخ بنفس نمط تفاصيل المرتبات.</summary>
    private string DetailWeekday(DateTime date) => T.Language == "en"
        ? date.DayOfWeek.ToString()
        : date.DayOfWeek switch
        {
            DayOfWeek.Sunday => "الأحد",
            DayOfWeek.Monday => "الاثنين",
            DayOfWeek.Tuesday => "الثلاثاء",
            DayOfWeek.Wednesday => "الأربعاء",
            DayOfWeek.Thursday => "الخميس",
            DayOfWeek.Friday => "الجمعة",
            _ => "السبت"
        };

    /// <summary>صف في جدول الفرع: أول المدة أو حركة أو آخر المدة
    /// أو آخر عد نقدي أو فرقه عن آخر المدة.</summary>
    private sealed record CashTableRow(string LabelKey, string DetailKey, bool Bold);

    /// <summary>
    /// صفوف جدول الفرع: أول المدة، ثم كل حركة ظهرت عند أي خزينة في
    /// الفرع بترتيب ظهورها، ثم آخر المدة، وتحته آخر عد نقدي في شفت
    /// مقفول ثم الفرق (آخر المدة ناقص آخر عد نقدي) بإشارته. الأعمدة
    /// هي الخزائن، فالغائب عند خزينة يظهر شرطة لا صفراً مخترعاً.
    /// </summary>
    private static IReadOnlyList<CashTableRow> BranchRows(BranchCashAvailability branch)
    {
        var rows = new List<CashTableRow>
        {
            new("treasury.opening_period", CashAvailabilityKeys.OpeningTotal, true)
        };
        foreach (var key in branch.Treasuries
                     .SelectMany(t => t.Lines)
                     .Where(l => !l.IsOpening)
                     .Select(l => l.LabelKey)
                     .Distinct())
            rows.Add(new CashTableRow(key, key, false));
        rows.Add(new CashTableRow(
            CashAvailabilityKeys.Closing, CashAvailabilityKeys.Closing, true));
        rows.Add(new CashTableRow(CashAvailabilityKeys.LastCounted,
            CashAvailabilityKeys.LastCounted, false));
        rows.Add(new CashTableRow(CashAvailabilityKeys.CountedDifference,
            CashAvailabilityKeys.CountedDifference, true));
        return rows;
    }

    /// <summary>رقم الخلية من حساب الحارس نفسه، أو null لشرطة الغياب
    /// (حركة غائبة أو لا عدّ سابق فلا فرق).</summary>
    private static decimal? RowAmount(TreasuryCashAvailability treasury, CashTableRow row)
    {
        if (row.DetailKey == CashAvailabilityKeys.OpeningTotal) return treasury.Opening;
        if (row.DetailKey == CashAvailabilityKeys.Closing) return treasury.Available;
        if (row.DetailKey == CashAvailabilityKeys.LastCounted)
            return treasury.LastCountedCash;
        if (row.DetailKey == CashAvailabilityKeys.CountedDifference)
            return treasury.CountedDifference;
        var lines = treasury.Lines
            .Where(l => !l.IsOpening && l.LabelKey == row.DetailKey)
            .ToList();
        return lines.Count == 0 ? null : lines.Sum(l => l.Amount);
    }

    /// <summary>الفرق بإشارة صريحة: الموجب بعلامة + والسالب بعلامته،
    /// حتى يبان أن آخر المدة أعلى من آخر عد أو أقل منه.</summary>
    private static string AmountText(CashTableRow row, decimal amount) =>
        row.DetailKey == CashAvailabilityKeys.CountedDifference && amount > 0
            ? "+" + amount.ToString("N2") : amount.ToString("N2");

    /// <summary>إشارة صريحة كذلك في عنوان تفصيل الفرق ومجموعه.</summary>
    private static string DetailAmountText(CashAvailabilityDetail detail,
        decimal amount) =>
        (detail.TitleKey is CashAvailabilityKeys.CountedDifference
            or CashAvailabilityKeys.CountedDifferenceResidual) && amount > 0
            ? "+" + amount.ToString("N2") : amount.ToString("N2");

    private void Close() => MudDialog.Close();
}
