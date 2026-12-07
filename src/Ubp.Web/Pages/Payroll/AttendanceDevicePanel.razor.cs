using Microsoft.AspNetCore.Components;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قسم «ماكينات البصمة» داخل شاشة إعدادات الحضور: تسجيل الأجهزة ومفاتيح API،
/// ربط أكواد الموظفين، إعدادات المزامنة عبر الإنترنت وسجل الاستقبال.
/// استيراد البصمة (Pull / Excel) انتقل إلى شاشة الحضور والانصراف.
/// </summary>
public partial class AttendanceDevicePanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;
	[Inject] private IDialogService DialogService { get; set; } = default!;

	/// <summary>الفاعل من الصفحة الحاضنة (بعد تحقق الصلاحية) — يُستخدم في createdBy/updatedBy.</summary>
	[Parameter] public ActorContext? Actor { get; set; }

	private IReadOnlyList<AttendanceDevice> _devices = Array.Empty<AttendanceDevice>();
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<AttendanceIngestLogRow> _log = Array.Empty<AttendanceIngestLogRow>();
	private AttendanceDevice? _selected;
	private string _code = "";
	private string _name = "";
	private Guid? _branchId;
	private string? _newApiKey;
	// -- مزامنة (0255) --
	private string _syncUrl = "";
	private string _authKind = "none";
	private string _authSecret = "";
	private string _authHeaderName = "";
	private string _adapterKey = "generic-http-json";
	private int _intervalMinutes = 60;
	private bool _syncEnabled;
	private bool _syncBusy;
	private string? _syncMessage;
	private bool _syncOk;
	private IReadOnlyList<AttendanceSyncRun> _syncRuns = Array.Empty<AttendanceSyncRun>();

	protected override async Task OnInitializedAsync()
	{
		_devices = await Devices.ListDevicesAsync();
		_branches = await Branches.ListAllActiveAsync();
	}

	/// <summary>
	/// فتح حوار «ربط أعمدة إكسل ماكينة البصمة بأعمدة النظام»: يُرفع شيت المصدر فتُعرض
	/// أعمدته بأرقامها (ID) ويُختار لكل حقل في النظام العمود المقابل ويُحفظ ربطاً افتراضياً.
	/// </summary>
	private async Task OpenColumnMappingAsync()
	{
		var parameters = new DialogParameters
		{
			[nameof(AttendanceColumnMappingDialog.DeviceId)] = _selected?.Id
		};
		var dialog = await DialogService.ShowAsync<AttendanceColumnMappingDialog>(
			"ربط أعمدة إكسل ماكينة البصمة", parameters,
			new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true, CloseButton = true });
		await dialog.Result;
	}

	private async Task SaveDeviceAsync()
	{
		if (string.IsNullOrWhiteSpace(_code) || string.IsNullOrWhiteSpace(_name))
		{ Snackbar.Add("كود الجهاز واسمه مطلوبان.", Severity.Warning); return; }
		try
		{
			var (device, rawKey) = await Ingest.CreateDeviceAsync(_code, _name, _branchId, Actor?.UserId);
			_newApiKey = rawKey;
			_devices = await Devices.ListDevicesAsync();
			_code = "";
			_name = "";
			_branchId = null;
			Snackbar.Add("تم حفظ الجهاز. انسخ المفتاح المعروض الآن — لن يظهر مرة أخرى.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task ToggleDeviceAsync(AttendanceDevice device)
	{
		try
		{
			await Devices.SetDeviceActiveAsync(device.Id, !device.IsActive);
			_devices = await Devices.ListDevicesAsync();
			Snackbar.Add(device.IsActive ? "تم إيقاف الجهاز — ستُرفَض أحداثه." : "تم تفعيل الجهاز.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task SelectDeviceAsync(AttendanceDevice device)
	{
		_selected = device;
		_log = await Devices.ListRecentIngestLogAsync(device.Id);
		_syncRuns = await Devices.ListRecentSyncRunsAsync(device.Id);
		_syncMessage = null;
		var settings = await Devices.GetSyncSettingsAsync(device.Id);
		_syncUrl = settings?.SyncUrl ?? "";
		_authKind = settings?.AuthKind ?? "none";
		_authSecret = settings?.AuthSecret ?? "";
		_authHeaderName = settings?.AuthHeaderName ?? "";
		_adapterKey = settings?.AdapterKey ?? "generic-http-json";
		_intervalMinutes = settings?.IntervalMinutes ?? 60;
		_syncEnabled = settings?.IsEnabled ?? false;
		if (settings is not null)
		{
			_syncMessage = settings.LastSyncAt is null ? null
				: $"آخر مزامنة: {settings.LastSyncAt:yyyy-MM-dd HH:mm} — {settings.LastSyncStatus} (مقبول {settings.LastSyncAccepted}، مرفوض {settings.LastSyncRejected})";
			_syncOk = settings.LastSyncStatus == "ok";
		}
	}

	/// <summary>يحفظ إعدادات المزامنة؛ يعيد true عند النجاح حتى يُغلق المُنادي منطقة الإدارة.</summary>
	private async Task<bool> SaveSyncSettingsAsync()
	{
		if (_selected is null) return false;
		_syncBusy = true;
		try
		{
			await Sync.SaveSettingsAsync(new AttendanceDeviceSyncSettings
			{
				DeviceId = _selected.Id,
				SyncUrl = _syncUrl.Trim(),
				AuthKind = _authKind,
				AuthSecret = string.IsNullOrWhiteSpace(_authSecret) ? null : _authSecret.Trim(),
				AuthHeaderName = string.IsNullOrWhiteSpace(_authHeaderName) ? null : _authHeaderName.Trim(),
				AdapterKey = string.IsNullOrWhiteSpace(_adapterKey) ? "generic-http-json" : _adapterKey.Trim(),
				IntervalMinutes = _intervalMinutes,
				IsEnabled = _syncEnabled
			}, Actor?.UserId);
			_syncMessage = "تم حفظ إعدادات المزامنة.";
			_syncOk = true;
			Snackbar.Add(_syncMessage, Severity.Success);
			return true;
		}
		catch (Exception ex)
		{
			_syncMessage = ex.Message;
			_syncOk = false;
			Snackbar.Add(ex.Message, Severity.Error);
			return false;
		}
		finally { _syncBusy = false; }
	}

	private async Task SyncNowAsync()
	{
		if (_selected is null) return;
		_syncBusy = true;
		try
		{
			var result = await Sync.SyncDeviceAsync(_selected.Id, "manual");
			_syncMessage = result.Message;
			_syncOk = result.Success;
			_syncRuns = await Devices.ListRecentSyncRunsAsync(_selected.Id);
			_log = await Devices.ListRecentIngestLogAsync(_selected.Id);
			Snackbar.Add(result.Message ?? "", result.Success ? Severity.Success : Severity.Warning);
		}
		catch (Exception ex)
		{
			_syncMessage = ex.Message;
			_syncOk = false;
			Snackbar.Add(ex.Message, Severity.Error);
		}
		finally { _syncBusy = false; }
	}

	/// <summary>يحفظ تعديلات الجهاز ثم يغلق منطقة الإدارة ويعود لجدول الأجهزة.</summary>
	private async Task SaveAndCloseAsync()
	{
		var saved = await SaveSyncSettingsAsync();
		if (saved) CloseManage();
	}

	/// <summary>إغلاق منطقة الإدارة بلا حفظ (القيم تُعاد قراءتها عند فتح الجهاز مرة أخرى).</summary>
	private void CloseManage()
	{
		_selected = null;
		_syncMessage = null;
		_syncRuns = Array.Empty<AttendanceSyncRun>();
		_log = Array.Empty<AttendanceIngestLogRow>();
	}
}


