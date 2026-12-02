namespace Excp.Crm.Sdk;

/// <summary>
/// Dependency-free mirrors of the Microsoft.Xrm.Sdk value types the legacy ISV pages use.
/// They keep the legacy code shape (Entity / EntityReference / OptionSetValue / Money) while
/// every operation is executed through the CRM Web API by the Web API organization service.
/// </summary>
public class Entity
{
    public Entity()
    {
    }

    public Entity(string logicalName) => LogicalName = logicalName;

    public Entity(string logicalName, Guid id)
    {
        LogicalName = logicalName;
        Id = id;
    }

    public string LogicalName { get; set; } = string.Empty;

    public Guid Id { get; set; }

    public AttributeCollection Attributes { get; set; } = new();

    /// <summary>Formatted display values returned by CRM, keyed by attribute logical name.</summary>
    public FormattedValueCollection FormattedValues { get; } = new();

    /// <summary>Related records retrieved through <see cref="RetrieveRequest.RelatedEntitiesQuery"/>.</summary>
    public Dictionary<Relationship, EntityCollection> RelatedEntities { get; } = new();

    public object? this[string attributeName]
    {
        get => Attributes[attributeName];
        set => Attributes[attributeName] = value;
    }

    public bool Contains(string attributeName) => Attributes.ContainsKey(attributeName);

    public T? GetAttributeValue<T>(string attributeName)
        => Attributes.TryGetValue(attributeName, out var value) && value is T typed ? typed : default;
}

/// <summary>Attribute bag that keeps CRM's case-insensitive logical-name semantics.</summary>
public sealed class AttributeCollection : Dictionary<string, object?>
{
    public AttributeCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

/// <summary>Formatted display values, mirroring the SDK's string-valued collection.</summary>
public sealed class FormattedValueCollection : Dictionary<string, string>
{
    public FormattedValueCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

public sealed class EntityReference
{
    public EntityReference()
    {
    }

    public EntityReference(string logicalName, Guid id)
    {
        LogicalName = logicalName;
        Id = id;
    }

    public EntityReference(string logicalName, Guid id, string? name) : this(logicalName, id) => Name = name;

    public string LogicalName { get; set; } = string.Empty;

    public Guid Id { get; set; }

    public string? Name { get; set; }
}

public sealed class OptionSetValue
{
    public OptionSetValue()
    {
    }

    public OptionSetValue(int value) => Value = value;

    public int Value { get; set; }
}

public sealed class Money
{
    public Money()
    {
    }

    public Money(decimal value) => Value = value;

    public decimal Value { get; set; }
}

public sealed class EntityCollection
{
    public List<Entity> Entities { get; set; } = new();

    public bool MoreRecords { get; set; }

    public string? PagingCookie { get; set; }

    public int TotalRecordCount { get; set; }
}

public sealed class Relationship
{
    public Relationship()
    {
    }

    public Relationship(string schemaName) => SchemaName = schemaName;

    public string SchemaName { get; set; } = string.Empty;

    public override bool Equals(object? obj)
        => obj is Relationship other
           && string.Equals(SchemaName, other.SchemaName, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(SchemaName ?? string.Empty);
}

public sealed class EntityReferenceCollection : List<EntityReference>
{
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.AliasedValue for link-entity columns.</summary>
public sealed class AliasedValue
{
    public AliasedValue()
    {
    }

    public AliasedValue(string entityLogicalName, string attributeLogicalName, object? value)
    {
        EntityLogicalName = entityLogicalName;
        AttributeLogicalName = attributeLogicalName;
        Value = value;
    }

    public string EntityLogicalName { get; set; } = string.Empty;

    public string AttributeLogicalName { get; set; } = string.Empty;

    public object? Value { get; set; }
}
