using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>كود مكوّن AttendanceDevices — مفصول عن الوسم (تقسيم سقف 300 سطر، لا تغيير سلوك).</summary>
public partial class AttendanceDevices
{
	private IReadOnlyList<AttendanceDevice> _devices = Array.Empty<AttendanceDevice>();
	private IReadOnlyList<Branch> _branches = Array.Empty<Branch>();
	private IReadOnlyList<Employee> _employees = Array.Empty<Employee>();
	private IReadOnlyList<AttendanceDeviceEmployeeCode> _mappings = Array.Empty<AttendanceDeviceEmployeeCode>();
	private IReadOnlyList<AttendanceIngestLogRow> _log = Array.Empty<AttendanceIngestLogRow>();
	private AttendanceDevice? _selected;
	private string _code = "";
	private string _name = "";
	private Guid? _branchId;
	private string? _newApiKey;
	private string _deviceEmployeeCode = "";
	private Guid? _employeeId;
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
	// -- استيراد ملفات (0255) --
	private string? _importFileName;
	private byte[]? _importBytes;
	private AttendanceFileImportPreview? _importPreview;
	private Dictionary<string, string> _mapping = new(StringComparer.OrdinalIgnoreCase);
	private bool _importBusy;
	protected override string ScreenCode => ScreenCodes.PayrollAttendanceDevices;

	protected override async Task OnLoadAsync()
	{
		_devices = await Devices.ListDevicesAsync();
		_branches = await Branches.ListAllActiveAsync();
		_employees = await Employees.ListOptionsAsync();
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
		_mappings = await Devices.ListMappingsAsync(device.Id);
		_log = await Devices.ListRecentIngestLogAsync(device.Id);
		_syncRuns = await Devices.ListRecentSyncRunsAsync(device.Id);
		_importPreview = null;
		_importBytes = null;
		_importFileName = null;
		_mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
		var profiles = await Devices.ListImportProfilesAsync(device.Id);
		var defaultProfile = profiles.FirstOrDefault(p => p.IsDefault) ?? profiles.FirstOrDefault();
		if (defaultProfile is not null)
			_mapping = new Dictionary<string, string>(defaultProfile.Mapping, StringComparer.OrdinalIgnoreCase);
	}

	private async Task SaveSyncSettingsAsync()
	{
		if (_selected is null) return;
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
		}
		catch (Exception ex)
		{
			_syncMessage = ex.Message;
			_syncOk = false;
			Snackbar.Add(ex.Message, Severity.Error);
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

	private async Task OnImportFileAsync(InputFileChangeEventArgs e)
	{
		if (_selected is null) return;
		var file = e.File;
		if (file is null) return;
		_importFileName = file.Name;
		_importBusy = true;
		try
		{
			await using var stream = file.OpenReadStream(AttendanceFileImportService.MaxFileBytes);
			using var memory = new MemoryStream();
			await stream.CopyToAsync(memory);
			_importBytes = memory.ToArray();
			// معاينة أولى بلا ربط لاكتشاف الترويسة، ثم اقتراح الربط التلقائي.
			await using var probe = new MemoryStream(_importBytes);
			var probePreview = await FileImport.PreviewAsync(probe, file.Name, _mapping);
			if (probePreview.Headers.Count > 0)
			{
				var suggested = AttendanceFileImportService.SuggestMapping(probePreview.Headers);
				foreach (var (field, header) in suggested)
					if (!_mapping.ContainsKey(field)) _mapping[field] = header;
			}
			await RefreshImportPreviewAsync();
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _importBusy = false; }
	}

	private async Task OnMappingChanged(string field, string? header)
	{
		if (string.IsNullOrWhiteSpace(header)) _mapping.Remove(field);
		else _mapping[field] = header;
		await RefreshImportPreviewAsync();
	}

	private async Task RefreshImportPreviewAsync()
	{
		if (_importBytes is null || _importFileName is null) return;
		await using var stream = new MemoryStream(_importBytes);
		_importPreview = await FileImport.PreviewAsync(stream, _importFileName, _mapping);
	}

	private async Task SaveImportProfileAsync()
	{
		if (_selected is null || _mapping.Count == 0) return;
		try
		{
			await Devices.UpsertImportProfileAsync(new AttendanceImportProfile
			{
				Id = Guid.NewGuid(),
				DeviceId = _selected.Id,
				Name = "افتراضي",
				Mapping = new Dictionary<string, string>(_mapping),
				IsDefault = true
			}, Actor?.UserId);
			Snackbar.Add("تم حفظ ربط الأعمدة كملف افتراضي لهذا الجهاز.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}

	private async Task ExecuteImportAsync()
	{
		if (_selected is null || _importPreview is null) return;
		_importBusy = true;
		try
		{
			var response = await FileImport.ExecuteAsync(_selected, _importPreview);
			var accepted = response.Results.Count(r => r.Accepted);
			var rejected = response.Results.Count - accepted;
			Snackbar.Add($"تم الاستيراد: مقبول {accepted}، مرفوض {rejected}.", Severity.Success);
			_log = await Devices.ListRecentIngestLogAsync(_selected.Id);
			_importPreview = null;
			_importBytes = null;
			_importFileName = null;
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _importBusy = false; }
	}

	private async Task SaveMappingAsync()
	{
		if (_selected is null || string.IsNullOrWhiteSpace(_deviceEmployeeCode) || _employeeId is null)
		{ Snackbar.Add("كود الماكينة وموظف النظام مطلوبان.", Severity.Warning); return; }
		try
		{
			await Devices.UpsertMappingAsync(_selected.Id, _deviceEmployeeCode.Trim(), _employeeId.Value, Actor?.UserId);
			_mappings = await Devices.ListMappingsAsync(_selected.Id);
			_deviceEmployeeCode = "";
			_employeeId = null;
			Snackbar.Add("تم حفظ الربط.", Severity.Success);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
