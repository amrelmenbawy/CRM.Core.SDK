# Excp.Crm.Sdk

Microsoft.Xrm.Sdk-style types for Dynamics 365 Customer Engagement (on-premises), for .NET 10 apps.
Code ported from the Microsoft SDK keeps its shape: `Entity`, `EntityReference`, `OptionSetValue`,
`Money`, `QueryExpression`, `FetchExpression`, `ConditionOperator` (same names and numbers as
Microsoft's), `OrganizationRequest`/`OrganizationResponse` and the `IOrganizationService` interface.

This package has no transport and no dependency on Microsoft.Xrm.Sdk. To call CRM, install
**Excp.Crm.WebApi**, which depends on this package.

## Namespace mapping

| Microsoft SDK | Excp.Crm |
|---|---|
| `Microsoft.Xrm.Sdk` | `Excp.Crm.Sdk` |
| `Microsoft.Xrm.Sdk.Query` | `Excp.Crm.Sdk.Query` |
| `Microsoft.Xrm.Sdk.Messages`, `Microsoft.Crm.Sdk.Messages` | `Excp.Crm.Sdk.Messages` |
| `Microsoft.Xrm.Sdk.Metadata` | `Excp.Crm.Sdk.Metadata` |
| `Microsoft.Xrm.Sdk.Client` (early-bound attributes) | `Excp.Crm.Sdk.Client` |

CrmSvcUtil-generated early-bound classes compile after replacing the text `Microsoft.Xrm.Sdk` with
`Excp.Crm.Sdk` (they use fully-qualified names, so changing `using` lines is not enough).
`ToEntity<T>()`, the generated properties and the related-entity helpers behave like the SDK's.
CRM errors are thrown as `FaultException<OrganizationServiceFault>`.

## Compatibility

This is not a drop-in copy of Microsoft.Xrm.Sdk. Supported operations and known differences are listed in
[Docs/Excp-Crm-Layer.md](https://github.com/amrelmenbawy/CRM.Core.SDK/blob/main/Docs/Excp-Crm-Layer.md).
Unsupported requests and operators throw `NotSupportedException`; nothing is silently ignored.
