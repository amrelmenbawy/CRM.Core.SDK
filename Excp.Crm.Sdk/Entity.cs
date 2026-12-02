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

    /// <summary>Related records retrieved through <see cref="Messages.RetrieveRequest.RelatedEntitiesQuery"/>.</summary>
    public Dictionary<Relationship, EntityCollection> RelatedEntities { get; } = new();

    public object? this[string attributeName]
    {
        get => Attributes[attributeName];
        set => Attributes[attributeName] = value;
    }

    public bool Contains(string attributeName) => Attributes.ContainsKey(attributeName);

    public T? GetAttributeValue<T>(string attributeName)
        => Attributes.TryGetValue(attributeName, out var value) && value is T typed ? typed : default;

    /// <summary>A reference to this record, like the SDK's <c>Entity.ToEntityReference()</c>.</summary>
    public EntityReference ToEntityReference() => new(LogicalName, Id);
}

/// <summary>Attribute bag that keeps CRM's case-insensitive logical-name semantics.</summary>
public sealed class AttributeCollection : Dictionary<string, object?>
{
    public AttributeCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>Same as the SDK's <c>Attributes.Contains("name")</c>, which legacy code uses widely.</summary>
    public bool Contains(string attributeName) => ContainsKey(attributeName);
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
    public EntityCollection()
    {
    }

    public EntityCollection(IList<Entity> list) => Entities = new List<Entity>(list);

    public List<Entity> Entities { get; set; } = new();

    /// <summary>Logical name of the entities in the collection (the query's root entity).</summary>
    public string? EntityName { get; set; }

    /// <summary>True when CRM has more rows after this page; pass <see cref="PagingCookie"/> back to read them.</summary>
    public bool MoreRecords { get; set; }

    /// <summary>The paging cookie for the next page, as the SDK returns it (decoded &lt;cookie&gt; XML).</summary>
    public string? PagingCookie { get; set; }

    /// <summary>
    /// Total rows matching the query when <c>PagingInfo.ReturnTotalRecordCount</c> was set
    /// (CRM counts up to 5,000); -1 otherwise, like the SDK.
    /// </summary>
    public int TotalRecordCount { get; set; }

    /// <summary>True when the total exceeded the 5,000 rows CRM counts.</summary>
    public bool TotalRecordCountLimitExceeded { get; set; }

    public Entity this[int index]
    {
        get => Entities[index];
        set => Entities[index] = value;
    }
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
