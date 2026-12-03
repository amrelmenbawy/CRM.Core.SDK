using System.Reflection;

namespace Excp.Crm.Sdk
{
    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.EntityRole: the side of a relationship a record is on.
    /// Generated navigation properties pass it to the related-entity helpers on <see cref="Entity"/>.
    /// </summary>
    public enum EntityRole
    {
        Referencing = 0,
        Referenced = 1
    }

    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.AttributeLogicalNameAttribute: maps a generated property to
    /// the CRM attribute it reads and writes.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class AttributeLogicalNameAttribute : Attribute
    {
        public AttributeLogicalNameAttribute(string logicalName)
        {
            ArgumentException.ThrowIfNullOrEmpty(logicalName);
            LogicalName = logicalName;
        }

        public string LogicalName { get; }
    }

    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.RelationshipSchemaNameAttribute: maps a generated navigation
    /// property to the relationship (and, for self-referencing ones, the side) it represents.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class RelationshipSchemaNameAttribute : Attribute
    {
        public RelationshipSchemaNameAttribute(string schemaName)
        {
            ArgumentException.ThrowIfNullOrEmpty(schemaName);
            SchemaName = schemaName;
        }

        public RelationshipSchemaNameAttribute(string schemaName, EntityRole primaryEntityRole) : this(schemaName)
            => PrimaryEntityRole = primaryEntityRole;

        public string SchemaName { get; }

        public EntityRole? PrimaryEntityRole { get; }

        public Relationship Relationship => new(SchemaName) { PrimaryEntityRole = PrimaryEntityRole };
    }
}

namespace Excp.Crm.Sdk.Client
{
    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.Client.EntityLogicalNameAttribute: the CRM entity a generated
    /// early-bound class represents. <see cref="Entity.ToEntity{T}"/> checks it.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    public sealed class EntityLogicalNameAttribute : Attribute
    {
        public EntityLogicalNameAttribute(string logicalName)
        {
            ArgumentException.ThrowIfNullOrEmpty(logicalName);
            LogicalName = logicalName;
        }

        public string LogicalName { get; }

        /// <summary>The logical name declared on <paramref name="type"/>, or null when it has none.</summary>
        public static string? Of(Type type)
            => type.GetCustomAttribute<EntityLogicalNameAttribute>(inherit: false)?.LogicalName;
    }

    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.Client.ProxyTypesAssemblyAttribute. Generated code marks its
    /// assembly with it. This layer does not need it (results are converted with
    /// <see cref="Entity.ToEntity{T}"/>), so it is accepted and ignored.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
    public sealed class ProxyTypesAssemblyAttribute : Attribute
    {
    }
}
