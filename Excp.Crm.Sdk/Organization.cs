using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Sdk;

/// <summary>Mirror of Microsoft.Xrm.Sdk.OrganizationRequest.</summary>
public class OrganizationRequest
{
    public OrganizationRequest()
    {
    }

    public OrganizationRequest(string requestName) => RequestName = requestName;

    public string RequestName { get; set; } = string.Empty;

    /// <summary>Caller-chosen id for the request, like the SDK's. Not sent to CRM.</summary>
    public Guid? RequestId { get; set; }

    public ParameterCollection Parameters { get; } = new();

    public object? this[string parameterName]
    {
        get => Parameters[parameterName];
        set => Parameters[parameterName] = value;
    }
}

public sealed class ParameterCollection : Dictionary<string, object?>
{
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.OrganizationResponse.</summary>
public class OrganizationResponse
{
    public ParameterCollection Results { get; } = new();

    public object? this[string parameterName]
        => Results.TryGetValue(parameterName, out var value) ? value : null;
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.RelationshipQueryCollection.</summary>
public sealed class RelationshipQueryCollection : Dictionary<Relationship, QueryBase>
{
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.OrganizationRequestCollection.</summary>
public sealed class OrganizationRequestCollection : List<OrganizationRequest>
{
}

public sealed class ExecuteMultipleSettings
{
    public bool ContinueOnError { get; set; }

    public bool ReturnResponses { get; set; }
}

public sealed class ExecuteMultipleResponseItem
{
    public OrganizationResponse? Response { get; set; }

    /// <summary>
    /// The error for this request. The SDK types this as OrganizationServiceFault; here it is the
    /// exception the request failed with, usually a <see cref="FaultException{TDetail}"/> whose
    /// <c>Detail</c> is that fault. <c>Fault.Message</c> works the same way in both.
    /// </summary>
    public Exception? Fault { get; set; }

    public int RequestIndex { get; set; }
}
