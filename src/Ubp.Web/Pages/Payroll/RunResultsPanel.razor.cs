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
	[Inject] private PayrollValidationService Validation { get; set; } = default!;

	[Parameter] public IReadOnlyList<PayrollResult> Results { get; set; } =
		Array.Empty<PayrollResult>();

	/// <summary>
	/// أعمدة تجميع يعرّفها المستخدم من الشاشة (تقرير المرتبات،
	/// 0310): أكثر من عمود، كل عمود باسم وبنود متعددة.
	/// </summary>
	[Parameter] public IReadOnlyList<PayrollReportGrouping>? Groups { get; set; }

	/// <summary>إظهار قسيمة المرتب في قائمة ⋮ (شاشة تقارير المرتبات).</summary>
	[Parameter] public bool ShowPayslip { get; set; }

	/// <summary>
	/// مجاميع الموظفين المحجوبين (0326): صفوفهم غائبة وإجماليات
	/// السجل تشملهم مع تنبيه — بلا أسماء.
	/// </summary>
	[Parameter] public PayrollRegisterHiddenTotals? HiddenTotals { get; set; }

	private bool IncludesHidden => HiddenTotals?.IncludesHiddenEmployees == true;

	private decimal HiddenColumnAmount(PayrollResultColumns.DisplayColumn column) =>
		HiddenTotals is null ? 0m
			: PayrollResultColumns.DisplaySignedTotal(column, item =>
				HiddenTotals.ItemAmounts.TryGetValue(item.ItemCode, out var amount)
					? amount : null) ?? 0m;

	private decimal NetTotal() =>
		Results.Sum(DisplayedNet) + (HiddenTotals?.NetAmount ?? 0m);

	private IReadOnlyList<PayrollResultColumns.DisplayColumn> DisplayColumns =>
		PayrollResultColumns.BuildDisplay(_columns, Groups);

	private string DisplayLabel(PayrollResultColumns.DisplayColumn column) =>
		column.IsGroup
			? string.IsNullOrWhiteSpace(column.Label)
				? T.T("payroll.reports.grouped_items") : column.Label
			: ItemLabel(column.Representative.Representative);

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
	/// <summary>خيار إعدادات المخرجات (0370): إخفاء صفري الأعمدة عرضاً فقط.</summary>
	private bool _hideZeroEmployees;
	private bool _detailsLoaded;

	/// <summary>
	/// الصفوف المعروضة: عند تفعيل الخيار يختفي من إجمالي استحقاقه
	/// وخصوماته وصافيه وكل سطور بنوده صفر — الإجماليات من كل النتائج
	/// كما هي، والملاحظات والقسيمة لا تتأثر.
	/// </summary>
	private IReadOnlyList<PayrollResult> VisibleResults =>
		!_hideZeroEmployees || !_detailsLoaded ? Results
			: Results.Where(r => !IsAllZero(r)).ToList();

	private bool IsAllZero(PayrollResult result) =>
		result.GrossAmount == 0m && result.DeductionsAmount == 0m
		&& result.NetAmount == 0m
		&& _details.All(d => d.PayrollResultId != result.Id || d.Amount == 0m);
	private bool _loading;
	private int _loadSequence;

	/// <summary>نتائج جديدة (اختيار دورة/إعادة حساب) تعيد تحميل أعمدة البنود.</summary>
	protected override async Task OnParametersSetAsync()
	{
		if (ReferenceEquals(_shownResults, Results)) return;
		_shownResults = Results;
		var sequence = ++_loadSequence;
		_columns = Array.Empty<PayrollResultColumns.Column>();
		_detailsLoaded = false;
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
			_hideZeroEmployees = (await Validation.GetOutputSettingsAsync())
				.HideZeroEmployees;
			_detailsLoaded = true;
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { if (sequence == _loadSequence) _loading = false; }
	}

	private bool HasAmount(PayrollResult result,
		PayrollResultColumns.DisplayColumn column) =>
		DisplayAmount(result, column) is not null;

	private decimal? DisplayAmount(PayrollResult result,
		PayrollResultColumns.DisplayColumn column) =>
		PayrollResultColumns.DisplaySignedTotal(column, item =>
			_amounts.TryGetValue((result.Id, item.ItemCode), out var amount)
				? amount : null);

	/// <summary>
	/// تفاصيل خلية بند بأسطر مصدرها الفعلية من خدمة التفصيل (فترة
	/// متغيرات الدورة وفرعها)؛ عند فشل القراءة يظهر مرجع الحساب المخزّن.
	/// </summary>
	private async Task ShowCellDetailAsync(
		PayrollResult result, PayrollResultColumns.DisplayColumn column)
	{
		if (column.IsGroup)
		{
			// تفصيل العمود المجمع: سطر لكل بند مختار بقيمته بإشارتها،
			// ومجموعها هو الرقم المضغوط بالحرف.
			_detailTitle = $"{EmployeeLabel(result)} — {DisplayLabel(column)}";
			_detailSign = 1m;
			_detailLines = column.Items
				.Where(item => _amounts.ContainsKey((result.Id, item.ItemCode)))
				.Select(item => Line(ItemLabel(item.Representative),
					PayrollResultColumns.SignedAmount(item,
						_amounts[(result.Id, item.ItemCode)])))
				.ToList();
			_detailClickedAmount = _detailLines.Sum(l => l.Amount);
			return;
		}
		var single = column.Representative;
		_detailTitle = $"{EmployeeLabel(result)} — {ItemLabel(single.Representative)}";
		var amount = _amounts.GetValueOrDefault((result.Id, single.ItemCode));
		_detailSign = single.Kind == PayrollResultDetailDisplay.Deduction ? -1m : 1m;
		_detailClickedAmount = PayrollResultColumns.SignedAmount(single, amount);
		_detailLines = Array.Empty<PayrollAmountDetailLine>();
		_detailLoading = true;
		try
		{
			_detailLines = await AmountDetails.ListSourceLinesAsync(
				result.PayrollRunId, result.EmployeeId, single.ItemCode,
				amount);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
			_detailLines = _details
				.Where(d => d.PayrollResultId == result.Id &&
					string.Equals(d.ItemCode, single.ItemCode,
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

	/// <summary>تفاصيل إجمالي عمود: قيمة كل موظف فيه (المجمع بمجموع بنوده).</summary>
	private void ShowColumnTotalDetail(PayrollResultColumns.DisplayColumn column)
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {DisplayLabel(column)}";
		_detailSign = 1m;
		var lines = VisibleResults
			.Where(r => DisplayAmount(r, column) is not null)
			.Select(r => Line(EmployeeLabel(r), DisplayAmount(r, column)!.Value))
			.ToList();
		if (IncludesHidden && HiddenColumnAmount(column) != 0m)
			lines.Add(Line(SeniorVisibilityGuard.MaskedNameAr,
				HiddenColumnAmount(column)));
		_detailLines = lines;
		_detailClickedAmount = _detailLines.Sum(l => l.Amount);
	}

	private void ShowNetTotalDetail()
	{
		_detailTitle = $"{T.T("payroll.runs.result_total")} — {T.T("payroll.runs.result_net")}";
		_detailSign = 1m;
		var lines = VisibleResults.Select(r => Line(EmployeeLabel(r), DisplayedNet(r))).ToList();
		if (IncludesHidden)
			lines.Add(Line(SeniorVisibilityGuard.MaskedNameAr, HiddenTotals!.NetAmount));
		_detailLines = lines;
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

	private string? CellClass(PayrollResult? result,
		PayrollResultColumns.DisplayColumn column) =>
		(result is not null
			? DisplayAmount(result, column) < 0
			: Results.Sum(r => DisplayAmount(r, column) ?? 0m) < 0)
			? "ubp-deduction"
			: null;

	/// <summary>قيمة البند للموظف: الخصم بسالب، وغياب البند شرطة.</summary>
	private string CellText(PayrollResult result,
		PayrollResultColumns.DisplayColumn column) =>
		DisplayAmount(result, column)?.ToString("N2") ?? "—";

	/// <summary>إجمالي عمود البند أسفل الجدول بإشارته المعروضة.</summary>
	private string ColumnTotalText(PayrollResultColumns.DisplayColumn column) =>
		(Results.Sum(r => DisplayAmount(r, column) ?? 0m)
			+ HiddenColumnAmount(column)).ToString("N2");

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
