using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Metadata;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Sdk.Messages;

// Requests/responses the ISV code uses. The Microsoft SDK splits these between
// Microsoft.Xrm.Sdk.Messages and Microsoft.Crm.Sdk.Messages; both map to this namespace.

public sealed class RetrieveRequest : OrganizationRequest
{
    public RetrieveRequest() : base("Retrieve")
    {
    }

    public EntityReference Target { get; set; } = new();

    public ColumnSet ColumnSet { get; set; } = new(false);

    /// <summary>Relationship queries whose results are attached to <see cref="Entity.RelatedEntities"/>.</summary>
    public RelationshipQueryCollection RelatedEntitiesQuery { get; set; } = new();
}

public sealed class RetrieveResponse : OrganizationResponse
{
    public Entity Entity => (Entity)Results["Entity"]!;
}

public sealed class RetrieveMultipleRequest : OrganizationRequest
{
    public RetrieveMultipleRequest() : base("RetrieveMultiple")
    {
    }

    public QueryBase Query { get; set; } = new QueryExpression();
}

public sealed class RetrieveMultipleResponse : OrganizationResponse
{
    public EntityCollection EntityCollection => (EntityCollection)Results["EntityCollection"]!;
}

public sealed class CreateRequest : OrganizationRequest
{
    public CreateRequest() : base("Create")
    {
    }

    public Entity Target { get; set; } = new();
}

public sealed class CreateResponse : OrganizationResponse
{
    public Guid id => (Guid)Results["id"]!;
}

public sealed class UpdateRequest : OrganizationRequest
{
    public UpdateRequest() : base("Update")
    {
    }

    public Entity Target { get; set; } = new();
}

public sealed class DeleteRequest : OrganizationRequest
{
    public DeleteRequest() : base("Delete")
    {
    }

    public EntityReference Target { get; set; } = new();
}

public sealed class ExecuteMultipleRequest : OrganizationRequest
{
    public ExecuteMultipleRequest() : base("ExecuteMultiple")
    {
    }

    public ExecuteMultipleSettings Settings { get; set; } = new();

    public OrganizationRequestCollection Requests { get; set; } = new();
}

public sealed class ExecuteMultipleResponse : OrganizationResponse
{
    public List<ExecuteMultipleResponseItem> Responses { get; } = new();

    /// <summary>True when at least one request failed, like the SDK's <c>IsFaulted</c>.</summary>
    public bool IsFaulted => Responses.Exists(item => item.Fault is not null);
}

public sealed class ExecuteWorkflowRequest : OrganizationRequest
{
    public ExecuteWorkflowRequest() : base("ExecuteWorkflow")
    {
    }

    public Guid EntityId { get; set; }

    public Guid WorkflowId { get; set; }
}

public sealed class ExecuteWorkflowResponse : OrganizationResponse
{
    /// <summary>The system job (asyncoperation) id CRM created, or <see cref="Guid.Empty"/> if CRM did not return it.</summary>
    public Guid Id => Results.TryGetValue("Id", out var value) && value is Guid id ? id : Guid.Empty;
}

public sealed class CalculateRollupFieldRequest : OrganizationRequest
{
    public CalculateRollupFieldRequest() : base("CalculateRollupField")
    {
    }

    public EntityReference Target { get; set; } = new();

    public string FieldName { get; set; } = string.Empty;
}

public sealed class CalculateRollupFieldResponse : OrganizationResponse
{
    /// <summary>The target record with the recalculated rollup column, like the SDK's response.</summary>
    public Entity Entity => (Entity)Results["Entity"]!;

    /// <summary>
    /// Kept for code written against earlier versions of this layer: the rollup value as a
    /// decimal (Money is unwrapped), or 0 when the column is empty or not numeric.
    /// </summary>
    public decimal CalculateRollupField => Results.TryGetValue("CalculateRollupField", out var value) && value is not null
        ? Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture)
        : 0m;
}

public sealed class SetStateRequest : OrganizationRequest
{
    public SetStateRequest() : base("SetState")
    {
    }

    public EntityReference Entity { get; set; } = new();

    public OptionSetValue State { get; set; } = new();

    public OptionSetValue Status { get; set; } = new();
}

public sealed class WhoAmIRequest : OrganizationRequest
{
    public WhoAmIRequest() : base("WhoAmI")
    {
    }
}

public sealed class WhoAmIResponse : OrganizationResponse
{
    public Guid UserId => (Guid)Results["UserId"]!;

    public Guid BusinessUnitId => (Guid)Results["BusinessUnitId"]!;

    public Guid OrganizationId => (Guid)Results["OrganizationId"]!;
}

public sealed class AddMembersTeamRequest : OrganizationRequest
{
    public AddMembersTeamRequest() : base("AddMembersTeam")
    {
    }

    public Guid TeamId { get; set; }

    public Guid[] MemberIds { get; set; } = Array.Empty<Guid>();
}

public sealed class RemoveMembersTeamRequest : OrganizationRequest
{
    public RemoveMembersTeamRequest() : base("RemoveMembersTeam")
    {
    }

    public Guid TeamId { get; set; }

    public Guid[] MemberIds { get; set; } = Array.Empty<Guid>();
}

public sealed class RetrieveAttributeRequest : OrganizationRequest
{
    public RetrieveAttributeRequest() : base("RetrieveAttribute")
    {
    }

    public string EntityLogicalName { get; set; } = string.Empty;

    public string LogicalName { get; set; } = string.Empty;

    public bool RetrieveAsIfPublished { get; set; }
}

public sealed class RetrieveAttributeResponse : OrganizationResponse
{
    public AttributeMetadata AttributeMetadata => (AttributeMetadata)Results["AttributeMetadata"]!;
}

/// <summary>
/// Mirror of Microsoft.Xrm.Sdk.Messages.RetrieveRelationshipRequest: one relationship's metadata,
/// by <see cref="Name"/> (schema name) or <see cref="MetadataId"/>. The response's
/// <see cref="RetrieveRelationshipResponse.RelationshipMetadata"/> is a
/// <see cref="OneToManyRelationshipMetadata"/> or a <see cref="ManyToManyRelationshipMetadata"/>.
/// </summary>
public sealed class RetrieveRelationshipRequest : OrganizationRequest
{
    public RetrieveRelationshipRequest() : base("RetrieveRelationship")
    {
    }

    public string? Name { get; set; }

    public Guid MetadataId { get; set; }

    /// <summary>Accepted for compatibility. The Web API returns the published definition.</summary>
    public bool RetrieveAsIfPublished { get; set; }
}

public sealed class RetrieveRelationshipResponse : OrganizationResponse
{
    public RelationshipMetadataBase RelationshipMetadata => (RelationshipMetadataBase)Results["RelationshipMetadata"]!;
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Messages.SetBusinessSystemUserRequest.</summary>
public sealed class SetBusinessSystemUserRequest : OrganizationRequest
{
    public SetBusinessSystemUserRequest() : base("SetBusinessSystemUser")
    {
    }

    public Guid BusinessId { get; set; }

    public Guid UserId { get; set; }

    public EntityReference ReassignPrincipal { get; set; } = new();
}
