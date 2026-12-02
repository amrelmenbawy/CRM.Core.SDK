# Changelog

Versions follow [Semantic Versioning](https://semver.org/). Until 1.0.0, minor versions may contain
breaking changes; each one is listed here.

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
