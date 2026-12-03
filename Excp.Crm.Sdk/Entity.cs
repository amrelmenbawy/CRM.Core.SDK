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

    /// <summary>
    /// Primary key. Virtual like the SDK's: CrmSvcUtil-generated classes override it and route the
    /// setter to their primary-key property.
    /// </summary>
    public virtual Guid Id { get; set; }

    public AttributeCollection Attributes { get; set; } = new();

    /// <summary>Formatted display values returned by CRM, keyed by attribute logical name.</summary>
    public FormattedValueCollection FormattedValues { get; } = new();

    /// <summary>Related records retrieved through <see cref="Messages.RetrieveRequest.RelatedEntitiesQuery"/>.</summary>
    public RelatedEntityCollection RelatedEntities { get; } = new();

    /// <summary>
    /// Row version, like the SDK's: the record's version number from the Web API's
    /// <c>@odata.etag</c> (W/"12345" → "12345"). Null when CRM did not return one.
    /// </summary>
    public string? RowVersion { get; set; }

    /// <summary>
    /// The SDK's WCF round-trip data (IExtensibleDataObject). Kept so code and AutoMapper profiles
    /// that name it compile; always null here and never sent to CRM.
    /// </summary>
    public object? ExtensionData { get; set; }

    /// <summary>Alternate-key values, like the SDK's. Not sent to CRM by this layer yet.</summary>
    public KeyAttributeCollection KeyAttributes { get; set; } = new();

    /// <summary>Change-tracking state, like the SDK's. Not used by this layer.</summary>
    public EntityState? EntityState { get; set; }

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

    /// <summary>
    /// Converts a late-bound record to an early-bound class, like the SDK's <c>ToEntity&lt;T&gt;()</c>:
    /// the result shares this record's attribute collection and copies its id, formatted values,
    /// related entities, key attributes and state. Returns this instance when it already is a
    /// <typeparamref name="T"/>. Throws when <typeparamref name="T"/> declares a different
    /// <see cref="Client.EntityLogicalNameAttribute"/> than this record's logical name.
    /// </summary>
    public T ToEntity<T>() where T : Entity
    {
        if (this is T same)
        {
            return same;
        }

        var expectedName = Client.EntityLogicalNameAttribute.Of(typeof(T));
        if (expectedName is not null
            && !string.IsNullOrEmpty(LogicalName)
            && !string.Equals(expectedName, LogicalName, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Cannot convert a '{LogicalName}' record to {typeof(T).Name}, which is the early-bound class for '{expectedName}'.");
        }

        T target;
        try
        {
            target = (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
        }
        catch (MissingMethodException ex)
        {
            throw new NotSupportedException(
                $"{typeof(T).Name} needs a parameterless constructor to be used with ToEntity<T>().", ex);
        }

        CopyTo(target);
        return target;
    }

    private void CopyTo(Entity target)
    {
        // Same order as the SDK: the generated Id setter writes the primary-key attribute into the
        // target's own collection, which is then replaced by this record's (shared) collection.
        target.Id = Id;
        if (!string.IsNullOrEmpty(LogicalName))
        {
            target.LogicalName = LogicalName;
        }

        target.Attributes = Attributes;
        target.KeyAttributes = KeyAttributes;
        target.EntityState = EntityState;
        target.RowVersion = RowVersion;
        target.FormattedValues.Clear();
        foreach (var formatted in FormattedValues)
        {
            target.FormattedValues[formatted.Key] = formatted.Value;
        }

        target.RelatedEntities.Clear();
        foreach (var related in RelatedEntities)
        {
            target.RelatedEntities[related.Key] = related.Value;
        }
    }

    /// <summary>Sets an attribute value; generated early-bound property setters call this.</summary>
    protected void SetAttributeValue(string attributeLogicalName, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(attributeLogicalName);
        Attributes[attributeLogicalName] = value;
    }

    /// <summary>
    /// The single related record (N:1) stored under the relationship, converted to
    /// <typeparamref name="TEntity"/>, or null. Generated navigation properties call this.
    /// </summary>
    protected TEntity? GetRelatedEntity<TEntity>(string relationshipSchemaName, EntityRole? primaryEntityRole)
        where TEntity : Entity
    {
        var related = GetRelatedCollection(relationshipSchemaName, primaryEntityRole);
        var first = related?.Entities.FirstOrDefault();
        return first?.ToEntity<TEntity>();
    }

    /// <summary>
    /// The related records (1:N or N:N) stored under the relationship, converted to
    /// <typeparamref name="TEntity"/>, or null. Generated navigation properties call this.
    /// </summary>
    protected IEnumerable<TEntity>? GetRelatedEntities<TEntity>(string relationshipSchemaName, EntityRole? primaryEntityRole)
        where TEntity : Entity
    {
        var related = GetRelatedCollection(relationshipSchemaName, primaryEntityRole);
        return related?.Entities.Select(entity => entity.ToEntity<TEntity>()).ToList();
    }

    /// <summary>Stores (or with null, removes) the single related record under the relationship.</summary>
    protected void SetRelatedEntity<TEntity>(string relationshipSchemaName, EntityRole? primaryEntityRole, TEntity? entity)
        where TEntity : Entity
        => SetRelatedEntities(relationshipSchemaName, primaryEntityRole, entity is null ? null : new[] { entity });

    /// <summary>Stores (or with null, removes) the related records under the relationship.</summary>
    protected void SetRelatedEntities<TEntity>(string relationshipSchemaName, EntityRole? primaryEntityRole, IEnumerable<TEntity>? entities)
        where TEntity : Entity
    {
        ArgumentException.ThrowIfNullOrEmpty(relationshipSchemaName);
        var key = new Relationship(relationshipSchemaName) { PrimaryEntityRole = primaryEntityRole };
        if (entities is null)
        {
            RelatedEntities.Remove(key);
            return;
        }

        var list = entities.Cast<Entity>().ToList();
        RelatedEntities[key] = new EntityCollection(list) { EntityName = list.FirstOrDefault()?.LogicalName };
    }

    private EntityCollection? GetRelatedCollection(string relationshipSchemaName, EntityRole? primaryEntityRole)
    {
        ArgumentException.ThrowIfNullOrEmpty(relationshipSchemaName);
        var key = new Relationship(relationshipSchemaName) { PrimaryEntityRole = primaryEntityRole };
        if (RelatedEntities.TryGetValue(key, out var exact))
        {
            return exact;
        }

        // Records retrieved through RelatedEntitiesQuery are usually keyed without a role
        // (new Relationship("name")); a generated property asks with one. Accept either.
        if (primaryEntityRole is not null
            && RelatedEntities.TryGetValue(new Relationship(relationshipSchemaName), out var withoutRole))
        {
            return withoutRole;
        }

        return null;
    }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.EntityState.</summary>
public enum EntityState
{
    Unchanged = 0,
    Created = 1,
    Changed = 2
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.KeyAttributeCollection.</summary>
public sealed class KeyAttributeCollection : Dictionary<string, object?>
{
    public KeyAttributeCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

/// <summary>Attribute bag that keeps CRM's case-insensitive logical-name semantics.</summary>
public sealed class AttributeCollection : Dictionary<string, object?>
{
    public AttributeCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>Same as the SDK's <c>Attributes.Contains("name")</c>, which legacy code uses widely.
    /// The parameter is named <c>key</c> like the SDK's, so <c>Contains(key: "...")</c> compiles.</summary>
    public bool Contains(string key) => ContainsKey(key);
}

/// <summary>Formatted display values, mirroring the SDK's string-valued collection.</summary>
/// <summary>
/// Mirror of Microsoft.Xrm.Sdk.RelatedEntityCollection: a dictionary keyed by relationship,
/// with the SDK's <see cref="Contains(Relationship)"/>.
/// </summary>
public sealed class RelatedEntityCollection : Dictionary<Relationship, EntityCollection>
{
    /// <summary>Same as <see cref="Dictionary{TKey, TValue}.ContainsKey"/> (the SDK's name for it).</summary>
    public bool Contains(Relationship key) => ContainsKey(key);
}

public sealed class FormattedValueCollection : Dictionary<string, string>
{
    public FormattedValueCollection() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>Same as the SDK's <c>FormattedValues.Contains("name")</c>.</summary>
    public bool Contains(string key) => ContainsKey(key);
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

    /// <summary>
    /// Which side of a self-referencing relationship the record is on, like the SDK's.
    /// Part of equality, as in the SDK.
    /// </summary>
    public EntityRole? PrimaryEntityRole { get; set; }

    public override bool Equals(object? obj)
        => obj is Relationship other
           && string.Equals(SchemaName, other.SchemaName, StringComparison.OrdinalIgnoreCase)
           && PrimaryEntityRole == other.PrimaryEntityRole;

    public override int GetHashCode()
        => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(SchemaName ?? string.Empty), PrimaryEntityRole);

    public override string ToString() => SchemaName;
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
