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

    public Exception? Fault { get; set; }

    public int RequestIndex { get; set; }
}
