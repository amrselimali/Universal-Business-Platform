using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// نتائج الدورة داخل شاشة الدورات مع تفاصيل بنود كل موظف قابلة
/// للطي/التوسيع داخل النتائج نفسها: تُحمَّل تفاصيل الموظف عند توسيعه
/// فقط (ListResultDetailsAsync القائمة) وتُخزَّن مؤقتاً، فلا تتباطأ
/// الشاشة بتحميل تفاصيل كل الموظفين مقدماً. عرض فقط بلا أي حساب.
/// </summary>
public partial class RunResultsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public IReadOnlyList<PayrollResult> Results { get; set; } =
		Array.Empty<PayrollResult>();

	private readonly HashSet<Guid> _expanded = new();
	private readonly HashSet<Guid> _loading = new();
	private readonly Dictionary<Guid, IReadOnlyList<PayrollResultDetail>> _details = new();
	private IReadOnlyList<PayrollResult>? _shownResults;

	/// <summary>نتائج جديدة (اختيار دورة/إعادة حساب) تصفّر التوسيع والتخزين المؤقت.</summary>
	protected override void OnParametersSet()
	{
		if (ReferenceEquals(_shownResults, Results)) return;
		_shownResults = Results;
		_expanded.Clear();
		_loading.Clear();
		_details.Clear();
	}

	private async Task ToggleAsync(PayrollResult result)
	{
		if (!_expanded.Remove(result.Id))
		{
			_expanded.Add(result.Id);
			if (!_details.ContainsKey(result.Id))
			{
				_loading.Add(result.Id);
				try
				{
					_details[result.Id] =
						await PayrollRuns.ListResultDetailsAsync(result.Id);
				}
				catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
				finally { _loading.Remove(result.Id); }
			}
		}
	}

	private IReadOnlyList<PayrollResultDetail> DetailsOf(PayrollResult result) =>
		_details.TryGetValue(result.Id, out var details)
			? details
			: Array.Empty<PayrollResultDetail>();

	private static string EmployeeLabel(PayrollResult result) =>
		string.IsNullOrWhiteSpace(result.EmployeeCode)
			? result.EmployeeId.ToString()
			: $"{result.EmployeeCode} — {result.EmployeeName}";

	/// <summary>اسم البند: ترجمة السطر النظامي، ثم اسم البند باللغة الحالية، ثم الكود.</summary>
	private string ItemLabel(PayrollResultDetail detail)
	{
		var key = PayrollResultDetailDisplay.NameKey(detail.ItemCode);
		if (key is not null) return T.T(key);
		var name = T.Language == "en" && !string.IsNullOrWhiteSpace(detail.ItemNameEn)
			? detail.ItemNameEn
			: detail.ItemNameAr;
		return string.IsNullOrWhiteSpace(name) ? detail.ItemCode : name;
	}
}
