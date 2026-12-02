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
        var payload = await BuildPayloadAsync(entity, cancellationToken);
        return await _client.CreateAsync(entity.LogicalName, payload, cancellationToken);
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
        var payload = await BuildPayloadAsync(entity, cancellationToken);
        await _client.UpdateAsync(entity.LogicalName, entity.Id, payload, cancellationToken);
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
        var records = await _client.RetrieveMultipleAsync(entityName, fetchXml, cancellationToken);
        var linkAliases = GetLinkAliases(fetchXml);
        var entities = new List<Entity>(records.Count);
        foreach (var record in records)
        {
            entities.Add(await ToEntityAsync(entityName, info, record, cancellationToken, linkAliases));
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

        if (query is QueryExpression { PageInfo: { } paging })
        {
            var pageSize = paging.Count > 0 ? paging.Count : entities.Count;
            if (pageSize > 0)
            {
                entities = entities
                    .Skip((Math.Max(paging.PageNumber, 1) - 1) * pageSize)
                    .Take(pageSize)
                    .ToList();
            }
        }

        return new EntityCollection
        {
            Entities = entities,
            MoreRecords = false,
            TotalRecordCount = entities.Count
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
                await _client.PostAsync(
                    $"{_client.ApiPath}/{Uri.EscapeDataString(workflowInfo.EntitySetName)}({workflow.WorkflowId:D})/" +
                    "Microsoft.Dynamics.CRM.ExecuteWorkflow",
                    new Dictionary<string, object?> { ["EntityId"] = workflow.EntityId.ToString("D") },
                    cancellationToken);
                return new ExecuteWorkflowResponse();
            }

            case CalculateRollupFieldRequest rollup:
            {
                var targetInfo = await _client.GetEntitySetInfoAsync(rollup.Target.LogicalName, cancellationToken);
                var targetUrl = $"{_client.OrganizationUri}{_client.ApiPath}/" +
                                $"{Uri.EscapeDataString(targetInfo.EntitySetName)}({rollup.Target.Id:D})";
                var path = $"{_client.ApiPath}/CalculateRollupField(Target=@target,FieldName=@field)" +
                           $"?@target={Uri.EscapeDataString("{'@odata.id':'" + targetUrl + "'}")}" +
                           $"&@field={Uri.EscapeDataString("'" + rollup.FieldName + "'")}";
                var result = await _client.PostJsonAsync(path, new Dictionary<string, object?>(), cancellationToken);
                var response = new CalculateRollupFieldResponse();
                response.Results["CalculateRollupField"] = ReadRollupValue(result);
                return response;
            }

            case SetStateRequest setState:
            {
                var attributes = new Dictionary<string, object?>();
                if (setState.State is not null)
                {
                    attributes["statecode"] = setState.State.Value;
                }

                if (setState.Status is not null)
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

            case SetBusinessSystemUserRequest setBusiness:
            {
                await _client.PostAsync(
                    $"{_client.ApiPath}/SetBusinessSystemUser",
                    new Dictionary<string, object?>
                    {
                        ["BusinessId"] = setBusiness.BusinessId.ToString("D"),
                        ["UserId"] = setBusiness.UserId.ToString("D"),
                        ["ReassignPrincipal"] = new Dictionary<string, object?>
                        {
                            ["@odata.type"] = $"Microsoft.Dynamics.CRM.{setBusiness.ReassignPrincipal.LogicalName}",
                            [$"{setBusiness.ReassignPrincipal.LogicalName}id"] = setBusiness.ReassignPrincipal.Id.ToString("D")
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

        if (!columnSet.AllColumns && !hasLinkEntities)
        {
            // Drop the filter/order columns the caller did not ask for, so Attributes matches
            // the requested ColumnSet like the legacy SDK. Link aliases are left untouched.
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

    private async Task<Entity> ToEntityAsync(
        string entityLogicalName,
        CrmEntitySetInfo info,
        JsonElement record,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? linkAliases = null)
    {
        var attributeTypes = await _client.GetAttributeTypesAsync(entityLogicalName, cancellationToken);
        var entity = new Entity(entityLogicalName);
        if (record.TryGetProperty(info.PrimaryIdAttribute, out var idElement)
            && Guid.TryParse(idElement.GetString(), out var id))
        {
            entity.Id = id;
        }

        var formattedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in record.EnumerateObject())
        {
            const string formattedSuffix = "@OData.Community.Display.V1.FormattedValue";
            if (property.Name.EndsWith(formattedSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var attributeName = NormalizeAttributeName(
                    property.Name[..^formattedSuffix.Length]);
                formattedValues[attributeName] = property.Value.GetString() ?? "";
            }
        }

        foreach (var property in record.EnumerateObject())
        {
            var name = property.Name;
            if (name.StartsWith('@') || name.Contains('@'))
            {
                continue;
            }

            var separator = name.IndexOf('.');
            if (separator > 0)
            {
                var alias = name[..separator];
                var linkedName = name[(separator + 1)..];
                IReadOnlyDictionary<string, string>? linkedTypes = null;
                if (linkAliases is not null && linkAliases.TryGetValue(alias, out var linkedEntityName))
                {
                    linkedTypes = await _client.GetAttributeTypesAsync(linkedEntityName, cancellationToken);
                }

                if (linkedName.StartsWith('_') && linkedName.EndsWith("_value", StringComparison.OrdinalIgnoreCase))
                {
                    var linkedAttribute = linkedName[1..^"_value".Length];
                    if (Guid.TryParse(property.Value.GetString(), out var linkedId))
                    {
                        var lookupLogicalName = record.TryGetProperty(
                                $"{alias}.{linkedAttribute}@Microsoft.Dynamics.CRM.lookuplogicalname", out var linkedLookupType)
                            && linkedLookupType.ValueKind == JsonValueKind.String
                                ? linkedLookupType.GetString() ?? string.Empty
                                : string.Empty;
                        var reference = new EntityReference(lookupLogicalName, linkedId);
                        if (formattedValues.TryGetValue($"{alias}.{linkedAttribute}", out var linkedDisplayName))
                        {
                            reference.Name = linkedDisplayName;
                        }

                        entity.Attributes[name] = new AliasedValue(alias, linkedAttribute, reference);
                    }

                    continue;
                }

                string? linkedAttributeType = null;
                if (linkedTypes is not null && linkedTypes.TryGetValue(linkedName, out var resolvedLinkedType))
                {
                    linkedAttributeType = resolvedLinkedType;
                }

                entity.Attributes[name] = new AliasedValue(
                    alias,
                    linkedName,
                    ConvertValue(property.Value, linkedAttributeType));
                continue;
            }

            if (name.StartsWith('_') && name.EndsWith("_value", StringComparison.OrdinalIgnoreCase))
            {
                var attributeName = name[1..^"_value".Length];
                if (Guid.TryParse(property.Value.GetString(), out var referenceId))
                {
                    var lookupLogicalName = record.TryGetProperty(
                            $"{name}@Microsoft.Dynamics.CRM.lookuplogicalname", out var lookupType)
                        && lookupType.ValueKind == JsonValueKind.String
                            ? lookupType.GetString() ?? string.Empty
                            : string.Empty;
                    var reference = new EntityReference(lookupLogicalName, referenceId);
                    if (formattedValues.TryGetValue(attributeName, out var displayName))
                    {
                        reference.Name = displayName;
                    }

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

    private static string NormalizeAttributeName(string name)
    {
        var separator = name.IndexOf('.');
        if (separator > 0)
        {
            return name[..(separator + 1)] + NormalizeAttributeName(name[(separator + 1)..]);
        }

        return name.StartsWith('_') && name.EndsWith("_value", StringComparison.OrdinalIgnoreCase)
            ? name[1..^"_value".Length]
            : name;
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
                return attributeType switch
                {
                    "Money" => new Money(value.GetDecimal()),
                    "Decimal" => value.GetDecimal(),
                    "Double" => value.GetDouble(),
                    "BigInt" => value.GetInt64(),
                    "Integer" => value.GetInt32(),
                    "Picklist" or "State" or "Status" or "MultiSelectPicklist" => new OptionSetValue(value.GetInt32()),
                    _ => value.TryGetInt32(out var intValue) ? intValue
                        : value.TryGetInt64(out var longValue) ? longValue
                        : value.TryGetDecimal(out var decimalValue) ? decimalValue
                        : value.GetDouble()
                };
            default:
                return value.GetRawText();
        }
    }

    /// <summary>
    /// Entity attributes → Web API JSON body. EntityReference becomes an
    /// <c>navigation@odata.bind</c>, OptionSetValue an int, Money a decimal, and DateTime is
    /// formatted for the attribute's EDM type (Edm.Date or Edm.DateTimeOffset).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, object?>> BuildPayloadAsync(Entity entity, CancellationToken cancellationToken)
    {
        var info = await _client.GetEntitySetInfoAsync(entity.LogicalName, cancellationToken);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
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
                case EntityReference reference:
                {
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

        return payload;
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

    private static IReadOnlyDictionary<string, string> GetLinkAliases(string fetchXml)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
                    aliases[alias] = name;
                }
            }
        }
        catch (System.Xml.XmlException)
        {
            // Malformed fetch XML is reported by the CRM call itself.
        }

        return aliases;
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

    private async Task<ExecuteMultipleResponse> ExecuteMultipleAsync(
        ExecuteMultipleRequest request,
        CancellationToken cancellationToken)
    {
        var response = new ExecuteMultipleResponse();
        for (var index = 0; index < request.Requests.Count; index++)
        {
            try
            {
                var itemResponse = await ExecuteAsync(request.Requests[index], cancellationToken);
                if (request.Settings.ReturnResponses)
                {
                    response.Responses.Add(new ExecuteMultipleResponseItem
                    {
                        RequestIndex = index,
                        Response = itemResponse
                    });
                }
            }
            catch (Exception ex)
            {
                // The SDK never throws for a per-request fault: it records it and either
                // stops (ContinueOnError = false) or keeps going (ContinueOnError = true).
                response.Responses.Add(new ExecuteMultipleResponseItem
                {
                    RequestIndex = index,
                    Fault = ex
                });
                if (!request.Settings.ContinueOnError)
                {
                    break;
                }
            }
        }

        return response;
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

    private static decimal ReadRollupValue(JsonElement? result)
    {
        if (result is not { } element)
        {
            return 0m;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.GetDecimal();
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "value", "CalculateRollupField" })
            {
                if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number)
                {
                    return property.GetDecimal();
                }
            }
        }

        return 0m;
    }

}
