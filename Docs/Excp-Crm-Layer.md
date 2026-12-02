# Excp.Crm — shared CRM layer

Excp.Crm is our own small CRM SDK. Code written against it looks like `Microsoft.Xrm.Sdk` code (`QueryExpression`, `Entity`, `service.RetrieveMultiple(...)`), but every call goes to the Dynamics CRM on-premises **Web API**. It is permanent infrastructure, shared by every org's migrated ISV app, and holds no org-specific code.

| Project | Holds |
|---|---|
| `Excp.Crm.Sdk` | Public types: `Entity`, `EntityReference`, `OptionSetValue`, `Money`, `AliasedValue`, `IOrganizationService`, `ICrmServiceFactory`, query types, requests/responses, metadata types. No dependencies. |
| `Excp.Crm.WebApi` | `WebApiOrganizationService` (the `IOrganizationService` implementation), `FetchXmlBuilder`, `CrmWebApiClient` (transport, metadata cache, `$batch` fallback), `CrmConnectionOptions`, `CrmApiVersion`, `AddExcpCrm(...)`. |
| `Excp.Crm.Tests` | Golden FetchXML tests, JSON mapping tests and request-shape tests against a fake CRM. |

## Porting a legacy file

1. Change the usings. Nothing else in the query code changes.

   | Legacy | Excp.Crm |
   |---|---|
   | `using Microsoft.Xrm.Sdk;` | `using Excp.Crm.Sdk;` |
   | `using Microsoft.Xrm.Sdk.Query;` | `using Excp.Crm.Sdk.Query;` |
   | `using Microsoft.Xrm.Sdk.Messages;` | `using Excp.Crm.Sdk.Messages;` |
   | `using Microsoft.Crm.Sdk.Messages;` | `using Excp.Crm.Sdk.Messages;` |
   | `using Microsoft.Xrm.Sdk.Metadata;` | `using Excp.Crm.Sdk.Metadata;` |

2. Replace the static service with an injected one.

   | Legacy | Excp.Crm |
   |---|---|
   | `GlobalCode.Service` | `ICrmServiceFactory.Service` (or inject `IOrganizationService`) |
   | `GlobalCode.GetService(false/null)` | `ICrmServiceFactory.GetService(false/null)` |
   | `GlobalCode.GetService(true)` | Not available yet: throws `NotSupportedException` (user-credential mode comes with the legacy login port) |

3. Keep the sync calls in ported code if that keeps the diff small. New code uses the `...Async` methods.

```csharp
// Legacy AddTimeSlot.aspx.cs, unchanged except for the service:
var query = new QueryExpression("new_service");
query.ColumnSet = new ColumnSet("new_name");
query.Criteria.AddCondition("new_serviceid", ConditionOperator.Equal, serviceId);
query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
var result = _crm.Service.RetrieveMultiple(query);
```

## Configuration

`Program.cs`: `builder.Services.AddExcpCrm(builder.Configuration);` reads the `Crm` section, validates it at startup, and registers `CrmWebApiClient` (singleton), `IOrganizationService` (scoped) and `ICrmServiceFactory` (scoped).

| Key | Example | Notes |
|---|---|---|
| `Crm:Url` | `https://test.mueen.com.sa:5555/Mueen` | Required, absolute. |
| `Crm:ApiVersion` | `9.0` | `8.x` or `9.x`. Default `9.0`. Sets the `api/data/vX.Y` segment. |
| `Crm:UseWindowsAuthentication` | `true` | Use the process identity (IIS app-pool account) when no service account is set. |
| `Crm:ServiceAccount:Domain` / `UserName` / `Password` | `MUEEN` / `svc-isv` / (secret) | Optional explicit account, like the legacy appSettings. Put the password in the environment (`Crm__ServiceAccount__Password`), never in appsettings.json. |
| `Crm:TimeoutSeconds` | `120` | Per call. |

## Supported

**Queries:** `QueryExpression`, `QueryByAttribute`, `FetchExpression` (raw FetchXML).

- `ColumnSet` (columns or all), nested `FilterExpression` (and/or), `LinkEntity` (inner, outer, natural; nested; alias; columns; link criteria; link orders), `Orders`, `Distinct`, `TopCount`, `PageInfo` (see differences).
- Condition operators: `Equal`, `NotEqual`, `In`, `NotIn`, `Like`, `NotLike`, `BeginsWith`, `DoesNotBeginWith`, `EndsWith`, `DoesNotEndWith`, `Contains`, `DoesNotContain`, `Null`, `NotNull`, `GreaterThan`, `LessThan`, `GreaterEqual`, `LessEqual`, `Between`, `On`, `OnOrAfter`, `OnOrBefore`, `Yesterday`, `Today`, `Tomorrow`, `Last7Days`, `Next7Days`, `LastWeek`, `ThisWeek`, `NextWeek`, `LastMonth`, `ThisMonth`, `NextMonth`, `LastYear`, `ThisYear`, `NextYear`, `LastX/NextX Hours/Days/Weeks/Years`, `OlderThanX Minutes/Hours/Days/Weeks/Years`, `EqualUserTeams`, `EqualUserOrUserTeams`.
- Any other operator, or an order on an unknown alias, **throws `NotSupportedException`**. It never returns different rows silently.

**Results:** `Entity.Id`, typed attributes (`string`, `int`, `long`, `decimal`, `double`, `bool`, `DateTime` (UTC), `Guid`, `OptionSetValue`, `Money`, `EntityReference` with `Name`), `AliasedValue` for link-entity columns, `FormattedValues`.

**Service calls:** `Create`, `Retrieve`, `Update`, `Delete`, `RetrieveMultiple`, `Associate`, `Disassociate` (N:N), `Execute`.

**Messages (`Execute`):** `Retrieve` (with `RelatedEntitiesQuery`), `RetrieveMultiple`, `Create`, `Update`, `Delete`, `ExecuteMultiple`, `ExecuteWorkflow`, `CalculateRollupField`, `SetState`, `WhoAmI`, `AddMembersTeam`, `RemoveMembersTeam`, `RetrieveAttribute`, `SetBusinessSystemUser`. A bare `OrganizationRequest` with one of these `RequestName`s and `Parameters` also works.

**Writes:** `EntityReference` → `navigation@odata.bind`, `OptionSetValue` → int, `Money` → decimal, `DateTime` → `yyyy-MM-dd` for date-only fields, UTC `...Z` otherwise. The primary key attribute is dropped from write payloads.

## Known differences from the Microsoft SDK

| Area | Microsoft SDK | Excp.Crm |
|---|---|---|
| `RetrieveMultiple` without `PageInfo`/`TopCount` | First 5,000 rows + `MoreRecords` | **All** rows (follows the paging cookie). |
| `PageInfo` | Server paging, `PagingCookie`, `MoreRecords` | Fetches up to `PageNumber × Count` rows and slices in memory. `MoreRecords` is always false, no paging cookie. |
| Unaliased link-entity columns | `account1.name` | Same: the layer sends `alias="account1"` (entity name + link number in query order). |
| Order on `alias.attribute` | Not supported | Sorts inside that link-entity; link sorts apply after the root sorts. |
| Errors | `FaultException<OrganizationServiceFault>` | `HttpRequestException` carrying the CRM error message and code. |
| Related entities (`RelatedEntitiesQuery`) | Server-side filter | Read through the navigation property, then filtered/sorted in memory (common operators only; others throw). |
| `NoLock` | Honoured | Ignored (no Web API equivalent). |
| Formatted values | Always returned | Need the `odata.include-annotations` preference. If an org rejects it, the layer retries without and `FormattedValues` stay empty (logged once). |
| Metadata | Live | Cached per org URL for the life of the process. **Restart the app after CRM customizations.** |
| `GetService(true)` | User's credentials | Throws `NotSupportedException` for now. |

## Versions (v8 / v9)

Each app sets `Crm:ApiVersion`. All URLs use that segment. Mueen is v9. Before the first v8 org is migrated:

- run the contract tests against a v8 org;
- put any v9-only call behind `client.Version.Require(9, 0, "<feature>")` so it fails loudly on v8.

## Adding a feature

1. Add the type or member to `Excp.Crm.Sdk` with the same name and shape as the Microsoft SDK.
2. Implement it in `Excp.Crm.WebApi`.
3. Add a golden or mapping test in `Excp.Crm.Tests`.
4. Update the lists above.
