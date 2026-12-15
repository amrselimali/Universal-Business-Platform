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
	private IReadOnlyList<PayrollResultDetail> _details = Array.Empty<PayrollResultDetail>();
	private string? _detailTitle;
	private IReadOnlyList<(string Label, decimal Amount)> _detailLines =
		Array.Empty<(string, decimal)>();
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
		_details = Array.Empty<PayrollResultDetail>();
		_detailTitle = null;
		if (Results.Count == 0) return;
		_loading = true;
		try
		{
			var details = await PayrollRuns.ListRunResultDetailsAsync(
				Results[0].PayrollRunId);
			if (sequence != _loadSequence) return;
			_details = details;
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

	private bool HasAmount(PayrollResult result, PayrollResultColumns.Column column) =>
		_amounts.ContainsKey((result.Id, column.ItemCode));

	/// <summary>تفاصيل حساب خلية بند: سطور مصدرها ومرجع حساب كل سطر.</summary>
	private void ShowCellDetail(PayrollResult result, PayrollResultColumns.Column column)
	{
		_detailTitle = $"{EmployeeLabel(result)} — {ItemLabel(column.Representative)}";
		_detailLines = _details
			.Where(d => d.PayrollResultId == result.Id &&
				string.Equals(d.ItemCode, column.ItemCode, StringComparison.OrdinalIgnoreCase))
			.Select(d => (DetailLabel(d), PayrollResultColumns.SignedAmount(column, d.Amount)))
			.ToList();
	}

	/// <summary>تفاصيل خصومات موظف: بنود الخصم المؤثرة في الصافي.</summary>
	private void ShowDeductionsDetail(PayrollResult result)
	{
		_detailTitle = $"{EmployeeLabel(result)} — {T.T("payroll.runs.result_deductions")}";
		_detailLines = _details
			.Where(d => d.PayrollResultId == result.Id &&
				PayrollResultDetailDisplay.KindOf(d) == PayrollResultDetailDisplay.Deduction)
			.Select(d => ($"{ItemLabel(d)} — {DetailLabel(d)}", Math.Abs(d.Amount)))
			.ToList();
	}

	/// <summary>تفاصيل صافي موظف: الاستحقاقات ناقص الخصومات.</summary>
	private void ShowNetDetail(PayrollResult result)
	{
		_detailTitle = $"{EmployeeLabel(result)} — {T.T("payroll.runs.result_net")}";
		_detailLines = new[]
		{
			(T.T("payroll.runs.result_gross"), result.GrossAmount),
			(T.T("payroll.runs.result_deductions"), -result.DeductionsAmount)
		};
	}

	/// <summary>تفاصيل إجمالي عمود: قيمة كل موظف فيه.</summary>
	private void ShowColumnTotalDetail(PayrollResultColumns.Column column)
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {ItemLabel(column.Representative)}";
		_detailLines = Results
			.Where(r => _amounts.ContainsKey((r.Id, column.ItemCode)))
			.Select(r => (EmployeeLabel(r),
				PayrollResultColumns.SignedAmount(column, _amounts[(r.Id, column.ItemCode)])))
			.ToList();
	}

	private void ShowDeductionsTotalDetail()
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {T.T("payroll.runs.result_deductions")}";
		_detailLines = Results.Select(r => (EmployeeLabel(r), r.DeductionsAmount)).ToList();
	}

	private void ShowNetTotalDetail()
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {T.T("payroll.runs.result_net")}";
		_detailLines = Results.Select(r => (EmployeeLabel(r), DisplayedNet(r))).ToList();
	}

	/// <summary>مرجع حساب السطر كما خُزن عند الحساب، أو اسم البند عند غيابه.</summary>
	private string DetailLabel(PayrollResultDetail detail) =>
		string.IsNullOrWhiteSpace(detail.FormulaReference)
			? ItemLabel(detail)
			: detail.FormulaReference;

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
