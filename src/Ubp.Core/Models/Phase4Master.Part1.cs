namespace Ubp.Core.Models;

public sealed class PostingDefaultType
{
    public string Key { get; set; } = "";
    public string Module { get; set; } = "";
    public string? PartyType { get; set; }
    public bool IsRequired { get; set; }
    public short SortOrder { get; set; }
    public string LabelAr { get; set; } = "";
    public string? LabelEn { get; set; }
    public bool IsActive { get; set; } = true;
}
