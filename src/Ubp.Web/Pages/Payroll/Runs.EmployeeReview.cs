using MudBlazor;

namespace Ubp.Web.Pages.Payroll;

/// <summary>مراجعة حالة حساب الموظف داخل نفس الدورة (0312): تعليق وموافقة
/// وتجاوز تُحفظ على سجل الدورة وتُعاد قراءتها منها بعد كل حفظ.</summary>
public partial class Runs
{
	private async Task CommentRunEmployeeAsync((Guid RowId, string? Comment) arg)
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			await PayrollRuns.CommentRunEmployeeAsync(_selectedRun.Id, arg.RowId, arg.Comment, Actor);
			_runEmployees = await PayrollRuns.ListRunEmployeesAsync(_selectedRun.Id);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task ApproveRunEmployeeAsync((Guid RowId, bool Value) arg)
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			await PayrollRuns.ApproveRunEmployeeAsync(_selectedRun.Id, arg.RowId, arg.Value, Actor);
			_runEmployees = await PayrollRuns.ListRunEmployeesAsync(_selectedRun.Id);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task OverrideRunEmployeeAsync((Guid RowId, bool Value) arg)
	{
		if (_selectedRun is null || Actor is null) return;
		try
		{
			await PayrollRuns.OverrideRunEmployeeAsync(_selectedRun.Id, arg.RowId, arg.Value, Actor);
			_runEmployees = await PayrollRuns.ListRunEmployeesAsync(_selectedRun.Id);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
