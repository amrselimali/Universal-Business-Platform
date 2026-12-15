using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// نتائج الدورة داخل شاشة الدورات: تفاصيل بنود المرتب أعمدة في جدول
/// النتائج نفسه (0293) — عمود لكل بند ظهر في الدورة مرتباً بكوده
/// اليدوي (غير المرقّم أخيراً ثم الاسم)، وقيمة كل موظف في عمود بنده.
/// تُحمَّل تفاصيل الدورة كلها دفعة واحدة عند تغيّر النتائج. عرض فقط
/// بلا أي حساب: الأعمدة المعلوماتية مخفية، والخصم يظهر بسالب ولون،
/// وإجمالي لكل عمود أسفل الجدول. الصافي المعروض هو صافي الحساب
/// نفسه، مقرباً تقريب صرف فعلياً عند الحساب (0294).
/// </summary>
public partial class RunResultsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	[Parameter] public IReadOnlyList<PayrollResult> Results { get; set; } =
		Array.Empty<PayrollResult>();

	private IReadOnlyList<PayrollResultColumns.Column> _columns =
		Array.Empty<PayrollResultColumns.Column>();
	private readonly Dictionary<(Guid ResultId, string ItemCode), decimal> _amounts = new();
	private IReadOnlyList<PayrollResult>? _shownResults;
	private bool _loading;
	private int _loadSequence;

	/// <summary>نتائج جديدة (اختيار دورة/إعادة حساب) تعيد تحميل أعمدة البنود.</summary>
	protected override async Task OnParametersSetAsync()
	{
		if (ReferenceEquals(_shownResults, Results)) return;
		_shownResults = Results;
		var sequence = ++_loadSequence;
		_columns = Array.Empty<PayrollResultColumns.Column>();
		_amounts.Clear();
		if (Results.Count == 0) return;
		_loading = true;
		try
		{
			var details = await PayrollRuns.ListRunResultDetailsAsync(
				Results[0].PayrollRunId);
			if (sequence != _loadSequence) return;
			foreach (var detail in details)
			{
				var key = (detail.PayrollResultId, detail.ItemCode);
				_amounts[key] = _amounts.GetValueOrDefault(key) + detail.Amount;
			}
			_columns = PayrollResultColumns.BuildVisible(details, ItemLabel);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { if (sequence == _loadSequence) _loading = false; }
	}

	private static string? CellClass(PayrollResultColumns.Column column) =>
		column.Kind == PayrollResultDetailDisplay.Deduction
			? "ubp-deduction"
			: null;

	/// <summary>قيمة البند للموظف: الخصم بسالب، وغياب البند شرطة.</summary>
	private string CellText(PayrollResult result, PayrollResultColumns.Column column)
	{
		if (!_amounts.TryGetValue((result.Id, column.ItemCode), out var amount))
			return "—";
		return PayrollResultColumns.SignedAmount(column, amount).ToString("N2");
	}

	/// <summary>إجمالي عمود البند أسفل الجدول بإشارته المعروضة.</summary>
	private string ColumnTotalText(PayrollResultColumns.Column column) =>
		PayrollResultColumns.ColumnTotal(column,
			Results
				.Where(r => _amounts.ContainsKey((r.Id, column.ItemCode)))
				.Select(r => _amounts[(r.Id, column.ItemCode)]))
			.ToString("N2");

	/// <summary>الصافي كما حُسب وصُرف — تقريبه فعلي عند الحساب (0294).</summary>
	private static decimal DisplayedNet(PayrollResult result) => result.NetAmount;

	/// <summary>اسم الموظف وحده بلا كوده.</summary>
	private static string EmployeeLabel(PayrollResult result) =>
		string.IsNullOrWhiteSpace(result.EmployeeName)
			? "—"
			: result.EmployeeName;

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
