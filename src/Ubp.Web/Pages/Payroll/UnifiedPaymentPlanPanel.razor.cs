using Microsoft.AspNetCore.Components;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// خطة صرف موحدة داخل شاشة الدورات: اختيار الدورات غير المصروفة، والموظف
/// صف واحد بأعمدة لكل فرع وعمود إجمالي بجانبها، وفلترة بطريقة الصرف أو
/// الفرع. المكررون بأكواد مختلفة يُجمَّعون بالكود اليدوي في الصرف فقط.
/// عرض فقط — الصرف يبقى من كل دورة بخطتها.
/// </summary>
public partial class UnifiedPaymentPlanPanel
{
	/// <summary>الدورات غير المصروفة ضمن نطاق فروع المستخدم.</summary>
	[Parameter] public IReadOnlyList<PayrollRun> Runs { get; set; } =
		Array.Empty<PayrollRun>();

	private readonly HashSet<Guid> _selected = new();
	private PayrollUnifiedPaymentPlan _plan = new();
	private Guid? _branchId;
	private string? _methodKey;
	private Guid? _categoryId;
	private string _loadedKey = "";

	private IEnumerable<PayrollUnifiedPlanBranch> BranchOptions => Runs
		.Where(r => _selected.Contains(r.Id))
		.GroupBy(r => r.BranchId ?? Guid.Empty)
		.Select(g => new PayrollUnifiedPlanBranch(g.Key,
			g.Select(r => r.BranchName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "—"))
		.OrderBy(b => b.BranchName);

	protected override async Task OnParametersSetAsync()
	{
		var key = string.Join(",", Runs.Select(r => r.Id + r.Status));
		if (key == _loadedKey) return;
		_loadedKey = key;
		// الافتراضي: الدورات الجاهزة للصرف (معتمدة/مرحّلة/جزئية) مختارة،
		// وباقي غير المصروفة متاحة للاختيار.
		_selected.Clear();
		foreach (var run in Runs.Where(r => r.Status is PayrollRunStatuses.Approved
			         or PayrollRunStatuses.Posted or PayrollRunStatuses.PartiallyPaid))
			_selected.Add(run.Id);
		await LoadAsync();
	}

	private async Task LoadAsync() =>
		_plan = await Plans.ListUnifiedAsync(
			Runs.Where(r => _selected.Contains(r.Id)).ToList(), _branchId, _methodKey, _categoryId);

	private async Task ToggleRunAsync(PayrollRun run, bool selected)
	{
		if (selected) _selected.Add(run.Id); else _selected.Remove(run.Id);
		await LoadAsync();
	}

	private async Task BranchChangedAsync(Guid? branchId)
	{
		_branchId = branchId;
		await LoadAsync();
	}

	private async Task MethodChangedAsync(string? methodKey)
	{
		_methodKey = methodKey;
		await LoadAsync();
	}

	private async Task CategoryChangedAsync(Guid? categoryId)
	{
		_categoryId = categoryId;
		await LoadAsync();
	}

	private static string RunLabel(PayrollRun run) =>
		$"{run.BranchName ?? "—"} — {run.SalaryFrom} - {run.SalaryTo} ({run.Status})";
}
