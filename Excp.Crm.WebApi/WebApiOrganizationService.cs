using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Metadata;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.WebApi;

/// <summary>
/// <see cref="IOrganizationService"/> over the CRM Web API: Create / Retrieve / Update /
/// Delete / RetrieveMultiple / Associate / Disassociate / Execute. QueryExpression and
/// QueryByAttribute are translated to FetchXML by <see cref="FetchXmlBuilder"/>; results are
/// mapped back to SDK-shaped <see cref="Entity"/> values (EntityReference, OptionSetValue,
/// Money, AliasedValue, formatted values). Org-neutral: no org's entities or rules live here.
/// </summary>
public sealed class WebApiOrganizationService : IOrganizationService
{
    private static readonly string[] LookupAttributeTypes = ["Lookup", "Customer", "Owner"];

    private readonly CrmWebApiClient _client;

    public WebApiOrganizationService(CrmWebApiClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>The transport this service uses (metadata lookups, raw Web API calls).</summary>
    public CrmWebApiClient Client => _client;

    /// <summary>
    /// QueryExpression / QueryByAttribute → FetchXML without calling CRM; for diagnostics and tests.
    /// </summary>
    public static string TranslateToFetchXml(QueryBase query) => query switch
    {
        QueryExpression expression => FetchXmlBuilder.Build(expression),
        QueryByAttribute byAttribute => FetchXmlBuilder.Build(byAttribute),
        FetchExpression fetch => fetch.Query,
        _ => throw new NotSupportedException(
            $"Query type '{query.GetType().Name}' cannot be translated to FetchXML.")
    };

    public Guid Create(Entity entity) => CreateAsync(entity).GetAwaiter().GetResult();

    public async Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        // A null lookup on create simply stays unset, so LookupsToClear is ignored here.
        var plan = await BuildWritePlanAsync(entity, cancellationToken);
        return await _client.CreateAsync(entity.LogicalName, plan.Payload, cancellationToken);
    }

    public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet)
        => RetrieveAsync(entityName, id, columnSet).GetAwaiter().GetResult();

    public async Task<Entity> RetrieveAsync(
        string entityName,
        Guid id,
        ColumnSet columnSet,
        CancellationToken cancellationToken = default)
    {
        var info = await _client.GetEntitySetInfoAsync(entityName, cancellationToken);
        var path = $"{_client.ApiPath}/{Uri.EscapeDataString(info.EntitySetName)}({id:D})";
        if (!columnSet.AllColumns)
        {
            var select = await BuildSelectAsync(entityName, columnSet.Columns.ToArray(), info.PrimaryIdAttribute, cancellationToken);
            if (select.Count > 0)
            {
                path += "?$select=" + Uri.EscapeDataString(string.Join(",", select));
            }
        }

        using var document = await _client.GetJsonAsync(path, cancellationToken);
        var entity = await ToEntityAsync(entityName, info, document.RootElement, cancellationToken);
        RemovePrimaryIdForEmptyColumnSet(entity, columnSet, info.PrimaryIdAttribute);
        return entity;
    }

    public void Update(Entity entity) => UpdateAsync(entity).GetAwaiter().GetResult();

    public async Task UpdateAsync(Entity entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var plan = await BuildWritePlanAsync(entity, cancellationToken);
        if (plan.Payload.Count > 0 || plan.LookupsToClear.Count == 0)
        {
            await _client.UpdateAsync(entity.LogicalName, entity.Id, plan.Payload, cancellationToken);
        }

        // A lookup set to null is cleared by removing its reference. The Web API has no
        // writable "attr": null property for lookups.
        foreach (var lookup in plan.LookupsToClear)
        {
            await ClearLookupAsync(entity.LogicalName, entity.Id, lookup, cancellationToken);
        }
    }

    public void Delete(string entityName, Guid id) => DeleteAsync(entityName, id).GetAwaiter().GetResult();

    public Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken = default)
        => _client.DeleteAsync(entityName, id, cancellationToken);

    public EntityCollection RetrieveMultiple(QueryBase query)
        => RetrieveMultipleAsync(query).GetAwaiter().GetResult();

    public async Task<EntityCollection> RetrieveMultipleAsync(
        QueryBase query,
        CancellationToken cancellationToken = default)
    {
        string entityName;
        string fetchXml;
        switch (query)
        {
            case FetchExpression fetch:
                entityName = GetFetchRootEntity(fetch.Query);
                fetchXml = fetch.Query;
                break;
            case QueryExpression expression:
                entityName = expression.EntityName;
                fetchXml = FetchXmlBuilder.Build(expression);
                break;
            case QueryByAttribute byAttribute:
                entityName = byAttribute.EntityName;
                fetchXml = FetchXmlBuilder.Build(byAttribute);
                break;
            default:
                throw new NotSupportedException(
                    $"Query type '{query.GetType().Name}' is not supported by the CRM Web API organization service yet.");
        }

        var info = await _client.GetEntitySetInfoAsync(entityName, cancellationToken);
        // One request, like the SDK: CRM returns one page (PageInfo, page/count in raw FetchXML,
        // or its default of 5,000 rows) with MoreRecords and the paging cookie for the next page.
        var page = await _client.FetchXmlPageAsync(entityName, fetchXml, cancellationToken);
        var aliases = FetchAliases.Read(fetchXml);
        var entities = new List<Entity>(page.Records.Count);
        foreach (var record in page.Records)
        {
            entities.Add(await ToEntityAsync(entityName, info, record, cancellationToken, aliases));
        }

        var emptyColumnSet = IsEmptyColumnSet(query);
        if (emptyColumnSet)
        {
            foreach (var entity in entities)
            {
                entity.Attributes.Remove(info.PrimaryIdAttribute);
                entity.FormattedValues.Remove(info.PrimaryIdAttribute);
            }
        }

        return new EntityCollection
        {
            EntityName = entityName,
            Entities = entities,
            MoreRecords = page.MoreRecords,
            PagingCookie = page.PagingCookie,
            TotalRecordCount = page.TotalRecordCount,
            TotalRecordCountLimitExceeded = page.TotalRecordCountLimitExceeded
        };
    }

    public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        => AssociateAsync(entityName, entityId, relationship, relatedEntities).GetAwaiter().GetResult();

    public async Task AssociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default)
    {
        var sourceInfo = await _client.GetEntitySetInfoAsync(entityName, cancellationToken);
        foreach (var related in relatedEntities)
        {
            var relatedInfo = await _client.GetEntitySetInfoAsync(related.LogicalName, cancellationToken);
            var navigationProperty = await _client.GetCollectionNavigationPropertyAsync(
                entityName, relationship.SchemaName, related.LogicalName, cancellationToken);
            var path = $"{_client.ApiPath}/{Uri.EscapeDataString(sourceInfo.EntitySetName)}({entityId:D})/" +
                       $"{Uri.EscapeDataString(navigationProperty)}/$ref";
            var targetUrl = $"{_client.OrganizationUri}{_client.ApiPath}/" +
                            $"{Uri.EscapeDataString(relatedInfo.EntitySetName)}({related.Id:D})";
            try
            {
                await _client.PostAsync(path, new Dictionary<string, object?> { ["@odata.id"] = targetUrl }, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex.Message.Contains("0x80048466", StringComparison.OrdinalIgnoreCase))
            {
                // 0x80048466 "EntityReference link cannot be null": CRM could not resolve the absolute
                // @odata.id (e.g. the server knows itself under another base URL). Retry once with the
                // reference relative to the service root, which every v8.2+/v9 Web API accepts.
                var relativeTarget = $"{Uri.EscapeDataString(relatedInfo.EntitySetName)}({related.Id:D})";
                await _client.PostAsync(path, new Dictionary<string, object?> { ["@odata.id"] = relativeTarget }, cancellationToken);
            }
        }
    }

    public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities)
        => DisassociateAsync(entityName, entityId, relationship, relatedEntities).GetAwaiter().GetResult();

    public async Task DisassociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default)
    {
        var sourceInfo = await _client.GetEntitySetInfoAsync(entityName, cancellationToken);
        foreach (var related in relatedEntities)
        {
            var relatedInfo = await _client.GetEntitySetInfoAsync(related.LogicalName, cancellationToken);
            var navigationProperty = await _client.GetCollectionNavigationPropertyAsync(
                entityName, relationship.SchemaName, related.LogicalName, cancellationToken);
            var targetUrl = $"{_client.OrganizationUri}{_client.ApiPath}/" +
                            $"{Uri.EscapeDataString(relatedInfo.EntitySetName)}({related.Id:D})";
            var path = $"{_client.ApiPath}/{Uri.EscapeDataString(sourceInfo.EntitySetName)}({entityId:D})/" +
                       $"{Uri.EscapeDataString(navigationProperty)}/$ref?$id={Uri.EscapeDataString(targetUrl)}";
            await _client.DeletePathAsync(path, cancellationToken);
        }
    }

    public OrganizationResponse Execute(OrganizationRequest request)
        => ExecuteAsync(request).GetAwaiter().GetResult();

    public async Task<OrganizationResponse> ExecuteAsync(
        OrganizationRequest request,
        CancellationToken cancellationToken = default)
    {
        // Legacy code sometimes builds a bare OrganizationRequest and fills Parameters
        // instead of using the typed request classes; normalize that shape first.
        request = NormalizeRequest(request);
        switch (request)
        {
            case RetrieveRequest retrieve:
            {
                var entity = await RetrieveAsync(retrieve.Target.LogicalName, retrieve.Target.Id, retrieve.ColumnSet, cancellationToken);
                foreach (var related in retrieve.RelatedEntitiesQuery)
                {
                    entity.RelatedEntities[related.Key] = await RetrieveRelatedAsync(
                        retrieve.Target.LogicalName,
                        retrieve.Target.Id,
                        related.Key.SchemaName,
                        related.Value,
                        cancellationToken);
                }

                var response = new RetrieveResponse();
                response.Results["Entity"] = entity;
                return response;
            }

            case RetrieveMultipleRequest retrieveMultiple:
            {
                var collection = await RetrieveMultipleAsync(retrieveMultiple.Query, cancellationToken);
                var response = new RetrieveMultipleResponse();
                response.Results["EntityCollection"] = collection;
                return response;
            }

            case CreateRequest create:
            {
                var id = await CreateAsync(create.Target, cancellationToken);
                var response = new CreateResponse();
                response.Results["id"] = id;
                return response;
            }

            case UpdateRequest update:
                await UpdateAsync(update.Target, cancellationToken);
                return new OrganizationResponse();

            case DeleteRequest delete:
                await DeleteAsync(delete.Target.LogicalName, delete.Target.Id, cancellationToken);
                return new OrganizationResponse();

            case ExecuteMultipleRequest multiple:
                return await ExecuteMultipleAsync(multiple, cancellationToken);

            case ExecuteWorkflowRequest workflow:
            {
                var workflowInfo = await _client.GetEntitySetInfoAsync("workflow", cancellationToken);
                var result = await _client.PostJsonAsync(
                    $"{_client.ApiPath}/{Uri.EscapeDataString(workflowInfo.EntitySetName)}({workflow.WorkflowId:D})/" +
                    "Microsoft.Dynamics.CRM.ExecuteWorkflow",
                    new Dictionary<string, object?> { ["EntityId"] = workflow.EntityId.ToString("D") },
                    cancellationToken);
                var response = new ExecuteWorkflowResponse();
                if (result is { ValueKind: JsonValueKind.Object } body
                    && body.TryGetProperty("Id", out var jobId)
                    && Guid.TryParse(jobId.GetString(), out var asyncOperationId))
                {
                    response.Results["Id"] = asyncOperationId;
                }

                return response;
            }

            case CalculateRollupFieldRequest rollup:
            {
                // CalculateRollupField is a Web API *function*: it is called with GET and returns
                // the target record (crmbaseentity) carrying the recalculated column.
                var targetInfo = await _client.GetEntitySetInfoAsync(rollup.Target.LogicalName, cancellationToken);
                var target = $"{targetInfo.EntitySetName}({rollup.Target.Id:D})";
                var path = $"{_client.ApiPath}/CalculateRollupField(Target=@target,FieldName=@field)" +
                           $"?@target={Uri.EscapeDataString("{'@odata.id':'" + target + "'}")}" +
                           $"&@field={Uri.EscapeDataString("'" + rollup.FieldName.Replace("'", "''", StringComparison.Ordinal) + "'")}";
                using var document = await _client.GetJsonAsync(path, cancellationToken);
                var entity = await ToEntityAsync(rollup.Target.LogicalName, targetInfo, document.RootElement, cancellationToken);
                if (entity.Id == Guid.Empty)
                {
                    entity.Id = rollup.Target.Id;
                }

                var response = new CalculateRollupFieldResponse();
                response.Results["Entity"] = entity;
                response.Results["CalculateRollupField"] = entity.Attributes.TryGetValue(rollup.FieldName, out var value)
                    ? value switch
                    {
                        Money money => money.Value,
                        int or long or decimal or double => value,
                        _ => null
                    }
                    : null;
                return response;
            }

            case SetStateRequest setState:
            {
                var attributes = new Dictionary<string, object?>();
                if (setState.State is not null)
                {
                    attributes["statecode"] = setState.State.Value;
                }

                // Status -1 means "the default status for this state", as in the SDK: let CRM pick it.
                if (setState.Status is not null && setState.Status.Value != -1)
                {
                    attributes["statuscode"] = setState.Status.Value;
                }

                await _client.UpdateAsync(setState.Entity.LogicalName, setState.Entity.Id, attributes, cancellationToken);
                return new OrganizationResponse();
            }

            case WhoAmIRequest:
            {
                using var document = await _client.GetJsonAsync($"{_client.ApiPath}/WhoAmI", cancellationToken);
                var root = document.RootElement;
                var response = new WhoAmIResponse();
                response.Results["UserId"] = Guid.Parse(root.GetProperty("UserId").GetString()!);
                response.Results["BusinessUnitId"] = Guid.Parse(root.GetProperty("BusinessUnitId").GetString()!);
                response.Results["OrganizationId"] = Guid.Parse(root.GetProperty("OrganizationId").GetString()!);
                return response;
            }

            case AddMembersTeamRequest addMembers:
                await ChangeTeamMembersAsync("AddMembersTeam", addMembers.TeamId, addMembers.MemberIds, cancellationToken);
                return new OrganizationResponse();

            case RemoveMembersTeamRequest removeMembers:
                await ChangeTeamMembersAsync("RemoveMembersTeam", removeMembers.TeamId, removeMembers.MemberIds, cancellationToken);
                return new OrganizationResponse();

            case RetrieveAttributeRequest retrieveAttribute:
            {
                var metadataJson = await _client.GetAttributeMetadataAsync(
                    retrieveAttribute.EntityLogicalName,
                    retrieveAttribute.LogicalName,
                    cancellationToken);
                var response = new RetrieveAttributeResponse();
                response.Results["AttributeMetadata"] = BuildAttributeMetadata(metadataJson);
                return response;
            }

            case RetrieveRelationshipRequest retrieveRelationship:
            {
                var metadataJson = await _client.GetRelationshipMetadataAsync(
                    retrieveRelationship.Name,
                    retrieveRelationship.MetadataId,
                    cancellationToken);
                var response = new RetrieveRelationshipResponse();
                response.Results["RelationshipMetadata"] = BuildRelationshipMetadata(metadataJson);
                return response;
            }

            case SetBusinessSystemUserRequest setBusiness:
            {
                // The Web API action is bound to systemuser and takes entity-valued parameters:
                // BusinessUnit (businessunit) and ReassignPrincipal (systemuser or team).
                var principal = setBusiness.ReassignPrincipal;
                if (string.IsNullOrWhiteSpace(principal?.LogicalName) || principal.Id == Guid.Empty)
                {
                    throw new ArgumentException(
                        "SetBusinessSystemUserRequest.ReassignPrincipal must reference the systemuser or team that receives the user's records.");
                }

                var userInfo = await _client.GetEntitySetInfoAsync("systemuser", cancellationToken);
                await _client.PostAsync(
                    $"{_client.ApiPath}/{Uri.EscapeDataString(userInfo.EntitySetName)}({setBusiness.UserId:D})/" +
                    "Microsoft.Dynamics.CRM.SetBusinessSystemUser",
                    new Dictionary<string, object?>
                    {
                        ["BusinessUnit"] = new Dictionary<string, object?>
                        {
                            ["@odata.type"] = "Microsoft.Dynamics.CRM.businessunit",
                            ["businessunitid"] = setBusiness.BusinessId.ToString("D")
                        },
                        ["ReassignPrincipal"] = new Dictionary<string, object?>
                        {
                            ["@odata.type"] = $"Microsoft.Dynamics.CRM.{principal.LogicalName}",
                            [$"{principal.LogicalName}id"] = principal.Id.ToString("D")
                        }
                    },
                    cancellationToken);
                return new OrganizationResponse();
            }

            default:
                throw new NotSupportedException(
                    $"CRM request '{request.RequestName}' is not supported by the CRM Web API organization service yet.");
        }
    }

    private static OrganizationRequest NormalizeRequest(OrganizationRequest request)
    {
        if (request.GetType() != typeof(OrganizationRequest))
        {
            return request;
        }

        object? Get(string name) => request.Parameters.TryGetValue(name, out var value) ? value : null;

        Guid GetGuid(string name) => Get(name) switch
        {
            Guid guid => guid,
            EntityReference reference => reference.Id,
            string text when Guid.TryParse(text, out var parsed) => parsed,
            _ => Guid.Empty
        };

        return request.RequestName switch
        {
            "Retrieve" => BuildRetrieve(request),
            "Create" => new CreateRequest { Target = Get("Target") as Entity ?? new Entity() },
            "Update" => new UpdateRequest { Target = Get("Target") as Entity ?? new Entity() },
            "Delete" => new DeleteRequest { Target = Get("Target") as EntityReference ?? new EntityReference() },
            "RetrieveMultiple" => new RetrieveMultipleRequest { Query = Get("Query") as QueryBase ?? new QueryExpression() },
            "ExecuteWorkflow" => new ExecuteWorkflowRequest
            {
                EntityId = GetGuid("EntityId"),
                WorkflowId = GetGuid("WorkflowId")
            },
            "WhoAmI" => new WhoAmIRequest(),
            "SetState" => new SetStateRequest
            {
                Entity = Get("Entity") as EntityReference ?? new EntityReference(),
                State = Get("State") as OptionSetValue ?? new OptionSetValue(),
                Status = Get("Status") as OptionSetValue ?? new OptionSetValue()
            },
            "AddMembersTeam" => new AddMembersTeamRequest
            {
                TeamId = GetGuid("TeamId"),
                MemberIds = Get("MemberIds") as Guid[] ?? Array.Empty<Guid>()
            },
            "RemoveMembersTeam" => new RemoveMembersTeamRequest
            {
                TeamId = GetGuid("TeamId"),
                MemberIds = Get("MemberIds") as Guid[] ?? Array.Empty<Guid>()
            },
            "CalculateRollupField" => new CalculateRollupFieldRequest
            {
                Target = Get("Target") as EntityReference ?? new EntityReference(),
                FieldName = Get("FieldName") as string ?? string.Empty
            },
            "ExecuteMultiple" => BuildExecuteMultiple(request),
            "SetBusinessSystemUser" => new SetBusinessSystemUserRequest
            {
                BusinessId = GetGuid("BusinessId"),
                UserId = GetGuid("UserId"),
                ReassignPrincipal = Get("ReassignPrincipal") as EntityReference ?? new EntityReference()
            },
            "RetrieveRelationship" => new RetrieveRelationshipRequest
            {
                Name = Get("Name") as string,
                MetadataId = GetGuid("MetadataId"),
                RetrieveAsIfPublished = Get("RetrieveAsIfPublished") is true
            },
            "RetrieveAttribute" => new RetrieveAttributeRequest
            {
                EntityLogicalName = Get("EntityLogicalName") as string ?? string.Empty,
                LogicalName = Get("LogicalName") as string ?? string.Empty,
                RetrieveAsIfPublished = Get("RetrieveAsIfPublished") is true
            },
            _ => request
        };

        static RetrieveRequest BuildRetrieve(OrganizationRequest source)
        {
            var retrieve = new RetrieveRequest
            {
                Target = source.Parameters.TryGetValue("Target", out var target) && target is EntityReference reference
                    ? reference
                    : new EntityReference(),
                ColumnSet = source.Parameters.TryGetValue("ColumnSet", out var columnSet) && columnSet is ColumnSet columns
                    ? columns
                    : new ColumnSet(false)
            };
            if (source.Parameters.TryGetValue("RelatedEntitiesQuery", out var related)
                && related is RelationshipQueryCollection relatedEntities)
            {
                retrieve.RelatedEntitiesQuery = relatedEntities;
            }

            return retrieve;
        }

        static ExecuteMultipleRequest BuildExecuteMultiple(OrganizationRequest source)
        {
            var multiple = new ExecuteMultipleRequest
            {
                Settings = source.Parameters.TryGetValue("Settings", out var settings)
                           && settings is ExecuteMultipleSettings multipleSettings
                    ? multipleSettings
                    : new ExecuteMultipleSettings()
            };
            if (source.Parameters.TryGetValue("Requests", out var requests)
                && requests is IEnumerable<OrganizationRequest> requestItems)
            {
                multiple.Requests.AddRange(requestItems);
            }

            return multiple;
        }
    }

    // ---------------------------------------------------------------------
    // Related-entity retrieval (RetrieveRequest.RelatedEntitiesQuery).
    // ---------------------------------------------------------------------

    private async Task<EntityCollection> RetrieveRelatedAsync(
        string sourceEntityName,
        Guid sourceId,
        string relationshipSchemaName,
        QueryBase query,
        CancellationToken cancellationToken)
    {
        string relatedEntityName;
        ColumnSet columnSet;
        FilterExpression? filter;
        List<OrderExpression>? orders;
        int topCount;
        var hasLinkEntities = false;

        switch (query)
        {
            case QueryExpression expression:
                relatedEntityName = expression.EntityName;
                columnSet = expression.ColumnSet;
                filter = expression.Criteria;
                orders = expression.Orders;
                topCount = expression.TopCount;
                hasLinkEntities = expression.LinkEntities.Count > 0;
                break;

            case QueryByAttribute byAttribute:
                relatedEntityName = byAttribute.EntityName;
                columnSet = byAttribute.ColumnSet;
                filter = new FilterExpression();
                for (var index = 0; index < byAttribute.Attributes.Count; index++)
                {
                    filter.AddCondition(new ConditionExpression(
                        byAttribute.Attributes[index],
                        ConditionOperator.Equal,
                        byAttribute.Values[index]));
                }

                orders = byAttribute.Orders;
                topCount = byAttribute.TopCount;
                break;

            default:
                throw new NotSupportedException(
                    $"Related query type '{query.GetType().Name}' is not supported by the CRM Web API organization service yet.");
        }

        var sourceInfo = await _client.GetEntitySetInfoAsync(sourceEntityName, cancellationToken);
        var relatedInfo = await _client.GetEntitySetInfoAsync(relatedEntityName, cancellationToken);
        var navigationProperty = await _client.GetCollectionNavigationPropertyAsync(
            sourceEntityName,
            relationshipSchemaName,
            relatedEntityName,
            cancellationToken);

        var path = $"{_client.ApiPath}/{Uri.EscapeDataString(sourceInfo.EntitySetName)}({sourceId:D})/" +
                   Uri.EscapeDataString(navigationProperty);
        var requestedColumns = columnSet.Columns;
        if (!columnSet.AllColumns)
        {
            // Filter/order columns must be fetched too because the filter runs in memory.
            var selectColumns = requestedColumns
                .Concat(CollectFilterAttributes(filter))
                .Concat(orders?.Select(order => order.AttributeName) ?? Enumerable.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var select = await BuildSelectAsync(relatedEntityName, selectColumns, relatedInfo.PrimaryIdAttribute, cancellationToken);
            if (select.Count > 0)
            {
                path += "?$select=" + Uri.EscapeDataString(string.Join(",", select));
            }
        }

        using var document = await _client.GetJsonAsync(path, cancellationToken);
        var entities = new List<Entity>();
        var records = new List<JsonElement>();
        CollectRelatedPage(document.RootElement, records);
        var nextLink = GetNextLink(document.RootElement);
        for (var page = 0; nextLink is not null && page < 10000; page++)
        {
            using var nextDocument = await _client.GetJsonAsync(nextLink, cancellationToken);
            CollectRelatedPage(nextDocument.RootElement, records);
            nextLink = GetNextLink(nextDocument.RootElement);
        }

        foreach (var record in records)
        {
            var entity = await ToEntityAsync(relatedEntityName, relatedInfo, record, cancellationToken);
            if (filter is null || MatchesFilter(entity, filter))
            {
                entities.Add(entity);
            }
        }

        if (orders is { Count: > 0 })
        {
            IOrderedEnumerable<Entity>? ordered = null;
            foreach (var order in orders)
            {
                object? Selector(Entity entity) => entity.Contains(order.AttributeName) ? entity[order.AttributeName] : null;
                ordered = ordered is null
                    ? order.OrderType == OrderType.Ascending
                        ? entities.OrderBy(Selector)
                        : entities.OrderByDescending(Selector)
                    : order.OrderType == OrderType.Ascending
                        ? ordered.ThenBy(Selector)
                        : ordered.ThenByDescending(Selector);
            }

            entities = ordered?.ToList() ?? entities;
        }

        if (topCount > 0)
        {
            entities = entities.Take(topCount).ToList();
        }

        if (!columnSet.AllColumns && !hasLinkEntities)
        {
            // Drop the filter/order columns the caller did not ask for, so Attributes matches the
            // requested ColumnSet like the legacy SDK. This runs after sorting, which needs them.
            // Link aliases are left untouched.
            var requested = new HashSet<string>(requestedColumns, StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                foreach (var attributeName in entity.Attributes.Keys.ToList())
                {
                    if (!requested.Contains(attributeName))
                    {
                        entity.Attributes.Remove(attributeName);
                    }
                }

                foreach (var attributeName in entity.FormattedValues.Keys.ToList())
                {
                    if (!requested.Contains(attributeName))
                    {
                        entity.FormattedValues.Remove(attributeName);
                    }
                }
            }
        }

        return new EntityCollection
        {
            Entities = entities,
            MoreRecords = false,
            TotalRecordCount = entities.Count
        };
    }

    private static void CollectRelatedPage(JsonElement root, List<JsonElement> records)
    {
        if (root.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            records.AddRange(values.EnumerateArray().Select(item => item.Clone()));
        }
    }

    private static string? GetNextLink(JsonElement root)
        => root.TryGetProperty("@odata.nextLink", out var nextLink) && nextLink.ValueKind == JsonValueKind.String
            ? nextLink.GetString()
            : null;

    private static IEnumerable<string> CollectFilterAttributes(FilterExpression? filter)
    {
        if (filter is null)
        {
            yield break;
        }

        foreach (var condition in filter.Conditions)
        {
            if (!string.IsNullOrWhiteSpace(condition.AttributeName))
            {
                yield return condition.AttributeName;
            }
        }

        foreach (var nested in filter.Filters)
        {
            foreach (var attributeName in CollectFilterAttributes(nested))
            {
                yield return attributeName;
            }
        }
    }

    /// <summary>
    /// Related-record filters are evaluated in memory because the Web API cannot express a
    /// QueryExpression over a navigation property. Only the operators ISV pages use are mapped;
    /// anything else throws instead of silently returning wrong rows.
    /// </summary>
    private static bool MatchesFilter(Entity entity, FilterExpression filter)
    {
        var results = new List<bool>();
        foreach (var condition in filter.Conditions)
        {
            results.Add(MatchesCondition(entity, condition));
        }

        foreach (var nested in filter.Filters)
        {
            results.Add(MatchesFilter(entity, nested));
        }

        if (results.Count == 0)
        {
            return true;
        }

        return filter.FilterOperator == LogicalOperator.Or
            ? results.Any(match => match)
            : results.All(match => match);
    }

    private static bool MatchesCondition(Entity entity, ConditionExpression condition)
    {
        var actual = entity.Contains(condition.AttributeName) ? entity[condition.AttributeName] : null;
        var expected = condition.Value;

        switch (condition.Operator)
        {
            case ConditionOperator.Null:
                return actual is null;
            case ConditionOperator.NotNull:
                return actual is not null;
            case ConditionOperator.Equal:
                return AreEqual(actual, expected);
            case ConditionOperator.NotEqual:
                return !AreEqual(actual, expected);
            case ConditionOperator.In:
                return condition.Values.Any(value => AreEqual(actual, value));
            case ConditionOperator.NotIn:
                return !condition.Values.Any(value => AreEqual(actual, value));
            case ConditionOperator.Like:
            case ConditionOperator.BeginsWith:
            case ConditionOperator.EndsWith:
            case ConditionOperator.Contains:
                return MatchesText(actual?.ToString(), condition.Operator, expected?.ToString());
            case ConditionOperator.NotLike:
            case ConditionOperator.DoesNotBeginWith:
            case ConditionOperator.DoesNotEndWith:
            case ConditionOperator.DoesNotContain:
                return !MatchesText(actual?.ToString(), NegateTextOperator(condition.Operator), expected?.ToString());
            case ConditionOperator.GreaterThan:
            case ConditionOperator.LessThan:
            case ConditionOperator.GreaterEqual:
            case ConditionOperator.LessEqual:
            {
                var comparison = CompareValues(actual, expected);
                if (comparison is null)
                {
                    return false;
                }

                return condition.Operator switch
                {
                    ConditionOperator.GreaterThan => comparison > 0,
                    ConditionOperator.LessThan => comparison < 0,
                    ConditionOperator.GreaterEqual => comparison >= 0,
                    _ => comparison <= 0
                };
            }

            default:
                throw new NotSupportedException(
                    $"In-memory related-record filtering does not support '{condition.Operator}' yet.");
        }
    }

    private static ConditionOperator NegateTextOperator(ConditionOperator conditionOperator) => conditionOperator switch
    {
        ConditionOperator.NotLike => ConditionOperator.Like,
        ConditionOperator.DoesNotBeginWith => ConditionOperator.BeginsWith,
        ConditionOperator.DoesNotEndWith => ConditionOperator.EndsWith,
        _ => ConditionOperator.Contains
    };

    private static bool MatchesText(string? actual, ConditionOperator conditionOperator, string? expected)
    {
        if (actual is null || expected is null)
        {
            return false;
        }

        switch (conditionOperator)
        {
            case ConditionOperator.Like:
            {
                var pattern = "^" + Regex.Escape(expected).Replace("%", ".*").Replace("_", ".") + "$";
                return Regex.IsMatch(actual, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            }

            case ConditionOperator.BeginsWith:
                return actual.StartsWith(expected, StringComparison.OrdinalIgnoreCase);
            case ConditionOperator.EndsWith:
                return actual.EndsWith(expected, StringComparison.OrdinalIgnoreCase);
            case ConditionOperator.Contains:
                return actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    private static bool AreEqual(object? left, object? right)
    {
        left = UnwrapValue(left);
        right = UnwrapValue(right);
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left is string leftText && right is string rightText)
        {
            return string.Equals(leftText, rightText, StringComparison.OrdinalIgnoreCase);
        }

        if (left is Guid leftGuid)
        {
            return right is Guid rightGuid
                ? leftGuid == rightGuid
                : Guid.TryParse(right.ToString(), out var parsed) && parsed == leftGuid;
        }

        if (right is Guid)
        {
            return AreEqual(right, left);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            return Convert.ToDecimal(left) == Convert.ToDecimal(right);
        }

        return left.Equals(right);
    }

    private static int? CompareValues(object? left, object? right)
    {
        left = UnwrapValue(left);
        right = UnwrapValue(right);
        if (left is null || right is null)
        {
            return null;
        }

        if (left is DateTime leftDate && DateTime.TryParse(right.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var rightDate))
        {
            return leftDate.CompareTo(rightDate);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            return Convert.ToDecimal(left).CompareTo(Convert.ToDecimal(right));
        }

        return string.Compare(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static object? UnwrapValue(object? value) => value switch
    {
        OptionSetValue optionSet => optionSet.Value,
        Money money => money.Value,
        EntityReference reference => reference.Id,
        _ => value
    };

    private static bool IsNumeric(object value)
        => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    // ---------------------------------------------------------------------
    // Attribute metadata mapping (RetrieveAttributeRequest).
    // ---------------------------------------------------------------------

    private static AttributeMetadata BuildAttributeMetadata(JsonElement metadata)
    {
        var attributeType = metadata.TryGetProperty("AttributeType", out var typeElement)
            ? typeElement.GetString()
            : null;

        EnumAttributeMetadata? enumMetadata = attributeType switch
        {
            "Picklist" => new PicklistAttributeMetadata(),
            "MultiSelectPicklist" => new MultiSelectPicklistAttributeMetadata(),
            "State" => new StateAttributeMetadata(),
            "Status" => new StatusAttributeMetadata(),
            _ => null
        };

        AttributeMetadata result = enumMetadata ?? (attributeType == "String"
            ? new StringAttributeMetadata()
            : new AttributeMetadata());
        result.LogicalName = metadata.TryGetProperty("LogicalName", out var logicalName)
            ? logicalName.GetString()
            : null;
        result.AttributeType = attributeType;
        result.DisplayName = ReadLabel(metadata, "DisplayName");
        result.Description = ReadLabel(metadata, "Description");

        if (result is StringAttributeMetadata stringMetadata
            && metadata.TryGetProperty("MaxLength", out var maxLength)
            && maxLength.TryGetInt32(out var maxLengthValue))
        {
            stringMetadata.MaxLength = maxLengthValue;
        }

        if (enumMetadata is not null
            && metadata.TryGetProperty("OptionSet", out var optionSet)
            && optionSet.ValueKind == JsonValueKind.Object)
        {
            var options = new OptionSetMetadata();
            if (optionSet.TryGetProperty("Options", out var optionValues) && optionValues.ValueKind == JsonValueKind.Array)
            {
                foreach (var option in optionValues.EnumerateArray())
                {
                    options.Options.Add(new OptionMetadata
                    {
                        Value = option.TryGetProperty("Value", out var value) && value.TryGetInt32(out var parsed)
                            ? parsed
                            : null,
                        Label = ReadLabel(option, "Label")
                    });
                }
            }

            enumMetadata.OptionSet = options;
        }

        return result;
    }

    private static RelationshipMetadataBase BuildRelationshipMetadata(JsonElement metadata)
    {
        string? Text(string name) => metadata.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

        bool? Flag(string name)
        {
            if (!metadata.TryGetProperty(name, out var value))
            {
                return null;
            }

            // Managed properties come back as {"Value": true, ...}; plain flags as true/false.
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Value", out var inner))
            {
                value = inner;
            }

            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }

        var odataType = Text("@odata.type") ?? string.Empty;
        var relationshipType = Text("RelationshipType");
        var isManyToMany = odataType.EndsWith("ManyToManyRelationshipMetadata", StringComparison.Ordinal)
                           || string.Equals(relationshipType, "ManyToManyRelationship", StringComparison.Ordinal)
                           || metadata.TryGetProperty("IntersectEntityName", out _);

        RelationshipMetadataBase result;
        if (isManyToMany)
        {
            result = new ManyToManyRelationshipMetadata
            {
                Entity1LogicalName = Text("Entity1LogicalName"),
                Entity2LogicalName = Text("Entity2LogicalName"),
                IntersectEntityName = Text("IntersectEntityName"),
                Entity1IntersectAttribute = Text("Entity1IntersectAttribute"),
                Entity2IntersectAttribute = Text("Entity2IntersectAttribute"),
                Entity1NavigationPropertyName = Text("Entity1NavigationPropertyName"),
                Entity2NavigationPropertyName = Text("Entity2NavigationPropertyName")
            };
        }
        else if (odataType.EndsWith("OneToManyRelationshipMetadata", StringComparison.Ordinal)
                 || string.Equals(relationshipType, "OneToManyRelationship", StringComparison.Ordinal)
                 || metadata.TryGetProperty("ReferencingEntity", out _))
        {
            result = new OneToManyRelationshipMetadata
            {
                ReferencedEntity = Text("ReferencedEntity"),
                ReferencedAttribute = Text("ReferencedAttribute"),
                ReferencingEntity = Text("ReferencingEntity"),
                ReferencingAttribute = Text("ReferencingAttribute"),
                ReferencedEntityNavigationPropertyName = Text("ReferencedEntityNavigationPropertyName"),
                ReferencingEntityNavigationPropertyName = Text("ReferencingEntityNavigationPropertyName"),
                IsHierarchical = Flag("IsHierarchical")
            };
        }
        else
        {
            throw new NotSupportedException(
                $"CRM returned relationship metadata of an unknown type '{odataType}'.");
        }

        result.SchemaName = Text("SchemaName");
        result.MetadataId = Guid.TryParse(Text("MetadataId"), out var metadataId) ? metadataId : null;
        result.IsCustomRelationship = Flag("IsCustomRelationship");
        result.IsManaged = Flag("IsManaged");
        result.IsValidForAdvancedFind = Flag("IsValidForAdvancedFind");
        result.IntroducedVersion = Text("IntroducedVersion");
        return result;
    }

    private static Label ReadLabel(JsonElement parent, string propertyName)
    {
        var label = new Label();
        if (!parent.TryGetProperty(propertyName, out var labelElement)
            || labelElement.ValueKind != JsonValueKind.Object)
        {
            return label;
        }

        if (labelElement.TryGetProperty("LocalizedLabels", out var localizedLabels)
            && localizedLabels.ValueKind == JsonValueKind.Array)
        {
            foreach (var localizedLabel in localizedLabels.EnumerateArray())
            {
                label.LocalizedLabels.Add(new LocalizedLabel
                {
                    LanguageCode = localizedLabel.TryGetProperty("LanguageCode", out var language)
                                   && language.TryGetInt32(out var languageCode)
                        ? languageCode
                        : 0,
                    Label = localizedLabel.TryGetProperty("Label", out var text) ? text.GetString() : null
                });
            }
        }

        if (labelElement.TryGetProperty("UserLocalizedLabel", out var userLabel)
            && userLabel.ValueKind == JsonValueKind.Object)
        {
            label.UserLocalizedLabel = new LocalizedLabel
            {
                LanguageCode = userLabel.TryGetProperty("LanguageCode", out var userLanguage)
                               && userLanguage.TryGetInt32(out var userLanguageCode)
                    ? userLanguageCode
                    : 0,
                Label = userLabel.TryGetProperty("Label", out var userText) ? userText.GetString() : null
            };
        }

        return label;
    }

    // ---------------------------------------------------------------------
    // Conversion helpers.
    // ---------------------------------------------------------------------

    private async Task<List<string>> BuildSelectAsync(
        string entityName,
        string[] columns,
        string primaryIdAttribute,
        CancellationToken cancellationToken)
    {
        var select = new List<string> { primaryIdAttribute };
        if (columns.Length == 0)
        {
            return select;
        }

        var types = await _client.GetAttributeTypesAsync(entityName, cancellationToken);
        foreach (var column in columns)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                continue;
            }

            select.Add(types.TryGetValue(column, out var attributeType) && LookupAttributeTypes.Contains(attributeType)
                ? $"_{column}_value"
                : column);
        }

        return select.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private const string FormattedValueSuffix = "@OData.Community.Display.V1.FormattedValue";
    private const string LookupLogicalNameSuffix = "@Microsoft.Dynamics.CRM.lookuplogicalname";

    /// <summary>W/"12345" → "12345" (the SDK's RowVersion is the bare version number).</summary>
    internal static string? ParseRowVersion(string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
        {
            return null;
        }

        var value = etag.Trim();
        if (value.StartsWith("W/", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value.Trim('"');
    }

    private async Task<Entity> ToEntityAsync(
        string entityLogicalName,
        CrmEntitySetInfo info,
        JsonElement record,
        CancellationToken cancellationToken,
        FetchAliases? aliases = null)
    {
        aliases ??= FetchAliases.Empty;
        var attributeTypes = await _client.GetAttributeTypesAsync(entityLogicalName, cancellationToken);
        var entity = new Entity(entityLogicalName);
        if (record.TryGetProperty(info.PrimaryIdAttribute, out var idElement)
            && Guid.TryParse(idElement.GetString(), out var id))
        {
            entity.Id = id;
        }

        if (record.TryGetProperty("@odata.etag", out var etagElement))
        {
            entity.RowVersion = ParseRowVersion(etagElement.GetString());
        }

        var formattedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in record.EnumerateObject())
        {
            if (property.Name.EndsWith(FormattedValueSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var attributeName = NormalizeAttributeName(DecodeColumnName(property.Name[..^FormattedValueSuffix.Length]));
                formattedValues[attributeName] = property.Value.GetString() ?? "";
            }
        }

        foreach (var property in record.EnumerateObject())
        {
            // Annotations are "<column>@<term>"; '@' never appears in a column name as sent
            // (CRM encodes it as _x0040_), so test the raw name before decoding.
            if (property.Name.Contains('@'))
            {
                continue;
            }

            var name = DecodeColumnName(property.Name);

            // An alias declared on an <attribute> (aggregates, or renamed columns): the SDK
            // returns these as AliasedValue keyed by the alias.
            if (aliases.Columns.TryGetValue(name, out var aliasedColumn))
            {
                entity.Attributes[name] = await ToAliasedValueAsync(
                    aliasedColumn, record, property, formattedValues, cancellationToken);
                continue;
            }

            var separator = name.IndexOf('.');
            if (separator > 0)
            {
                // A link-entity column, "<link alias>.<attribute>".
                var alias = name[..separator];
                var linkedName = name[(separator + 1)..];
                aliases.Links.TryGetValue(alias, out var linkedEntityName);
                var linkedTypes = linkedEntityName is null
                    ? null
                    : await _client.GetAttributeTypesAsync(linkedEntityName, cancellationToken);
                var linkedAttribute = StripLookupValueWrapper(linkedName);
                string? linkedAttributeType = null;
                linkedTypes?.TryGetValue(linkedAttribute, out linkedAttributeType);
                var key = $"{alias}.{linkedAttribute}";

                object? linkedValue;
                if (linkedAttribute != linkedName || IsLookupType(linkedAttributeType))
                {
                    linkedValue = await ReadReferenceAsync(
                        linkedEntityName, linkedAttribute, record, property, key, formattedValues, cancellationToken);
                    if (linkedValue is null)
                    {
                        continue;
                    }
                }
                else
                {
                    linkedValue = ConvertValue(property.Value, linkedAttributeType);
                }

                entity.Attributes[key] = new AliasedValue(linkedEntityName ?? alias, linkedAttribute, linkedValue);
                continue;
            }

            if (name.StartsWith('_') && name.EndsWith("_value", StringComparison.OrdinalIgnoreCase))
            {
                var attributeName = StripLookupValueWrapper(name);
                var reference = await ReadReferenceAsync(
                    entityLogicalName, attributeName, record, property, attributeName, formattedValues, cancellationToken);
                if (reference is not null)
                {
                    entity.Attributes[attributeName] = reference;
                }

                continue;
            }

            attributeTypes.TryGetValue(name, out var attributeType);
            entity.Attributes[name] = ConvertValue(property.Value, attributeType);
        }

        foreach (var formatted in formattedValues)
        {
            entity.FormattedValues[formatted.Key] = formatted.Value;
        }

        return entity;
    }

    /// <summary>
    /// A lookup column → EntityReference. The entity type comes from the lookuplogicalname
    /// annotation; when CRM did not send it, from the lookup's metadata if it has exactly one
    /// target. A polymorphic lookup without the annotation keeps an empty LogicalName.
    /// </summary>
    private async Task<EntityReference?> ReadReferenceAsync(
        string? entityLogicalName,
        string attributeName,
        JsonElement record,
        JsonProperty property,
        string formattedKey,
        IReadOnlyDictionary<string, string> formattedValues,
        CancellationToken cancellationToken)
    {
        if (property.Value.ValueKind != JsonValueKind.String || !Guid.TryParse(property.Value.GetString(), out var referenceId))
        {
            return null;
        }

        var logicalName = record.TryGetProperty(property.Name + LookupLogicalNameSuffix, out var lookupType)
                          && lookupType.ValueKind == JsonValueKind.String
            ? lookupType.GetString() ?? string.Empty
            : string.Empty;
        if (logicalName.Length == 0 && entityLogicalName is not null)
        {
            var targets = await _client.GetLookupTargetsAsync(entityLogicalName, attributeName, cancellationToken);
            if (targets.Count == 1)
            {
                logicalName = targets[0];
            }
        }

        var reference = new EntityReference(logicalName, referenceId);
        if (formattedValues.TryGetValue(formattedKey, out var displayName))
        {
            reference.Name = displayName;
        }

        return reference;
    }

    private async Task<AliasedValue> ToAliasedValueAsync(
        AliasedColumn column,
        JsonElement record,
        JsonProperty property,
        IReadOnlyDictionary<string, string> formattedValues,
        CancellationToken cancellationToken)
    {
        var types = await _client.GetAttributeTypesAsync(column.EntityLogicalName, cancellationToken);
        types.TryGetValue(column.AttributeLogicalName, out var attributeType);

        object? value;
        switch (column.Aggregate?.ToLowerInvariant())
        {
            case "count":
            case "countcolumn":
                value = ConvertValue(property.Value, "Integer");
                break;
            case "avg":
                value = property.Value.ValueKind == JsonValueKind.Number
                    ? attributeType == "Money" ? new Money(property.Value.GetDecimal()) : property.Value.GetDecimal()
                    : ConvertValue(property.Value, null);
                break;
            default:
                // A date grouping (groupby on a date with dategrouping="year" and so on) returns
                // the number of the year, month, ... rather than a date.
                value = column.DateGrouping
                    ? ConvertValue(property.Value, null)
                    : IsLookupType(attributeType)
                        ? await ReadReferenceAsync(column.EntityLogicalName, column.AttributeLogicalName, record, property,
                            DecodeColumnName(property.Name), formattedValues, cancellationToken)
                        : ConvertValue(property.Value, attributeType);
                break;
        }

        return new AliasedValue(column.EntityLogicalName, column.AttributeLogicalName, value);
    }

    private static bool IsLookupType(string? attributeType)
        => attributeType is not null && LookupAttributeTypes.Contains(attributeType);

    /// <summary>
    /// CRM v8.x encodes '.' and '@' in FetchXML result column names as _x002e_ and _x0040_
    /// (for link-entity columns). Only those two escapes are decoded: a general XML-name decode
    /// would corrupt custom names that happen to contain "_x" followed by four hex digits.
    /// </summary>
    internal static string DecodeColumnName(string name)
        => name.Contains("_x00", StringComparison.Ordinal)
            ? name.Replace("_x002e_", ".", StringComparison.Ordinal).Replace("_x0040_", "@", StringComparison.Ordinal)
            : name;

    private static string StripLookupValueWrapper(string name)
        => name.StartsWith('_') && name.EndsWith("_value", StringComparison.OrdinalIgnoreCase) && name.Length > "__value".Length
            ? name[1..^"_value".Length]
            : name;

    private static string NormalizeAttributeName(string name)
    {
        var separator = name.IndexOf('.');
        if (separator > 0)
        {
            return name[..(separator + 1)] + NormalizeAttributeName(name[(separator + 1)..]);
        }

        return StripLookupValueWrapper(name);
    }

    /// <summary>
    /// The SDK returns an entity with no attributes for an empty ColumnSet; the Web API always
    /// echoes the primary key, so drop it to keep Contains(primaryId) false like the legacy SDK.
    /// </summary>
    private static void RemovePrimaryIdForEmptyColumnSet(Entity entity, ColumnSet columnSet, string primaryIdAttribute)
    {
        if (columnSet.AllColumns || columnSet.Columns.Count > 0)
        {
            return;
        }

        entity.Attributes.Remove(primaryIdAttribute);
        entity.FormattedValues.Remove(primaryIdAttribute);
    }

    private static bool IsEmptyColumnSet(QueryBase query) => query switch
    {
        QueryExpression expression => !expression.ColumnSet.AllColumns && expression.ColumnSet.Columns.Count == 0,
        QueryByAttribute byAttribute => !byAttribute.ColumnSet.AllColumns && byAttribute.ColumnSet.Columns.Count == 0,
        FetchExpression fetch => FetchSelectsNoColumns(fetch.Query),
        _ => false
    };

    private static bool FetchSelectsNoColumns(string fetchXml)
    {
        try
        {
            var rootEntity = XDocument.Parse(fetchXml).Root?.Element("entity");
            if (rootEntity is null)
            {
                return false;
            }

            return !rootEntity.Elements().Any(element =>
                element.Name.LocalName is "attribute" or "all-attributes");
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    private static object? ConvertValue(JsonElement value, string? attributeType)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
            {
                var text = value.GetString();
                if (string.Equals(attributeType, "DateTime", StringComparison.OrdinalIgnoreCase)
                    && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date))
                {
                    return date;
                }

                if (string.Equals(attributeType, "Uniqueidentifier", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(text, out var guid))
                {
                    return guid;
                }

                return text;
            }
            case JsonValueKind.Number:
                // Try* reads: an aggregate (sum) can exceed the column's own range, and a
                // number that does not fit the declared type must not throw mid-mapping.
                return attributeType switch
                {
                    "Money" => new Money(value.GetDecimal()),
                    "Decimal" => value.GetDecimal(),
                    "Double" => value.GetDouble(),
                    "BigInt" => value.TryGetInt64(out var bigValue) ? bigValue : ReadNumber(value),
                    "Picklist" or "State" or "Status" or "MultiSelectPicklist" when value.TryGetInt32(out var optionValue)
                        => new OptionSetValue(optionValue),
                    // "Integer" and untyped numbers: int when it fits, like the SDK.
                    _ => ReadNumber(value)
                };
            default:
                return value.GetRawText();
        }
    }

    /// <summary>
    /// The narrowest CLR number that holds a JSON number: int, then long, decimal, double.
    /// Each branch returns its own boxed value; a single conditional expression would give
    /// every branch the common type (decimal) and box an int as a decimal.
    /// </summary>
    private static object ReadNumber(JsonElement value)
    {
        if (value.TryGetInt32(out var int32Value))
        {
            return int32Value;
        }

        if (value.TryGetInt64(out var int64Value))
        {
            return int64Value;
        }

        if (value.TryGetDecimal(out var decimalValue))
        {
            return decimalValue;
        }

        return value.GetDouble();
    }

    /// <summary>
    /// Entity attributes → Web API JSON body. EntityReference becomes an
    /// <c>navigation@odata.bind</c>, OptionSetValue an int, Money a decimal, and DateTime is
    /// formatted for the attribute's EDM type (Edm.Date or Edm.DateTimeOffset).
    /// </summary>
    private sealed record WritePlan(IReadOnlyDictionary<string, object?> Payload, IReadOnlyList<string> LookupsToClear);

    private async Task<WritePlan> BuildWritePlanAsync(Entity entity, CancellationToken cancellationToken)
    {
        var info = await _client.GetEntitySetInfoAsync(entity.LogicalName, cancellationToken);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        var lookupsToClear = new List<string>();
        IReadOnlyDictionary<string, string>? attributeTypes = null;
        foreach (var attribute in entity.Attributes)
        {
            // A retrieved entity carries its primary key in Attributes; the Web API rejects
            // read-only key attributes in a write payload, so drop it like the SDK does.
            if (string.Equals(attribute.Key, info.PrimaryIdAttribute, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            switch (attribute.Value)
            {
                case null:
                {
                    // A lookup has no writable "attr" property in the Web API; clearing it means
                    // removing the reference (see ClearLookupAsync). Other columns take null as-is.
                    attributeTypes ??= await _client.GetAttributeTypesAsync(entity.LogicalName, cancellationToken);
                    if (attributeTypes.TryGetValue(attribute.Key, out var attributeType) && IsLookupType(attributeType))
                    {
                        lookupsToClear.Add(attribute.Key);
                    }
                    else
                    {
                        payload[attribute.Key] = null;
                    }

                    break;
                }

                case EntityCollection:
                    throw new NotSupportedException(
                        $"'{entity.LogicalName}.{attribute.Key}' holds an EntityCollection (an activity party list such as " +
                        "to, from, cc or requiredattendees). Writing activity parties is not supported by the Web API " +
                        "organization service yet.");

                case AliasedValue:
                    throw new InvalidOperationException(
                        $"'{entity.LogicalName}.{attribute.Key}' holds an AliasedValue, which is a query result. " +
                        "Remove it from the entity before Create or Update, as the Microsoft SDK requires.");

                case EntityReference reference:
                {
                    if (string.IsNullOrWhiteSpace(reference.LogicalName))
                    {
                        throw new InvalidOperationException(
                            $"The EntityReference in '{entity.LogicalName}.{attribute.Key}' has no LogicalName. " +
                            "Set it to the referenced entity's logical name (for example \"account\") before writing.");
                    }

                    var target = await _client.GetEntitySetInfoAsync(reference.LogicalName, cancellationToken);
                    var navigationProperty = await _client.GetNavigationPropertyNameAsync(
                        entity.LogicalName,
                        attribute.Key,
                        reference.LogicalName,
                        cancellationToken);
                    payload[$"{navigationProperty}@odata.bind"] = $"/{target.EntitySetName}({reference.Id:D})";
                    break;
                }

                case OptionSetValue optionSet:
                    payload[attribute.Key] = optionSet.Value;
                    break;
                case Money money:
                    payload[attribute.Key] = money.Value;
                    break;
                case DateTime dateValue:
                    payload[attribute.Key] = await FormatDateAsync(entity.LogicalName, attribute.Key, dateValue, cancellationToken);
                    break;
                default:
                    payload[attribute.Key] = attribute.Value;
                    break;
            }
        }

        return new WritePlan(payload, lookupsToClear);
    }

    /// <summary>
    /// Clears one lookup on an existing record with <c>DELETE {set}({id})/{nav}/$ref</c>, the
    /// documented way to remove a single-valued reference. The current value is read first: it
    /// tells which navigation property to use for polymorphic lookups (customer, owner,
    /// regarding), and an already-empty lookup needs no request.
    /// </summary>
    private async Task ClearLookupAsync(string entityName, Guid id, string attributeName, CancellationToken cancellationToken)
    {
        var info = await _client.GetEntitySetInfoAsync(entityName, cancellationToken);
        var recordPath = $"{_client.ApiPath}/{Uri.EscapeDataString(info.EntitySetName)}({id:D})";
        var valueProperty = $"_{attributeName}_value";
        string? target;
        using (var document = await _client.GetJsonAsync(
                   $"{recordPath}?$select={Uri.EscapeDataString(valueProperty)}", cancellationToken))
        {
            if (!document.RootElement.TryGetProperty(valueProperty, out var current)
                || current.ValueKind != JsonValueKind.String)
            {
                return;
            }

            target = document.RootElement.TryGetProperty(valueProperty + LookupLogicalNameSuffix, out var type)
                     && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            var targets = await _client.GetLookupTargetsAsync(entityName, attributeName, cancellationToken);
            target = targets.Count == 1
                ? targets[0]
                : throw new NotSupportedException(
                    $"Cannot clear '{entityName}.{attributeName}': CRM did not report which entity type it points to " +
                    "and the lookup can point to more than one type.");
        }

        var navigationProperty = await _client.GetNavigationPropertyNameAsync(entityName, attributeName, target, cancellationToken);
        await _client.DeletePathAsync($"{recordPath}/{Uri.EscapeDataString(navigationProperty)}/$ref", cancellationToken);
    }

    private async Task<object?> FormatDateAsync(
        string entityLogicalName,
        string attributeName,
        DateTime value,
        CancellationToken cancellationToken)
    {
        var edmType = await _client.GetPropertyEdmTypeAsync(entityLogicalName, attributeName, cancellationToken);
        if (edmType.Equals("Edm.Date", StringComparison.OrdinalIgnoreCase))
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        // Keep midnight times unchanged: treat Unspecified as UTC instead of shifting it
        // by the server's local time zone.
        var utc = value.Kind == DateTimeKind.Local
            ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return utc.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>A column renamed with &lt;attribute alias="..."&gt;, possibly an aggregate.</summary>
    internal sealed record AliasedColumn(
        string EntityLogicalName,
        string AttributeLogicalName,
        string? Aggregate,
        bool DateGrouping);

    /// <summary>The aliases a FetchXML query declares: link-entity aliases and aliased columns.</summary>
    internal sealed class FetchAliases
    {
        public static FetchAliases Empty { get; } = new();

        /// <summary>Link-entity alias → linked entity logical name.</summary>
        public Dictionary<string, string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Column alias → the entity and attribute it reads.</summary>
        public Dictionary<string, AliasedColumn> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static FetchAliases Read(string fetchXml)
        {
            var aliases = new FetchAliases();
            try
            {
                var root = XDocument.Parse(fetchXml).Root;
                if (root is null)
                {
                    return aliases;
                }

                foreach (var link in root.Descendants("link-entity"))
                {
                    var alias = (string?)link.Attribute("alias");
                    var name = (string?)link.Attribute("name");
                    if (!string.IsNullOrWhiteSpace(alias) && !string.IsNullOrWhiteSpace(name))
                    {
                        aliases.Links[alias] = name;
                    }
                }

                foreach (var attribute in root.Descendants("attribute"))
                {
                    var alias = (string?)attribute.Attribute("alias");
                    var name = (string?)attribute.Attribute("name");
                    var owner = (string?)attribute.Parent?.Attribute("name");
                    if (!string.IsNullOrWhiteSpace(alias) && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(owner))
                    {
                        aliases.Columns[alias] = new AliasedColumn(
                            owner,
                            name,
                            (string?)attribute.Attribute("aggregate"),
                            attribute.Attribute("dategrouping") is not null);
                    }
                }
            }
            catch (System.Xml.XmlException)
            {
                // Malformed fetch XML is reported by the CRM call itself.
            }

            return aliases;
        }
    }

    private static string GetFetchRootEntity(string fetchXml)
    {
        try
        {
            var name = (string?)XDocument.Parse(fetchXml).Root?.Element("entity")?.Attribute("name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }
        catch (System.Xml.XmlException)
        {
            // Fall through to the descriptive error below.
        }

        throw new InvalidOperationException("FetchXML does not contain a root <entity name=\"...\"> element.");
    }

    /// <summary>
    /// ExecuteMultiple. Runs of Create / Update / Delete requests go to CRM as one $batch POST
    /// (up to 1,000 per batch), each as its own non-transactional part, like the SDK. Any other
    /// request, an Update that clears a lookup (that needs extra calls), or a request whose
    /// payload cannot be built, runs on its own in order. Results keep the SDK's shape:
    /// <see cref="ExecuteMultipleSettings.ReturnResponses"/> decides whether successes are
    /// listed, faults are always listed, and without
    /// <see cref="ExecuteMultipleSettings.ContinueOnError"/> nothing runs after the first fault.
    /// </summary>
    private async Task<ExecuteMultipleResponse> ExecuteMultipleAsync(
        ExecuteMultipleRequest request,
        CancellationToken cancellationToken)
    {
        var settings = request.Settings ?? new ExecuteMultipleSettings();
        var response = new ExecuteMultipleResponse();
        var index = 0;
        while (index < request.Requests.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var run = new List<(int Index, OrganizationRequest Request, CrmBatchOperation Operation)>();
            while (index < request.Requests.Count && run.Count < CrmWebApiClient.MaxBatchRequests)
            {
                var item = NormalizeRequest(request.Requests[index]);
                CrmBatchOperation? operation;
                try
                {
                    operation = await TryBuildBatchOperationAsync(item, cancellationToken);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    // Run it on its own below: that records the same error as this request's fault.
                    operation = null;
                }

                if (operation is null)
                {
                    break;
                }

                run.Add((index, item, operation));
                index++;
            }

            if (run.Count > 0)
            {
                var results = await _client.ExecuteBatchAsync(
                    run.Select(entry => entry.Operation).ToList(),
                    settings.ContinueOnError,
                    cancellationToken);
                for (var position = 0; position < run.Count; position++)
                {
                    var (requestIndex, item, _) = run[position];
                    Exception? fault = null;
                    OrganizationResponse? itemResponse = null;
                    if (position >= results.Count)
                    {
                        fault = new InvalidOperationException(
                            "CRM returned no response for this request in the $batch, so it was not run.");
                    }
                    else if (!results[position].IsSuccess)
                    {
                        fault = results[position].ToException();
                    }
                    else
                    {
                        (itemResponse, fault) = BuildBatchItemResponse(item, results[position]);
                    }

                    if (fault is not null)
                    {
                        response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = requestIndex, Fault = fault });
                        if (!settings.ContinueOnError)
                        {
                            return response;
                        }
                    }
                    else if (settings.ReturnResponses)
                    {
                        response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = requestIndex, Response = itemResponse });
                    }
                }

                continue;
            }

            // A request that cannot go in a $batch: run it on its own.
            try
            {
                var itemResponse = await ExecuteAsync(request.Requests[index], cancellationToken);
                if (settings.ReturnResponses)
                {
                    response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = index, Response = itemResponse });
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // The SDK never throws for a per-request fault: it records it and either
                // stops (ContinueOnError = false) or keeps going (ContinueOnError = true).
                // The caller cancelling is not a per-request fault, so it propagates.
                response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = index, Fault = ex });
                if (!settings.ContinueOnError)
                {
                    return response;
                }
            }

            index++;
        }

        return response;
    }

    /// <summary>
    /// The $batch part for a Create / Update / Delete, or null when the request must run on its
    /// own (other messages, or an Update that clears a lookup, which needs extra DELETE calls).
    /// </summary>
    private async Task<CrmBatchOperation?> TryBuildBatchOperationAsync(
        OrganizationRequest request,
        CancellationToken cancellationToken)
    {
        switch (request)
        {
            case CreateRequest create when create.Target is not null:
            {
                ArgumentException.ThrowIfNullOrEmpty(create.Target.LogicalName, "CreateRequest.Target.LogicalName");
                var info = await _client.GetEntitySetInfoAsync(create.Target.LogicalName, cancellationToken);
                var plan = await BuildWritePlanAsync(create.Target, cancellationToken);
                return new CrmBatchOperation(
                    HttpMethod.Post,
                    $"{_client.ApiPath}/{Uri.EscapeDataString(info.EntitySetName)}",
                    plan.Payload);
            }

            case UpdateRequest update when update.Target is not null:
            {
                ArgumentException.ThrowIfNullOrEmpty(update.Target.LogicalName, "UpdateRequest.Target.LogicalName");
                var plan = await BuildWritePlanAsync(update.Target, cancellationToken);
                if (plan.LookupsToClear.Count > 0)
                {
                    return null;
                }

                var info = await _client.GetEntitySetInfoAsync(update.Target.LogicalName, cancellationToken);
                return new CrmBatchOperation(
                    HttpMethod.Patch,
                    $"{_client.ApiPath}/{Uri.EscapeDataString(info.EntitySetName)}({update.Target.Id:D})",
                    plan.Payload,
                    new Dictionary<string, string> { ["If-Match"] = "*" });
            }

            case DeleteRequest delete when delete.Target is not null:
            {
                ArgumentException.ThrowIfNullOrEmpty(delete.Target.LogicalName, "DeleteRequest.Target.LogicalName");
                var info = await _client.GetEntitySetInfoAsync(delete.Target.LogicalName, cancellationToken);
                return new CrmBatchOperation(
                    HttpMethod.Delete,
                    $"{_client.ApiPath}/{Uri.EscapeDataString(info.EntitySetName)}({delete.Target.Id:D})");
            }

            default:
                return null;
        }
    }

    /// <summary>The SDK response for a successful $batch part, or the reason it cannot be built.</summary>
    private static (OrganizationResponse? Response, Exception? Fault) BuildBatchItemResponse(
        OrganizationRequest request,
        CrmBatchResult result)
    {
        if (request is not CreateRequest)
        {
            return (new OrganizationResponse(), null);
        }

        if (!CrmWebApiClient.TryGetCreatedId(result, out var id))
        {
            return (null, new InvalidOperationException(
                "CRM created the record in a $batch but did not return its id (no OData-EntityId or Location header)."));
        }

        var response = new CreateResponse();
        response.Results["id"] = id;
        return (response, null);
    }

    private async Task ChangeTeamMembersAsync(
        string actionName,
        Guid teamId,
        Guid[] memberIds,
        CancellationToken cancellationToken)
    {
        var teamInfo = await _client.GetEntitySetInfoAsync("team", cancellationToken);
        var members = memberIds.Select(memberId => new Dictionary<string, object?>
        {
            ["@odata.type"] = "Microsoft.Dynamics.CRM.systemuser",
            ["systemuserid"] = memberId.ToString("D")
        }).ToArray();
        await _client.PostAsync(
            $"{_client.ApiPath}/{Uri.EscapeDataString(teamInfo.EntitySetName)}({teamId:D})/" +
            $"Microsoft.Dynamics.CRM.{actionName}",
            new Dictionary<string, object?> { ["Members"] = members },
            cancellationToken);
    }

}
