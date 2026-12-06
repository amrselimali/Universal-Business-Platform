using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// كود شاشة التسوية الضريبية السنوية.
/// الصلاحية مؤقتاً على شاشة تقارير المرتبات (PAYROLL_REPORTS) لحين تسجيل كود شاشة
/// مستقل لها في السجل — انظر تقرير التسليم.
/// </summary>
public partial class AnnualTaxSettlement
{
	/// <summary>نافذة اختيار السنة: السنة الحالية و9 سنوات سابقة (واجهة عرض فقط).</summary>
	private const int YearWindow = 10;

	private int _taxYear = DateTime.UtcNow.Year;
	private IReadOnlyList<int> _years = Array.Empty<int>();
	private Guid? _branchId;
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private AnnualTaxSettlementSummary? _summary;
	private bool _recording;
	private bool _exporting;
	private bool _subjectToTax = true;

	protected override string ScreenCode => ScreenCodes.PayrollAnnualTaxSettlement;

	protected override async Task OnLoadAsync()
	{
		var s = await CompanySettings.GetAsync();
		_subjectToTax = s.SubjectToPayrollTax;
		_years = Enumerable.Range(_taxYear - YearWindow + 1, YearWindow).Reverse().ToList();
		if (Actor is not null)
			_branches = await Branching.OptionsAsync(Actor);
		await LoadAsync();
	}

	private async Task LoadAsync()
	{
		if (Actor is null) return;
		try
		{
			_summary = await Settlement.GetSummaryAsync(_taxYear, _branchId, Actor);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
		}
	}

	/// <summary>
	/// تسجيل تسوية السنة: قيد تدقيق واحد يحمل لقطة الأرقام (بلا تعديل على الأرصدة).
	/// إعادة التسجيل مسموحة — القيد الأحدث هو الحالة السارية.
	/// </summary>
	private async Task RecordAsync()
	{
		if (_summary is null || Actor is null || _recording) return;
		var confirmed = await DialogService.ShowMessageBoxAsync(
			T.T("payroll.annual_tax_settlement.record_settlement"),
			T.T("payroll.annual_tax_settlement.record_confirm", _taxYear),
			yesText: T.T("payroll.annual_tax_settlement.record_settlement"),
			cancelText: T.T("common.cancel"));
		if (confirmed != true) return;
		_recording = true;
		try
		{
			_summary = await Settlement.RecordSettlementAsync(_taxYear, _branchId, Actor);
			Snackbar.Add(T.T("payroll.annual_tax_settlement.record_success"), Severity.Success);
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
		}
		finally
		{
			_recording = false;
		}
	}

	/// <summary>تصدير CSV: نفس نمط تنزيل الملفات في شاشات التقارير (ubpReports.saveFile).</summary>
	private async Task ExportAsync()
	{
		if (_summary is null || Actor is null || _exporting) return;
		_exporting = true;
		try
		{
			var csv = await Settlement.ExportCsvAsync(_taxYear, _branchId, Actor);
			await JS.InvokeVoidAsync("ubpReports.saveFile",
				$"annual-tax-settlement-{_taxYear}.csv", "text/csv",
				Convert.ToBase64String(Encoding.UTF8.GetBytes(csv)));
		}
		catch (Exception ex)
		{
			Snackbar.Add(ex.Message, Severity.Error);
		}
		finally
		{
			_exporting = false;
		}
	}

	private static string EmployeeLabel(AnnualTaxSettlementRow row) =>
		string.IsNullOrWhiteSpace(row.EmployeeCode)
			? row.EmployeeName
			: $"{row.EmployeeCode} — {row.EmployeeName}";

	private string StatusLabel(string status) => status switch
	{
		"OWES" => T.T("payroll.annual_tax_settlement.status_owes"),
		"CREDIT" => T.T("payroll.annual_tax_settlement.status_credit"),
		_ => T.T("payroll.annual_tax_settlement.status_settled")
	};
}
