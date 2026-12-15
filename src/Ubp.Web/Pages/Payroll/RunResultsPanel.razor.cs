using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// كشف مرتبات الدورة داخل شاشة الدورات: بنود المرتب أعمدة بأسمائها
/// حرفياً مرتبة بكودها اليدوي، وكل رقم قابل للضغط لعرض أسطر مصدره
/// الفعلية أسفل الجدول (يوم حضور للإضافي/الغياب، عملية للعمولة، قسط
/// للسلفة/الجزاء، مكونات تحصيل لرسم الإدارة، وعاء وشرائح للضريبة/
/// التأمين). بلا عمود خصومات تجميعي — بنود الخصم نفسها أعمدة والصافي
/// آخرها. عرض فقط بلا أي حساب: الخصم بسالب ولون، وإجمالي لكل عمود
/// أسفل الجدول، والصافي هو صافي الصرف الفعلي المقرب عند الحساب (0294).
/// </summary>
public partial class RunResultsPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;
	[Inject] private PayrollAmountDetailService AmountDetails { get; set; } = default!;

	[Parameter] public IReadOnlyList<PayrollResult> Results { get; set; } =
		Array.Empty<PayrollResult>();

	private IReadOnlyList<PayrollResultColumns.Column> _columns =
		Array.Empty<PayrollResultColumns.Column>();
	private readonly Dictionary<(Guid ResultId, string ItemCode), decimal> _amounts = new();
	private IReadOnlyList<PayrollResultDetail> _details = Array.Empty<PayrollResultDetail>();
	private string? _detailTitle;
	private IReadOnlyList<PayrollAmountDetailLine> _detailLines =
		Array.Empty<PayrollAmountDetailLine>();
	/// <summary>الرقم المضغوط بإشارته المعروضة وإشارة أسطر مصدره.</summary>
	private decimal _detailClickedAmount;
	private decimal _detailSign = 1m;
	private bool _detailLoading;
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

	/// <summary>
	/// تفاصيل خلية بند بأسطر مصدرها الفعلية من خدمة التفصيل (فترة
	/// متغيرات الدورة وفرعها)؛ عند فشل القراءة يظهر مرجع الحساب المخزّن.
	/// </summary>
	private async Task ShowCellDetailAsync(
		PayrollResult result, PayrollResultColumns.Column column)
	{
		_detailTitle = $"{EmployeeLabel(result)} — {ItemLabel(column.Representative)}";
		var amount = _amounts.GetValueOrDefault((result.Id, column.ItemCode));
		_detailSign = column.Kind == PayrollResultDetailDisplay.Deduction ? -1m : 1m;
		_detailClickedAmount = PayrollResultColumns.SignedAmount(column, amount);
		_detailLines = Array.Empty<PayrollAmountDetailLine>();
		_detailLoading = true;
		try
		{
			_detailLines = await AmountDetails.ListSourceLinesAsync(
				result.PayrollRunId, result.EmployeeId, column.ItemCode,
				amount);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
			_detailLines = _details
				.Where(d => d.PayrollResultId == result.Id &&
					string.Equals(d.ItemCode, column.ItemCode,
						StringComparison.OrdinalIgnoreCase))
				.Select(d => new PayrollAmountDetailLine
				{
					TitleAr = DetailLabel(d), TitleEn = DetailLabel(d),
					Amount = d.Amount
				})
				.ToList();
		}
		finally { _detailLoading = false; }
	}

	/// <summary>تفاصيل صافي موظف: كل سطور كشفه بإشاراتها، مجموعها الصافي.</summary>
	private void ShowNetDetail(PayrollResult result)
	{
		_detailTitle = $"{EmployeeLabel(result)} — {T.T("payroll.runs.result_net")}";
		_detailSign = 1m;
		_detailClickedAmount = DisplayedNet(result);
		_detailLines = _details
			.Where(d => d.PayrollResultId == result.Id)
			.Select(d => new PayrollAmountDetailLine
			{
				TitleAr = ItemLabel(d), TitleEn = ItemLabel(d),
				InfoAr = DetailLabel(d), InfoEn = DetailLabel(d),
				IsInfo = PayrollResultDetailDisplay.KindOf(d)
					== PayrollResultDetailDisplay.Info,
				Amount = PayrollResultDetailDisplay.KindOf(d)
					== PayrollResultDetailDisplay.Deduction
					? -Math.Abs(d.Amount) : d.Amount
			})
			.ToList();
	}

	/// <summary>تفاصيل إجمالي عمود: قيمة كل موظف فيه.</summary>
	private void ShowColumnTotalDetail(PayrollResultColumns.Column column)
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {ItemLabel(column.Representative)}";
		_detailSign = 1m;
		_detailLines = Results
			.Where(r => _amounts.ContainsKey((r.Id, column.ItemCode)))
			.Select(r => Line(EmployeeLabel(r),
				PayrollResultColumns.SignedAmount(column, _amounts[(r.Id, column.ItemCode)])))
			.ToList();
		_detailClickedAmount = _detailLines.Sum(l => l.Amount);
	}

	private void ShowNetTotalDetail()
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {T.T("payroll.runs.result_net")}";
		_detailSign = 1m;
		_detailLines = Results.Select(r => Line(EmployeeLabel(r), DisplayedNet(r))).ToList();
		_detailClickedAmount = _detailLines.Sum(l => l.Amount);
	}

	private static PayrollAmountDetailLine Line(string title, decimal amount) => new()
	{
		TitleAr = title, TitleEn = title, Amount = amount
	};

	/// <summary>مجموع أسطر التفصيل غير المعلوماتية بإشارتها المعروضة.</summary>
	private decimal DetailTotal() =>
		_detailSign * _detailLines.Where(l => !l.IsInfo).Sum(l => l.Amount);

	/// <summary>قيمة سطر التفصيل المعروضة: المعلوماتي كما هو، وغيره بإشارة البند.</summary>
	private decimal DetailLineAmount(PayrollAmountDetailLine line) =>
		line.IsInfo ? line.Amount : _detailSign * line.Amount;

	/// <summary>اسم يوم التاريخ تحت التاريخ في تفاصيل الحساب.</summary>
	private string DetailWeekday(DateOnly date) => T.Language == "en"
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

	private string DetailLineTitle(PayrollAmountDetailLine line) =>
		T.Language == "en" && !string.IsNullOrWhiteSpace(line.TitleEn)
			? line.TitleEn : line.TitleAr;

	private string DetailLineInfo(PayrollAmountDetailLine line) =>
		T.Language == "en" && !string.IsNullOrWhiteSpace(line.InfoEn)
			? line.InfoEn : line.InfoAr;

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

	/// <summary>
	/// اسم عمود البند مطابق لاسم بند المرتبات حرفياً بلا أي تعديل أو
	/// إضافات وصفية؛ وبلا بند مرتبات (سطر نظامي) اسمه المختصر بلا
	/// لواحق (الراتب الأساسي لا «حسب العقد»)، ثم الكود.
	/// </summary>
	private string ItemLabel(PayrollResultDetail detail)
	{
		var name = T.Language == "en" && !string.IsNullOrWhiteSpace(detail.ItemNameEn)
			? detail.ItemNameEn
			: detail.ItemNameAr;
		if (!string.IsNullOrWhiteSpace(name)) return name;
		var key = PayrollResultDetailDisplay.NameKey(detail.ItemCode);
		return key is not null ? T.T(key) : detail.ItemCode;
	}
}
