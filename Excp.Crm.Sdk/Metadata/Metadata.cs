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

/// <summary>Mirror of Microsoft.Xrm.Sdk.Metadata.RelationshipType.</summary>
public enum RelationshipType
{
    OneToManyRelationship = 0,
    Default = 0,
    ManyToManyRelationship = 1
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Metadata.RelationshipMetadataBase.</summary>
public abstract class RelationshipMetadataBase
{
    public Guid? MetadataId { get; set; }

    public string? SchemaName { get; set; }

    public RelationshipType RelationshipType { get; set; }

    public bool? IsCustomRelationship { get; set; }

    public bool? IsManaged { get; set; }

    public bool? IsValidForAdvancedFind { get; set; }

    public string? IntroducedVersion { get; set; }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Metadata.OneToManyRelationshipMetadata (also used for N:1).</summary>
public sealed class OneToManyRelationshipMetadata : RelationshipMetadataBase
{
    public OneToManyRelationshipMetadata() => RelationshipType = RelationshipType.OneToManyRelationship;

    public string? ReferencedEntity { get; set; }

    public string? ReferencedAttribute { get; set; }

    public string? ReferencingEntity { get; set; }

    public string? ReferencingAttribute { get; set; }

    public string? ReferencedEntityNavigationPropertyName { get; set; }

    public string? ReferencingEntityNavigationPropertyName { get; set; }

    public bool? IsHierarchical { get; set; }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Metadata.ManyToManyRelationshipMetadata.</summary>
public sealed class ManyToManyRelationshipMetadata : RelationshipMetadataBase
{
    public ManyToManyRelationshipMetadata() => RelationshipType = RelationshipType.ManyToManyRelationship;

    public string? Entity1LogicalName { get; set; }

    public string? Entity2LogicalName { get; set; }

    public string? IntersectEntityName { get; set; }

    public string? Entity1IntersectAttribute { get; set; }

    public string? Entity2IntersectAttribute { get; set; }

    public string? Entity1NavigationPropertyName { get; set; }

    public string? Entity2NavigationPropertyName { get; set; }
}
