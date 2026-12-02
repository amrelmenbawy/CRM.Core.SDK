# Excp.Crm — shared CRM layer

Excp.Crm is our own small CRM SDK. Code written against it looks like `Microsoft.Xrm.Sdk` code (`QueryExpression`, `Entity`, `service.RetrieveMultiple(...)`), but every call goes to the Dynamics CRM on-premises **Web API**. It is permanent infrastructure, shared by every org's migrated ISV app, and holds no org-specific code.

| Project | Holds |
|---|---|
| `Excp.Crm.Sdk` | Public types: `Entity`, `EntityReference`, `OptionSetValue`, `Money`, `AliasedValue`, `IOrganizationService`, `ICrmServiceFactory`, query types, requests/responses, metadata types. No dependencies. |
| `Excp.Crm.WebApi` | `WebApiOrganizationService` (the `IOrganizationService` implementation), `FetchXmlBuilder`, `CrmWebApiClient` (transport, metadata cache, `$batch` fallback), `CrmConnectionOptions`, `CrmApiVersion`, `AddExcpCrm(...)`. |
| `Excp.Crm.Tests` | Golden FetchXML tests, JSON mapping tests and request-shape tests against a fake CRM (an in-memory `HttpMessageHandler`). None of them talks to a real CRM. |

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

- `ColumnSet` (columns or all), nested `FilterExpression` (and/or), `LinkEntity` (inner, outer, natural; nested; alias; columns; link criteria; link orders), `Orders`, `Distinct`, `TopCount`, `PageInfo` (server paging with `PagingCookie` and `MoreRecords`, and `ReturnTotalRecordCount` → `TotalRecordCount`, like the SDK).
- Every `RetrieveMultiple` sends one request and returns one page, like the SDK: without `PageInfo` that is CRM's default page of up to 5,000 rows, with `MoreRecords` and `PagingCookie` set so the usual SDK paging loop reads the rest. `TotalRecordCount` is -1 unless `ReturnTotalRecordCount` is set. (`CrmWebApiClient.RetrieveMultipleAsync` is a separate helper that reads every page.)
- `ConditionOperator` has the same member names and numeric values as `Microsoft.Xrm.Sdk.Query.ConditionOperator` (0–89); a test pins all 90 against Microsoft's table. Every member translates to FetchXML except `ChildOf`, `Mask`, `NotMask`, `MasksSelect`, `NotOn` and `EqualRoleBusinessId`, which are not in Microsoft's FetchXML [operator reference](https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/reference/operators) and throw `NotSupportedException`. This includes the fiscal-period operators, the hierarchy operators (`Under`, `Above`, ...), `ContainValues`/`DoesNotContainValues` for multi-select columns, and `Last7Days`/`Next7Days` (sent as `last-seven-days`/`next-seven-days`).
- Date values in conditions: UTC and local `DateTime`s are sent as UTC (`2026-01-15T21:30:00Z`); `Unspecified` ones are sent without a zone and CRM reads them in the service account's time zone. `On`/`OnOrAfter`/`OnOrBefore` send the date only.
- Any other operator, or an order on an unknown alias, **throws `NotSupportedException`**. It never returns different rows silently.

**Results:** `Entity.Id`, typed attributes (`string`, `int`, `long`, `decimal`, `double`, `bool`, `DateTime` (UTC), `Guid`, `OptionSetValue`, `Money`, `EntityReference` with `Name`), `AliasedValue` for link-entity columns, `FormattedValues`.

- Link-entity columns map to `AliasedValue` whether CRM names them `alias.attr` or `alias_x002e_attr`. A FetchXML attribute `alias` on a root column also becomes an `AliasedValue`.
- Aggregates map to SDK types: `count`/`countcolumn` → `int`, `sum`/`min`/`max` → the column's type, `avg` → `decimal` (`Money` for money columns), `dategrouping` → `int`, grouped lookups → `EntityReference`.
- A whole number that does not fit `int` comes back as `long` instead of throwing.
- `EntityReference.LogicalName` comes from the `lookuplogicalname` annotation, or from metadata when the lookup has a single target. For a customer/owner lookup without the annotation it stays empty, and writing that reference back throws a clear error instead of sending a wrong binding.

**Service calls:** `Create`, `Retrieve`, `Update`, `Delete`, `RetrieveMultiple`, `Associate`, `Disassociate` (N:N), `Execute`. Every `...Async` method takes a `CancellationToken`; a cancelled call stops before the next HTTP request.

**SDK helpers:** `Entity.ToEntityReference()`, `Entity.Attributes.Contains(...)`, `EntityCollection(IList<Entity>)`, `EntityCollection[index]`, `EntityCollection.EntityName`, `ExecuteMultipleResponse.IsFaulted`, `ExecuteWorkflowResponse.Id`, `CalculateRollupFieldResponse.Entity`.

**Messages (`Execute`):** `Retrieve` (with `RelatedEntitiesQuery`), `RetrieveMultiple`, `Create`, `Update`, `Delete`, `ExecuteMultiple`, `ExecuteWorkflow`, `CalculateRollupField`, `SetState`, `WhoAmI`, `AddMembersTeam`, `RemoveMembersTeam`, `RetrieveAttribute`, `SetBusinessSystemUser`. A bare `OrganizationRequest` with one of these `RequestName`s and `Parameters` also works. Any other request throws `NotSupportedException`.

- `CalculateRollupField` calls the Web API function with GET and returns the record with the recalculated column.
- `SetBusinessSystemUser` calls the action bound to the user; `ReassignPrincipal` is required (the Web API action needs it).
- `SetState` with `Status = -1` sends only `statecode`, so CRM picks the default status.
- `ExecuteMultiple` runs the requests one by one (no transaction), honours `ContinueOnError` and `ReturnResponses`, and records per-request faults; cancelling the call throws instead of being recorded as a fault.

**Writes:** `EntityReference` → `navigation@odata.bind`, `OptionSetValue` → int, `Money` → decimal, `DateTime` → `yyyy-MM-dd` for fields with the *Date Only* behaviour, UTC `...Z` for *User Local* and *Time-Zone Independent* (read from `DateTimeBehavior`, or from `Format` where the org does not expose it). The primary key attribute is dropped from write payloads.

- Setting a lookup to `null` on `Update` clears it with `DELETE .../nav/$ref` (the Web API ignores `null` binds). On `Create` a null lookup is left out. Null on any other column is sent as `null`.
- An `EntityCollection` value (activity parties) and an `AliasedValue` are refused with a clear exception instead of being sent wrongly.
- Create/update error messages name the columns and lookup bindings but never the values, because messages end up in logs.

## Known differences from the Microsoft SDK

| Area | Microsoft SDK | Excp.Crm |
|---|---|---|
| `PageInfo` | Server paging, `PagingCookie`, `MoreRecords` | Same: one page per call, `PagingCookie` and `MoreRecords` set from CRM's answer. |
| `Contains`, `DoesNotContain` | Full-text search (full-text indexed columns only) | `like '%value%'` on any string column. |
| `BeginsWith`, `EndsWith`, `Contains` (and negations) | Server operators | Sent as `like`/`not-like` with `%`, so `%`, `_` and `[` in the value act as wildcards. |
| Multi-select option sets | `OptionSetValueCollection` | Not modelled: the value is the string CRM returns (`"1,2"`). |
| Activity parties (`to`, `from`, `requiredattendees`, ...) | `EntityCollection` of `activityparty` | Not supported on write (throws). |
| Unaliased link-entity columns | `account1.name` | Same: the layer sends `alias="account1"` (entity name + link number in query order). |
| Order on `alias.attribute` | Not supported | Sorts inside that link-entity; link sorts apply after the root sorts. |
| Errors | `FaultException<OrganizationServiceFault>` | `HttpRequestException` carrying the CRM error message and code. |
| Related entities (`RelatedEntitiesQuery`) | Server-side filter | Read through the navigation property (following `@odata.nextLink`), then filtered, sorted and limited in memory (common operators only; others throw). Filter and sort columns need not be in the `ColumnSet`. |
| `NoLock` | Honoured | Ignored (no Web API equivalent). |
| Formatted values | Always returned | Need the `odata.include-annotations` preference, which lists formatted values, lookup logical names and the paging annotations by name. If an org answers that with an empty body, the layer steps down to formatted values only, then to no annotations, and remembers the level **for that org only** (logged once). Without annotations `FormattedValues` stay empty. |
| FetchXML transport | GET | GET; if an org's gateway drops the `fetchXml` query string, the layer resends it inside `$batch` and keeps doing so for that org. |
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
