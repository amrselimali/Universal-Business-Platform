namespace Ubp.Core.Models;

public sealed class CustomFieldDefinition
{
    public Guid Id { get; set; }
    public string EntityName { get; set; } = "";
    public string FieldKey { get; set; } = "";
    public string LabelAr { get; set; } = "";
    public string? LabelEn { get; set; }
    public string DataType { get; set; } = "text";
    public List<string> Options { get; set; } = new();
    public bool IsRequired { get; set; }
    /// <summary>القيمة لا تتكرر بين عملاء نفس الفرع/النطاق (مثل الكود الورقي) — 0224.</summary>
    public bool IsUniqueInBranch { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; } = 1;
}

public sealed class CustomFieldInput
{
    public string EntityName { get; set; } = "";
    public string FieldKey { get; set; } = "";
    public string LabelAr { get; set; } = "";
    public string? LabelEn { get; set; }
    public string DataType { get; set; } = "text";
    public List<string> Options { get; set; } = new();
    public bool IsRequired { get; set; }
    /// <summary>القيمة لا تتكرر بين عملاء نفس الفرع/النطاق (مثل الكود الورقي) — 0224.</summary>
    public bool IsUniqueInBranch { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
