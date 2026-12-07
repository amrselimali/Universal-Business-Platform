using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Web.Services;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// حوار «ربط أعمدة إكسل ماكينة البصمة بأعمدة النظام» (شاشة إعدادات الحضور):
/// يُرفع شيت المصدر (فارغاً بالترويسة أو بعينة) فتُعرض أعمدته برقم كل عمود (ID)،
/// ويُختار لكل حقل في النظام العمود المقابل — ويُحفظ كملف ربط افتراضي للماكينة
/// (attendance_import_profiles) ليستخدمه استيراد الملفات تلقائياً.
/// </summary>
public partial class AttendanceColumnMappingDialog
{
	[CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = default!;

	/// <summary>الماكينة المحددة مسبقاً من شاشة إعدادات الحضور (اختيارية).</summary>
	[Parameter] public Guid? DeviceId { get; set; }

	private IReadOnlyList<AttendanceDevice> _devices = Array.Empty<AttendanceDevice>();
	private Guid? _deviceId;
	private string? _fileName;
	private byte[]? _fileBytes;
	private IReadOnlyList<string> _headers = Array.Empty<string>();
	private Dictionary<string, string> _mapping = new(StringComparer.OrdinalIgnoreCase);
	private bool _busy;

	protected override async Task OnInitializedAsync()
	{
		_devices = await Devices.ListDevicesAsync();
		_deviceId = DeviceId ?? _devices.FirstOrDefault()?.Id;
		if (_deviceId is not null) await LoadProfileAsync(_deviceId.Value);
	}

	private static string FieldLabel(string field) => field switch
	{
		AttendanceFileImportFields.DeviceEmployeeCode => "كود الموظف لدى الماكينة",
		AttendanceFileImportFields.EventTime => "وقت الحدث",
		AttendanceFileImportFields.Direction => "الاتجاه (دخول/خروج)",
		AttendanceFileImportFields.DeviceRecordNo => "رقم سجل الجهاز",
		_ => field
	};

	/// <summary>رقم العمود (ID) داخل الملف — يبدأ من 1 كما يظهر في إكسل.</summary>
	private string ColumnId(string header)
	{
		var index = _headers.ToList().FindIndex(h =>
			string.Equals(h, header, StringComparison.OrdinalIgnoreCase));
		return index < 0 ? "—" : (index + 1).ToString();
	}

	private string MappedField(string header)
	{
		var field = _mapping.FirstOrDefault(pair =>
			string.Equals(pair.Value, header, StringComparison.OrdinalIgnoreCase)).Key;
		return string.IsNullOrWhiteSpace(field) ? "—" : FieldLabel(field);
	}

	/// <summary>الحقول المطلوبة التي لم يُربط لها عمود موجود في الملف.</summary>
	private IReadOnlyList<string> MissingRequired =>
		AttendanceFileImportFields.Required
			.Where(code => !_mapping.TryGetValue(code, out var header) ||
							string.IsNullOrWhiteSpace(header) || !_headers.Contains(header))
			.ToList();

	private async Task LoadProfileAsync(Guid deviceId)
	{
		var profiles = await Devices.ListImportProfilesAsync(deviceId);
		var defaultProfile = profiles.FirstOrDefault(p => p.IsDefault) ?? profiles.FirstOrDefault();
		if (defaultProfile is not null)
			_mapping = new Dictionary<string, string>(defaultProfile.Mapping, StringComparer.OrdinalIgnoreCase);
	}

	private async Task OnDeviceChangedAsync(Guid? deviceId)
	{
		_deviceId = deviceId;
		_mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (deviceId is not null) await LoadProfileAsync(deviceId.Value);
	}

	private async Task OnFileSelectedAsync(InputFileChangeEventArgs e)
	{
		var file = e.File;
		if (file is null) return;
		_busy = true;
		try
		{
			await using var stream = file.OpenReadStream(AttendanceFileImportService.MaxFileBytes);
			using var memory = new MemoryStream();
			await stream.CopyToAsync(memory);
			_fileBytes = memory.ToArray();
			_fileName = file.Name;
			// معاينة بلا ربط لاكتشاف ترويسة الملف فقط (الأخطاء هنا غير مهمة).
			await using var probe = new MemoryStream(_fileBytes);
			var preview = await FileImport.PreviewAsync(probe, file.Name,
				new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
			_headers = preview.Headers;
			// اقتراح الربط التلقائي بالأسماء المطابقة، مع الحفاظ على المحفوظ سابقاً.
			foreach (var (field, header) in AttendanceFileImportService.SuggestMapping(_headers))
				if (!_mapping.ContainsKey(field)) _mapping[field] = header;
			// إزالة أي ربط لعمود غير موجود في الملف الجديد.
			foreach (var field in _mapping.Keys.ToList())
				if (!_headers.Contains(_mapping[field])) _mapping.Remove(field);
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private void OnMappingChanged(string field, string? header)
	{
		if (string.IsNullOrWhiteSpace(header)) _mapping.Remove(field);
		else _mapping[field] = header;
	}

	private async Task SaveAsync()
	{
		if (_deviceId is not { } deviceId || _mapping.Count == 0) return;
		_busy = true;
		try
		{
			var actor = await UserContext.GetAsync();
			await Devices.UpsertImportProfileAsync(new AttendanceImportProfile
			{
				Id = Guid.NewGuid(),
				DeviceId = deviceId,
				Name = "افتراضي",
				Mapping = new Dictionary<string, string>(_mapping),
				IsDefault = true
			}, actor?.UserId);
			Snackbar.Add("تم حفظ ربط أعمدة الملف للماكينة.", Severity.Success);
			MudDialog.Close(DialogResult.Ok(true));
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _busy = false; }
	}

	private void Cancel() => MudDialog.Cancel();
}
