using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Paging;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Accounting;

public partial class Entries
{
    [Inject] private JournalEntryService EntriesService { get; set; } = default!;
    [Inject] private JournalService JournalsService { get; set; } = default!;
    [Inject] private BranchService BranchesService { get; set; } = default!;
    [Inject] private IDialogService DialogService { get; set; } = default!;
    [Inject] private new NavigationManager Navigation { get; set; } = default!;

    private MudTable<JournalEntry> _table = default!;
    private IReadOnlyList<Journal> _journals = Array.Empty<Journal>();
    private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
    private string? _search;
    private string? _status;
    private Guid? _journalId;
    private Guid? _branchId;
    private DateTime? _from = new DateTime(DateTime.Today.Year, 1, 1);
    private DateTime? _to = DateTime.Today;
    /// <summary>القيود المحددة في الجدول للترحيل الجماعي — 0221.</summary>
    private HashSet<JournalEntry> _selected = new();
    private bool _posting;

    protected override string ScreenCode => ScreenCodes.JournalEntries;

    protected override async Task OnLoadAsync()
    {
        _journals = await JournalsService.OptionsAsync(Actor!);
        _branches = await BranchesService.OptionsAsync(Actor!);
        if (Actor!.CurrentBranchId is { } current)
            _branchId = _branches.Any(b => b.Id == current) ? current : null;
    }

    /// <summary>اسم الفرع داخل القائمة (وليس الكود/GUID) — فلتر فرع القيود.</summary>
    private string BranchLabel(Guid? id) =>
        id is null ? T.T("accounting.all_branches") : _branches.FirstOrDefault(b => b.Id == id)?.NameAr ?? "—";

    private static Color StatusColor(string status) => status switch
    {
        EntryStatuses.Posted => Color.Success,
        EntryStatuses.Cancelled => Color.Default,
        _ => Color.Warning
    };

    private async Task<TableData<JournalEntry>> LoadServerData(TableState state, CancellationToken ct)
    {
        var result = await EntriesService.ListAsync(Actor!, new EntryFilter
        {
            Search = _search, Status = _status, JournalId = _journalId, BranchId = _branchId,
            From = _from, To = _to
        }, new PageRequest
        {
            Page = state.Page + 1, PageSize = 25, SortBy = state.SortLabel ?? "entry_date",
            Descending = state.SortDirection != SortDirection.Ascending
        }, ct);
        return new TableData<JournalEntry> { Items = result.Items, TotalItems = result.Total };
    }

    private async Task ReloadAsync() => await _table.ReloadServerData();

    private void NewEntry() => Navigation.NavigateTo("/accounting/entries/new");

    /// <summary>
    /// ترحيل القيود المحددة مرة واحدة: يعرض عدد ما رُحّل، وسبب فشل أي قيد (غير متوازن/ليس مسودة)
    /// دون إيقاف الباقي — 0221.
    /// </summary>
    private async Task PostSelectedAsync()
    {
        var ids = _selected.Where(e => e.IsDraft).Select(e => e.Id).ToList();
        if (ids.Count == 0 || _posting) return;

        var confirmed = await DialogService.ShowMessageBoxAsync(T.T("accounting.post_selected"),
            T.T("accounting.post_selected_confirm"), yesText: T.T("accounting.post"),
            cancelText: T.T("common.cancel"));
        if (confirmed != true) return;

        _posting = true;
        try
        {
            var result = await EntriesService.PostManyAsync(Actor!, ids);
            var message = T.T("accounting.post_selected_result")
                .Replace("{posted}", result.Posted.ToString())
                .Replace("{total}", result.Total.ToString());
            Snackbar.Add(message,
                result.Failed.Count == 0 ? Severity.Success : Severity.Warning);

            if (result.Failed.Count > 0)
            {
                var details = string.Join(" • ", result.Failed.Select(f =>
                    $"{(string.IsNullOrWhiteSpace(f.EntryNo) ? f.Id.ToString("N")[..8] : f.EntryNo)}: {T.T(f.Code)}"));
                Snackbar.Add(details, Severity.Error);
            }

            _selected.Clear();
            await ReloadAsync();
        }
        finally
        {
            _posting = false;
        }
    }

    private void Open(JournalEntry entry) => Navigation.NavigateTo($"/accounting/entries/{entry.Id}");

    private async Task CopyAsync(JournalEntry entry) => await RunAsync(async () =>
    {
        var copy = await EntriesService.CopyAsync(Actor!, entry.Id);
        ShowSuccess("common.saved");
        Navigation.NavigateTo($"/accounting/entries/{copy.Header.Id}");
    });

    private async Task ReverseAsync(JournalEntry entry)
    {
        var confirmed = await DialogService.ShowMessageBoxAsync(T.T("accounting.reverse"),
            $"{entry.EntryNo} — {T.T("accounting.reverse_confirm")}",
            yesText: T.T("accounting.reverse"), cancelText: T.T("common.cancel"));
        if (confirmed != true) return;

        await RunAsync(async () =>
        {
            await EntriesService.ReverseAsync(Actor!, entry.Id, entry.EntryDate);
            await ReloadAsync();
            ShowSuccess("common.saved");
        });
    }

    private async Task CancelAsync(JournalEntry entry)
    {
        var confirmed = await DialogService.ShowMessageBoxAsync(T.T("common.cancel"),
            T.T("accounting.cancel_entry_confirm"), yesText: T.T("common.confirm"),
            cancelText: T.T("common.back"));
        if (confirmed != true) return;

        await RunAsync(async () =>
        {
            await EntriesService.CancelAsync(Actor!, entry.Id);
            await ReloadAsync();
            ShowSuccess("common.saved");
        });
    }
}
