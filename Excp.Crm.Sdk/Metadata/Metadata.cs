namespace Excp.Crm.Sdk.Metadata;

// Minimal mirrors of Microsoft.Xrm.Sdk.Metadata types. Only the members ISV code reads
// are modelled; the Web API organization service fills them from EntityDefinitions.

public sealed class LocalizedLabel
{
    public string? Label { get; set; }

    public int LanguageCode { get; set; }
}

public sealed class Label
{
    public List<LocalizedLabel> LocalizedLabels { get; } = new();

    public LocalizedLabel? UserLocalizedLabel { get; set; }
}

public sealed class OptionMetadata
{
    public int? Value { get; set; }

    public Label Label { get; set; } = new();
}

public sealed class OptionSetMetadata
{
    public List<OptionMetadata> Options { get; } = new();
}

public class AttributeMetadata
{
    public string? LogicalName { get; set; }

    public string? AttributeType { get; set; }

    public Label DisplayName { get; set; } = new();

    public Label Description { get; set; } = new();
}

public class EnumAttributeMetadata : AttributeMetadata
{
    public OptionSetMetadata? OptionSet { get; set; }
}

public sealed class PicklistAttributeMetadata : EnumAttributeMetadata
{
}

public sealed class MultiSelectPicklistAttributeMetadata : EnumAttributeMetadata
{
}

public sealed class StateAttributeMetadata : EnumAttributeMetadata
{
}

public sealed class StatusAttributeMetadata : EnumAttributeMetadata
{
}

public sealed class StringAttributeMetadata : AttributeMetadata
{
    public int? MaxLength { get; set; }
}
