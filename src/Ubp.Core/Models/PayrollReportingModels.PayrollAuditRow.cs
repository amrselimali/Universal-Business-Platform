using Ubp.Core.Models;

namespace Ubp.Core.Models;

public sealed class PayrollAuditRow
{
    public long Id { get; set; }
    public string TableName { get; set; } = "";
    public string RecordId { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Username { get; set; }
    public string? AuditAction { get; set; }
    public string? NewData { get; set; }
    public DateTime CreatedAt { get; set; }
}
