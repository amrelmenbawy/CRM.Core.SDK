# Excp.Crm.WebApi

Runs `IOrganizationService` calls from **Excp.Crm.Sdk** against the Dynamics 365 Customer Engagement
(on-premises) Web API, so ASP.NET Core (.NET 10) apps can drop Microsoft.Xrm.Sdk.

## Register

```csharp
builder.Services.AddExcpCrm(builder.Configuration);
```

```json
{
  "Crm": {
    "Url": "https://crm.example.com/OrgName",
    "ApiVersion": "9.0",
    "UseWindowsAuthentication": true,
    "TimeoutSeconds": 120
  }
}
```

To use an explicit service account instead of the process identity, set `Crm:ServiceAccount:Domain`
and `Crm:ServiceAccount:UserName`, and supply the password from an environment variable or secret
store (`Crm__ServiceAccount__Password`). Never put it in `appsettings.json`.

## Use

```csharp
public class AccountsController(IOrganizationService service) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
        var accounts = service.RetrieveMultiple(query);
        return Ok(accounts.Entities.Select(account => account.GetAttributeValue<string>("name")));
    }
}
```

Every method has an `...Async` version that takes a `CancellationToken`; prefer those in new code.
Classes that only need the async calls can take `IOrganizationServiceAsync`, which is registered too.

## Compatibility

Supported operations, `Execute` messages and known differences from Microsoft.Xrm.Sdk:
[Docs/Excp-Crm-Layer.md](https://github.com/amrelmenbawy/CRM.Core.SDK/blob/main/Docs/Excp-Crm-Layer.md).
Installing from the private feed: [Docs/Install-NuGet-Packages.md](https://github.com/amrelmenbawy/CRM.Core.SDK/blob/main/Docs/Install-NuGet-Packages.md).
