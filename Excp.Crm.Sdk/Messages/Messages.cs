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
    public decimal CalculateRollupField => Convert.ToDecimal(Results["CalculateRollupField"]);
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
