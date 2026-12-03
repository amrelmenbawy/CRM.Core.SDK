# Changelog

Versions follow [Semantic Versioning](https://semver.org/). Until 1.0.0, minor versions may contain
breaking changes; each one is listed here.

## Unreleased

Changes for Mueen.API (see [Docs/inventory.md](Docs/inventory.md)). Tested against the simulated CRM
only.

### Added
- Early-bound support for CrmSvcUtil-generated classes: `ToEntity<T>()`,
  `[Client.EntityLogicalName]`, `[AttributeLogicalName]`, `[RelationshipSchemaName]`, `EntityRole`,
  `[assembly: Client.ProxyTypesAssembly]`, protected `SetAttributeValue`, `GetRelatedEntity(ies)` /
  `SetRelatedEntity(ies)`, `Entity.KeyAttributes`, `Entity.EntityState`, `Relationship.PrimaryEntityRole`.
- `FaultException<OrganizationServiceFault>` for CRM errors, with `ErrorCode`, `Message`,
  `InnerFault`, `TraceText`.
- `RetrieveRelationshipRequest` with `OneToManyRelationshipMetadata` / `ManyToManyRelationshipMetadata`.
- `IOrganizationServiceAsync` (the async half of `IOrganizationService`), registered by `AddExcpCrm`.
- `OrganizationRequest.RequestId`.
- Found while porting Mueen.API to .NET 10:
  - `RelatedEntityCollection` with the SDK's `Contains(Relationship)`; `Entity.RelatedEntities` is now
    this type (it derives from the old `Dictionary<Relationship, EntityCollection>`, so existing code compiles).
  - `Entity.RowVersion`, read from the Web API's `@odata.etag`.
  - `FormattedValues.Contains(key)`; `Attributes.Contains`'s parameter is now named `key` like the SDK's.
  - `Entity.ExtensionData` (always null; only so code that names it compiles).
  - `ConditionExpression.EntityName` (FetchXML `entityname`), for root-filter conditions on a
    link-entity. A link-entity's logical name maps to its alias; the root entity's name is dropped;
    anything else, or use inside `LinkCriteria`, throws `NotSupportedException`.

### Changed
- `ExecuteMultiple` sends Create / Update / Delete runs as `$batch` posts (up to 1,000 per batch)
  instead of one HTTP call per request. Result semantics are unchanged.
  Verified on the Mueen CRM 9.0 test org (creates, continue-on-error updates, deletes, update of a
  missing id).
- `Update` sends `If-Match: *`: updating a missing record now fails instead of creating it, like the SDK.

### Breaking changes
- CRM errors are now `FaultException<OrganizationServiceFault>` instead of `HttpRequestException`.
  It derives from `HttpRequestException`, so `catch (HttpRequestException)` still works; only code
  that checks the exact type (`ex.GetType() == typeof(HttpRequestException)`) changes.
- `Entity.Id` is now `virtual`, and `Relationship` equality includes `PrimaryEntityRole`.

## 0.1.0-preview.1

First package release of **Excp.Crm.Sdk** and **Excp.Crm.WebApi** for .NET 10.

Tested against a simulated CRM only; not yet verified against a real Dynamics 365 9.1 organization.

### Behaviour that matches Microsoft.Xrm.Sdk
- `RetrieveMultiple` returns one page: up to 5,000 rows without `PageInfo`, with `MoreRecords` and
  `PagingCookie` for the standard paging loop. `ReturnTotalRecordCount` fills `TotalRecordCount`.
- `ConditionOperator` has Microsoft's member names and numeric values (0–89).
- Lookups come back with their entity type; setting a lookup to `null` clears it.
- `CalculateRollupField`, `SetBusinessSystemUser`, `ExecuteWorkflow`, `SetState`, `ExecuteMultiple`,
  `WhoAmI`, team membership and `RetrieveAttribute` requests.

### Breaking changes from the pre-package source
- `RetrieveMultiple` no longer reads every page when no paging is set.
- `ConditionOperator` numbers changed to Microsoft's values (names are unchanged).

### Known gaps
See [Docs/Excp-Crm-Layer.md](Docs/Excp-Crm-Layer.md): no transactions (`ExecuteTransaction`),
impersonation, upsert, optimistic concurrency, activity parties or most specialised messages yet;
Windows authentication only (no IFD/OAuth).
