# Mueen.API — Microsoft CRM SDK usage inventory

Status: **M0 done.** v1 gaps (§7) implemented in Excp.Crm.Sdk / Excp.Crm.WebApi on 2026-12-03 (see CHANGELOG, Unreleased); tested against the simulated CRM only.
Date: 2026-12-03. Source: local copy of `D:\Projects\Mueen Projects\Mueen.API` (branch as checked out).

## Scope of the scan

| Included | Files |
|---|---|
| Controllers, Managers, Repositories, Helpers, Mappers/Profiles/Resolvers, Extensions, Filters, DataAccess, Defaults in `Utilities`, `DynamicHourlyReservation`, `IndividualSector`, `Payment`, `LoyalityLib`, `Lead`, `Evaluation`, `Notification`, `TicketingSystem`, `Auth` | 509 |
| Generated early-bound models (`Models/CRM`) — sample, the code is uniform CrmSvcUtil output | 9 of ~100 |

Not scanned: `ViewModels` (POCOs), the `API` host project (`App_Start`, `Filters`), `RajhiMokafaa` integration solution, EF `Configuration`, enums.
221 of the 509 files reference a `Microsoft.Xrm.*` / `Microsoft.Crm.*` namespace.

Counts are text matches with comments removed; they are a guide, not an exact call graph.

## 1. Namespaces

| `using` | Files |
|---|---|
| `Microsoft.Xrm.Sdk` | 160 |
| `Microsoft.Xrm.Sdk.Query` | 107 |
| `Microsoft.Xrm.Sdk.Messages` | 21 |
| `Microsoft.Crm.Sdk.Messages` | 8 |
| `Microsoft.Xrm.Sdk.Metadata` | 4 (+1 `Metadata.Query`, unused) |
| `Microsoft.Xrm.Sdk.Client` | 1 (`CRMService.cs`) |
| `Microsoft.Xrm.Tooling.Connector` | 1 (`CRMService.cs`) |

Generated models use **fully-qualified** names (`Microsoft.Xrm.Sdk.AttributeLogicalNameAttribute`, `Microsoft.Xrm.Sdk.Entity`, …), so they need a find/replace of `Microsoft.Xrm.Sdk` → `Excp.Crm.Sdk`, not a `using` swap.
`Utilities/Extensions/IOrganizationServiceExtension.cs` declares `namespace Microsoft.Xrm.Sdk` itself.

## 2. Type / member usage (sorted by count)

| Type / member | Count | Files | Excp.Crm.Sdk today |
|---|---|---|---|
| `new ColumnSet(...)` | 466 | 93 | ✅ |
| `CRMService.Service` (static service) | 423 | 101 | ➖ replaced by factory (consumer change) |
| `Attributes.Contains` / `.Contains("…")` | 395 | 76 | ✅ |
| `QueryExpression` | 390 | 90 | ✅ |
| `EntityReference` | 380 | 75 | ✅ |
| **`ToEntity<T>()`** | **322** | **100** | ❌ **missing** |
| `LinkEntities` / `AddLink` / `LinkEntity` / `EntityAlias` | 303 / 137 / 64 / 124 | 28–33 | ✅ |
| `OptionSetValue` | 299 | 76 | ✅ |
| `AliasedValue` | 249 | 55 | ✅ |
| `.RetrieveMultiple(` | 238 | 91 | ✅ |
| `Attributes[...]` | 205 | 44 | ✅ |
| `Relationship` / `RelatedEntities[...]` | 177 / 133 | 24 / 38 | ✅ (`Entity.RelatedEntities`) |
| `FilterExpression` / `LogicalOperator.Or` | 152 / 77 | 30 / 25 | ✅ |
| `ColumnSet(true)` | 128 | 57 | ✅ |
| `.Update(` | 125 | 39 | ✅ |
| `.Retrieve(` | 101 | 33 | ✅ |
| `GetAttributeValue` (outside models) | 100 | 21 | ✅ |
| `JoinOperator.Inner` / `LeftOuter` | 76 / 44 | 22 / 15 | ✅ |
| `.Create(` | 66 | 37 | ✅ |
| `PageInfo` / `ReturnTotalRecordCount` / `TotalRecordCount` | 53 / 30 / 27 | 15–17 | ✅ |
| `.Execute(` | 41 | 17 | ✅ for the messages in §3 except one |
| `ConditionExpression` | 29 | 11 | ✅ |
| `AddOrder` / `OrderExpression` | 25 / 7 | 19 / 2 | ✅ |
| `Distinct` | 21 | 12 | ✅ |
| `new Entity(` | 21 | 15 | ✅ |
| **`CreateQuery<T>()` (LINQ)** | **~15 queries** | **5** | ❌ not planned (see §5) |
| `Money` | 15 | 7 | ✅ |
| `FormattedValues` | 14 | 6 | ✅ |
| `Entity.KeyAttributes` / `Entity.EntityState` | 4 / 4 | 4 | ❌ missing (only `AutoMapper ... .Ignore()`) |
| `TopCount` | 9 | 4 | ✅ |
| `EntityCollection` | 7 | 5 | ✅ |
| `FetchExpression` | 6 | 5 | ✅ |
| `PagingCookie` / `MoreRecords` | 4 / 3 | 2 | ✅ |
| `.Delete(` | 3 | 3 | ✅ |
| **`FaultException<OrganizationServiceFault>`** | **2** | **1** (`PreferredEmployeeRepository`) | ❌ missing |
| `.Associate(` / `.Disassociate(` | 1 / 1 | 1 (`NotificationsRepository`) | ✅ |
| `QueryByAttribute` | 1 | 1 | ✅ |
| `OrganizationServiceProxy` / `CrmServiceClient` / `EnableProxyTypes` | 6 / 2 / 2 | 1 (`CRMService.cs`) | ➖ replaced |
| `NoLock`, `OptionSetValueCollection`, `CallerId`, `ToEntityReference` | 0 | 0 | not needed |

### ConditionOperator values used

`Equal` 565, `Like` 109, `In` 53, `Null` 52, `NotNull` 18, `GreaterThan` 13, `GreaterEqual` 10, `LessEqual` 9, `NotEqual` 8, `LessThan` 7, `NotIn` 5, `OnOrBefore` 5, `OnOrAfter` 5, `Between` 3.
**All 14 are already supported.**

## 3. Messages passed to `Execute`

| Request | Uses | Files | Excp.Crm.Sdk today |
|---|---|---|---|
| `RetrieveRequest` (with `RelatedEntitiesQuery`) | 26 | ~10 (PaymentDataRepository 14, HourlyContractRepository, EvaluationManager, …) | ✅ (related records filtered in memory) |
| `ExecuteMultipleRequest` + `UpdateRequest` / `DeleteRequest` | 4 | `CRMService.cs`, `CRMAccessDB.cs` | ✅ but **sequential**, one HTTP call per request |
| `WhoAmIRequest` | 2 | `CRMService.cs`, `GlobalManager.cs` | ✅ |
| `ExecuteWorkflowRequest` | 1 | `CRMService.cs` | ✅ |
| `RetrieveAttributeRequest` → `EnumAttributeMetadata.OptionSet.Options` | 1 | `Utilities/Helpers/BaseManager.cs` | ✅ |
| **`RetrieveRelationshipRequest`** → `ManyToManyRelationshipMetadata` / `OneToManyRelationshipMetadata` | 1 | `IndividualSector/Repositories/IndividualContractRepository.cs` | ❌ missing |
| `CalculateRollupFieldRequest` | 0 (commented out) | `DashboardManager.cs` | ✅ |

Not used: `SetState`, `Assign`, `Upsert`, custom actions (`OrganizationRequest("new_…")`). **They can wait.**

## 4. Early-bound models (`Models/CRM`, CrmSvcUtil 8.1)

Each class is `: Microsoft.Xrm.Sdk.Entity, INotifyPropertyChanging, INotifyPropertyChanged`. In the 9-file sample:

| Member the generated code needs | Uses in sample | Excp.Crm.Sdk today |
|---|---|---|
| `[Client.EntityLogicalNameAttribute]` | 9 | ❌ |
| `[AttributeLogicalNameAttribute]` | 829 | ❌ |
| `[RelationshipSchemaNameAttribute]` + `EntityRole.Referenced/Referencing` | 8 / 22 | ❌ |
| `Entity(string logicalName)` ctor | every class | ✅ |
| `this.GetAttributeValue<T>` | 816 | ✅ (public) |
| `this.SetAttributeValue(name, value)` (protected in MS SDK) | 687 | ❌ |
| `OnPropertyChanging` / `OnPropertyChanged` (class's own, calls into nothing in Entity) | 685 | ✅ (no SDK support needed) |
| `GetRelatedEntity<T>` / `GetRelatedEntities<T>` / `SetRelatedEntity` / `SetRelatedEntities` | 4 / 4 / 2 / 4 | ❌ |
| `Microsoft.Xrm.Sdk.Money` / `OptionSetValue` / `EntityReference` properties | many | ✅ |
| `[assembly: ProxyTypesAssemblyAttribute]` + `XrmContext : OrganizationServiceContext` | 1 + 1 | ❌ (see §5) |

## 5. LINQ (`OrganizationServiceContext.CreateQuery<T>`)

About 15 queries in 5 files. Several use LinqKit `AsExpandable()` with predicate builders, and two use LINQ `join`:

- `Utilities/GlobalManagers/CRM/ExcSettingsManager.cs` — 7 (`FirstOrDefault` / `Where` on `ExcSettings` by name + apply-to)
- `DynamicHourlyReservation/Repositories/HourlyVisitRepository.cs` — 4 (two are `join` HourlyAppointment ↔ HourlyContract)
- `DynamicHourlyReservation/Managers/HourlyContractManager.cs` — 1 (`join` Service ↔ HourlyContract)
- `DynamicHourlyReservation/Managers/HourlyVisitsManager.cs` — 1
- `Utilities/DataAccess/CRM/CrmContext.cs`, `Models/CRM/Offers.cs` (`XrmContext`), `Notification/Models/CustomerReview.cs` — context classes

Agreed v1 decision: no LINQ provider. These queries are rewritten as `QueryExpression` in Mueen.API.

## 6. Connection

`Utilities/DataAccess/CRM/CRMService.cs`: static `IOrganizationService` from `OrganizationServiceProxy` (Organization.svc) or `CrmServiceClient` (IFD), chosen by `GetServiceMethod`. It turns off TLS certificate validation, and it can switch credentials from the `passcookiesforax1` cookie. `CRMAccessDB.cs` (direct SQL) also builds an `ExecuteMultipleRequest`.

## 7. What Excp.Crm.Sdk needs for Mueen.API (v1 gap list) — all done

| # | Gap | Why | Size |
|---|---|---|---|
| 1 | `ToEntity<T>()` | 322 uses in 100 files | S |
| 2 | Early-bound attributes: `EntityLogicalNameAttribute` (in `Excp.Crm.Sdk.Client`), `AttributeLogicalNameAttribute`, `RelationshipSchemaNameAttribute`, `EntityRole`, `ProxyTypesAssemblyAttribute` | the models compile | S |
| 3 | `Entity`: protected `SetAttributeValue`, `GetRelatedEntity/ies`, `SetRelatedEntity/ies`, `KeyAttributes`, `EntityState` | the models compile; AutoMapper `Ignore()` | S–M |
| 4 | `FaultException<OrganizationServiceFault>` that still derives from `HttpRequestException` | 2 catches in Mueen.API; keeps Mueen.Razor's `catch (HttpRequestException)` working | S |
| 5 | `RetrieveRelationshipRequest` + `RelationshipMetadataBase`, `OneToManyRelationshipMetadata`, `ManyToManyRelationshipMetadata` | 1 file | M |
| 6 | `ExecuteMultiple` through `$batch` (today one HTTP call per request) | batches of up to 1000 updates in `CRMService` | M |
| 7 | `IOrganizationServiceAsync` (Dataverse-style) next to the current interface | agreed design | S |
| 8 | `OrganizationRequest.RequestId` (found while implementing #6) | `CRMService.UpdateBulkEntiteies` reads it | S |

Also changed: `Update` now sends `If-Match: *`, so it never creates a missing record (SDK behaviour).

Not needed for v1: `Assign`, `Upsert`, custom actions, `OptionSetValueCollection`, `NoLock`, `CallerId`, a LINQ provider.

## 8. Consumer changes in Mueen.API (later, not in this repo)

1. Find/replace `Microsoft.Xrm.Sdk` → `Excp.Crm.Sdk` and `Microsoft.Crm.Sdk.Messages` → `Excp.Crm.Sdk.Messages` (code and generated models); remove `using Microsoft.Xrm.Sdk.Metadata.Query`.
2. Rename the namespace in `IOrganizationServiceExtension.cs`.
3. Replace `CRMService` with `ICrmServiceFactory` (no more TLS bypass or cookie credentials).
4. Rewrite the ~15 LINQ queries (§5) as `QueryExpression`; delete `CrmContext` / `XrmContext`.
5. Only after each module moves to .NET 10 (the SDK targets `net10.0` only).
