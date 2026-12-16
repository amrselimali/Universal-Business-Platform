using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// شاشة فحوصات ومخرجات المرتبات (0288): بوابات قبل الحساب وفحوصات قبل
/// الاعتماد بحدود وشدّة من الشاشة، نطاقات أسعار الأصناف، إعدادات
/// المخرجات، والفئات النقدية — كل لوحة تحمل بياناتها.
/// </summary>
public partial class ValidationOutputs
{
	private IReadOnlyList<PayrollItem> _payrollItems = Array.Empty<PayrollItem>();
	private IReadOnlyList<ItemOption> _items = Array.Empty<ItemOption>();
	private IReadOnlyList<Account> _accounts = Array.Empty<Account>();
	private IReadOnlyList<ItemCategory> _categories = Array.Empty<ItemCategory>();

	protected override string ScreenCode => ScreenCodes.PayrollValidationOutputs;

	protected override async Task OnLoadAsync()
	{
		_payrollItems = await PayrollConfiguration.ListItemsAsync(true);
		_items = await Lookup.ItemsAsync(Actor!, null, take: 500);
		_accounts = await Lookup.PostableAccountsAsync(Actor!);
		_categories = await Lookup.ItemCategoriesAsync(Actor!);
	}
}
