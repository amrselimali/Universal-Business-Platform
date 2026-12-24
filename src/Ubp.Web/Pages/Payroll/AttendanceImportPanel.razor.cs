using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor;
using Ubp.Application.Services;
using Ubp.Core.Contracts;
using Ubp.Core.Models;
using Ubp.Core.Results;
using Ubp.Core.Security;

namespace Ubp.Web.Pages.Payroll;

/// <summary>
/// قسم الاستيراد داخل شاشة الحضور والانصراف: سحب أون لاين (Pull) + استيراد ملف
/// Excel/CSV — منقول من شاشة أجهزة الحضور مع إضافة زر الصب أون لاين بجانب
/// التسجيل اليدوي. كلاهما يمر عبر نفس خدمة الاستقبال (منع تكرار/سجل/يوميات).
/// </summary>
public partial class AttendanceImportPanel
{
	[Inject] private ISnackbar Snackbar { get; set; } = default!;

	/// <summary>الفاعل من الصفحة الحاضنة (بعد تحقق الصلاحية).</summary>
	[Parameter] public ActorContext? Actor { get; set; }

	/// <summary>يُنادى بعد أي استيراد ناجح حتى تحدّث الصفحة جدول اليوميات.</summary>
	[Parameter] public EventCallback OnImported { get; set; }

	private IReadOnlyList<AttendanceDevice> _devices = Array.Empty<AttendanceDevice>();
	private Guid? _deviceId;
	// -- سحب أون لاين --
	private bool _pullBusy;
	private string? _pullMessage;
	private bool _pullOk;
	// -- استيراد ملفات (0255) --
	private string? _importFileName;
	private byte[]? _importBytes;
	private AttendanceFileImportPreview? _importPreview;
	private Dictionary<string, string> _mapping = new(StringComparer.OrdinalIgnoreCase);
	private bool _importBusy;
	private IReadOnlyList<AttendanceImportBatch> _batches = Array.Empty<AttendanceImportBatch>();
	private bool _cancelVisible;
	private AttendanceImportBatch? _cancelBatch;
	private string _cancelReason = "";

	protected override async Task OnInitializedAsync()
	{
		var devices = await Devices.ListDevicesAsync();
		_devices = devices.Where(d => d.IsActive).ToList();
		if (_devices.Count > 0) await OnDeviceChangedAsync(_devices[0].Id);
		await LoadBatchesAsync();
	}

	private async Task OnDeviceChangedAsync(Guid? deviceId)
	{
		_deviceId = deviceId;
		_importPreview = null;
		_importBytes = null;
		_importFileName = null;
		_pullMessage = null;
		_mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (deviceId is null) return;
		// ملف تعريف الربط الافتراضي المحفوظ لهذا الجهاز (نفس سلوك شاشة الأجهزة).
		var profiles = await Devices.ListImportProfilesAsync(deviceId.Value);
		var defaultProfile = profiles.FirstOrDefault(p => p.IsDefault) ?? profiles.FirstOrDefault();
		if (defaultProfile is not null)
			_mapping = new Dictionary<string, string>(defaultProfile.Mapping, StringComparer.OrdinalIgnoreCase);
	}

	private async Task PullAsync()
	{
		if (_deviceId is not { } deviceId) return;
		_pullBusy = true;
		try
		{
			var result = await Sync.SyncDeviceAsync(deviceId, "manual");
			_pullOk = result.Success;
			_pullMessage = result.Message ?? (result.Success ? "تمت المزامنة." : "فشلت المزامنة.");
			Snackbar.Add(_pullMessage, result.Success ? Severity.Success : Severity.Warning);
			if (result.Success) await OnImported.InvokeAsync();
		}
		catch (Exception ex)
		{
			_pullOk = false;
			_pullMessage = ex.Message;
			Snackbar.Add(ex.Message, Severity.Error);
		}
		finally { _pullBusy = false; }
	}

	private async Task OnImportFileAsync(InputFileChangeEventArgs e)
	{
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
		if (_deviceId is not { } deviceId || _mapping.Count == 0) return;
		try
		{
			await Devices.UpsertImportProfileAsync(new AttendanceImportProfile
			{
				Id = Guid.NewGuid(),
				DeviceId = deviceId,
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
		if (_deviceId is not { } deviceId || _importPreview is null) return;
		_importBusy = true;
		try
		{
			var device = _devices.FirstOrDefault(d => d.Id == deviceId)
				?? await Devices.GetDeviceAsync(deviceId);
			if (device is null) { Snackbar.Add("الجهاز غير موجود.", Severity.Warning); return; }
			var response = await FileImport.ExecuteAsync(device, _importPreview, Actor);
			var accepted = response.Results.Count(r => r.Accepted);
			var rejected = response.Results.Count - accepted;
			var locked = response.Results.Count(r => r.Reason == AttendanceIngestReasons.AttendanceDayLocked);
			var reopened = response.Results.Count(r => r.Reason == AttendanceIngestReasons.AcceptedDayReopened);
			var message = $"تم الاستيراد: مقبول {accepted}، مرفوض {rejected}.";
			if (locked > 0) message += $" منها {locked} على أيام معتمدة/مقفولة لم تتغير.";
			if (reopened > 0) message += $" و{reopened} أعادت أياماً معالَجة إلى خام لتغيّر ساعاتها.";
			Snackbar.Add(message, locked > 0 ? Severity.Warning : Severity.Success);
			await LoadBatchesAsync();
			_importPreview = null;
			_importBytes = null;
			_importFileName = null;
			await OnImported.InvokeAsync();
		}
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
		finally { _importBusy = false; }
	}
	private async Task LoadBatchesAsync()
	{
		if (Actor is null) return;
		try { _batches = await Corrections.ListBatchesAsync(Actor, _deviceId); }
		catch { _batches = Array.Empty<AttendanceImportBatch>(); }
	}

	private void AskCancelBatch(AttendanceImportBatch batch)
	{
		_cancelBatch = batch;
		_cancelReason = "";
		_cancelVisible = true;
	}

	private async Task ConfirmCancelBatchAsync()
	{
		if (_cancelBatch is null || Actor is null) return;
		if (string.IsNullOrWhiteSpace(_cancelReason))
		{ Snackbar.Add("السبب إلزامي.", Severity.Warning); return; }
		_cancelVisible = false;
		try
		{
			var cancelled = await Corrections.CancelBatchAsync(_cancelBatch.Id, _cancelReason, Actor);
			Snackbar.Add($"أُلغيت الدفعة: {cancelled} بصمة، وفُرِّغت يومياتها.", Severity.Success);
			await LoadBatchesAsync();
			await OnImported.InvokeAsync();
		}
		catch (AppException ex) { Snackbar.Add(T.T(ex.Code), Severity.Error); }
		catch (Exception ex) { Snackbar.Add(ex.Message, Severity.Error); }
	}
}
