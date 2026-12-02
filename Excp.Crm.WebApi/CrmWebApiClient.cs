using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Excp.Crm.WebApi;

/// <summary>
/// Low-level CRM Web API transport: authentication, metadata lookups (cached per org URL),
/// FetchXML reads (with the $batch fallback some on-premises gateways need), and writes.
/// One instance per app (singleton): it is thread-safe and owns one HttpClient.
/// </summary>
public sealed class CrmWebApiClient : IDisposable
{
    private static readonly ConcurrentDictionary<string, CrmEntitySetInfo> EntitySetCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> NavigationPropertyCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> PropertyTypeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> AttributeTypeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<CrmOptionSetOption>> OptionSetCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, XDocument> MetadataDocumentCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MetadataDocumentLocks = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool AnnotationsUnsupported;
    private static volatile bool FetchXmlViaBatch;

    private readonly HttpClient _http;
    private readonly Uri _organizationUri;

    /// <summary>Web API version segment, e.g. "v9.0" or "v8.2". Set per app from Crm:ApiVersion.</summary>
    private string ApiVersion => Version.Segment;

    /// <summary>The configured CRM Web API version.</summary>
    public CrmApiVersion Version { get; }

    /// <summary>Relative Web API root for this org, e.g. "api/data/v9.0".</summary>
    public string ApiPath => $"api/data/{ApiVersion}";

    public bool UsesWindowsAuthentication { get; }

    /// <summary>True when FetchXML reads are being tunnelled through $batch because direct fetchXml URLs return an empty response.</summary>
    public bool FetchXmlUsesBatch => FetchXmlViaBatch;

    /// <summary>Absolute organization URL, e.g. "https://host/Org/", used to build OData reference URLs.</summary>
    public Uri OrganizationUri => _organizationUri;

    /// <summary>Kept for existing callers: Web API v9.0, Windows default credentials or none.</summary>
    public CrmWebApiClient(string? crmUrl, bool useWindowsAuthentication)
        : this(new CrmConnectionOptions { Url = crmUrl, UseWindowsAuthentication = useWindowsAuthentication })
    {
    }

    public CrmWebApiClient(CrmConnectionOptions options)
        : this(options, handler: null)
    {
    }

    /// <summary>
    /// <paramref name="handler"/> is for tests only (a fake HTTP handler). Production code passes
    /// null and gets a Windows-authentication handler built from <paramref name="options"/>.
    /// </summary>
    public CrmWebApiClient(CrmConnectionOptions options, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        var crmUrl = options.Url?.TrimEnd('/');
        if (!Uri.TryCreate(crmUrl, UriKind.Absolute, out var crmUri))
        {
            throw new InvalidOperationException("Crm:Url is missing or is not a valid absolute URL.");
        }

        _organizationUri = new Uri(crmUri.AbsoluteUri.TrimEnd('/') + "/");
        Version = CrmApiVersion.Parse(options.ApiVersion);
        var serviceAccount = options.GetServiceAccountCredential();
        UsesWindowsAuthentication = options.UseWindowsAuthentication || serviceAccount is not null;
        handler ??= new HttpClientHandler
        {
            // A configured service account wins; otherwise the app-pool identity is used.
            UseDefaultCredentials = serviceAccount is null && options.UseWindowsAuthentication,
            PreAuthenticate = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            Credentials = serviceAccount
                          ?? (options.UseWindowsAuthentication ? CredentialCache.DefaultCredentials : null)
        };

        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(Math.Max(options.TimeoutSeconds, 1)) };
        // Only universally supported headers go here. On-premises CRM v9 rejects write
        // requests that carry OData read preferences such as odata.include-annotations,
        // so "Prefer" headers are added per request and only for reads.
        _http.DefaultRequestHeaders.TryAddWithoutValidation("OData-Version", "4.0");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("OData-MaxVersion", "4.0");
    }

    public async Task<CrmEntitySetInfo> GetEntitySetInfoAsync(string logicalName, CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|{logicalName}";
        if (EntitySetCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        // Prefer the JSON EntityDefinitions endpoint: it is small, fast and does not depend
        // on the huge $metadata document, which some on-premises deployments serve empty.
        var jsonInfo = await TryGetEntitySetInfoFromJsonAsync(logicalName, cancellationToken);
        if (jsonInfo is not null)
        {
            return EntitySetCache.GetOrAdd(cacheKey, jsonInfo);
        }

        var document = await GetMetadataDocumentAsync(cancellationToken);
        var entityType = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "EntityType" &&
            string.Equals((string?)element.Attribute("Name"), logicalName, StringComparison.OrdinalIgnoreCase));
        var entitySet = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "EntitySet" &&
            ((string?)element.Attribute("EntityType"))?.EndsWith("." + logicalName, StringComparison.OrdinalIgnoreCase) == true);
        var primaryId = entityType?.Elements().FirstOrDefault(element => element.Name.LocalName == "Key")?
            .Elements().FirstOrDefault(element => element.Name.LocalName == "PropertyRef")?
            .Attribute("Name")?.Value;
        var setName = (string?)entitySet?.Attribute("Name");

        if (string.IsNullOrWhiteSpace(setName) || string.IsNullOrWhiteSpace(primaryId))
        {
            throw new InvalidOperationException($"CRM metadata does not contain entity '{logicalName}' or its primary key.");
        }

        return EntitySetCache.GetOrAdd(cacheKey, new CrmEntitySetInfo(setName, primaryId));
    }

    public async Task<string> GetNavigationPropertyNameAsync(
        string sourceEntityLogicalName,
        string lookupAttributeLogicalName,
        string targetEntityLogicalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|{sourceEntityLogicalName}|{lookupAttributeLogicalName}|{targetEntityLogicalName}";
        if (NavigationPropertyCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var jsonPropertyName = await TryGetNavigationPropertyFromJsonAsync(
            sourceEntityLogicalName,
            lookupAttributeLogicalName,
            targetEntityLogicalName,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(jsonPropertyName))
        {
            return NavigationPropertyCache.GetOrAdd(cacheKey, jsonPropertyName);
        }

        try
        {
            var document = await GetMetadataDocumentAsync(cancellationToken);
            var entityType = document.Descendants().FirstOrDefault(element =>
                element.Name.LocalName == "EntityType" &&
                string.Equals((string?)element.Attribute("Name"), sourceEntityLogicalName, StringComparison.OrdinalIgnoreCase));
            var lookupProperty = lookupAttributeLogicalName.StartsWith('_')
                ? lookupAttributeLogicalName
                : $"_{lookupAttributeLogicalName}_value";
            var navigationProperty = entityType?.Elements().FirstOrDefault(element =>
            {
                if (element.Name.LocalName != "NavigationProperty")
                {
                    return false;
                }

                var targetType = (string?)element.Attribute("Type");
                var targetMatches = targetType?.EndsWith("." + targetEntityLogicalName, StringComparison.OrdinalIgnoreCase) == true
                    || string.Equals(targetType, targetEntityLogicalName, StringComparison.OrdinalIgnoreCase);
                var constraintMatches = element.Elements().Where(child => child.Name.LocalName == "ReferentialConstraint")
                    .Any(child => string.Equals((string?)child.Attribute("Property"), lookupProperty, StringComparison.OrdinalIgnoreCase)
                        || string.Equals((string?)child.Attribute("Property"), lookupAttributeLogicalName, StringComparison.OrdinalIgnoreCase));
                return targetMatches && constraintMatches;
            });
            var propertyName = (string?)navigationProperty?.Attribute("Name");
            if (!string.IsNullOrWhiteSpace(propertyName))
            {
                return NavigationPropertyCache.GetOrAdd(cacheKey, propertyName);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Xml.XmlException)
        {
            // Fall through to the conventional lookup navigation property name below.
        }

        // Lookup navigation properties virtually always use the lookup attribute's logical name,
        // so this keeps writes working even when both metadata endpoints are unavailable.
        var conventionalName = lookupAttributeLogicalName.StartsWith('_')
            && lookupAttributeLogicalName.EndsWith("_value", StringComparison.OrdinalIgnoreCase)
                ? lookupAttributeLogicalName[1..^"_value".Length]
                : lookupAttributeLogicalName;
        return NavigationPropertyCache.GetOrAdd(cacheKey, conventionalName);
    }

    /// <summary>Returns the OData EDM type of one entity property from CRM metadata, e.g. "Edm.Date" or "Edm.DateTimeOffset".</summary>
    public async Task<string> GetPropertyEdmTypeAsync(
        string entityLogicalName,
        string propertyName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|{entityLogicalName}|{propertyName}";
        if (PropertyTypeCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var jsonEdmType = await TryGetEdmTypeFromJsonAsync(entityLogicalName, propertyName, cancellationToken);
        if (!string.IsNullOrWhiteSpace(jsonEdmType))
        {
            return PropertyTypeCache.GetOrAdd(cacheKey, jsonEdmType);
        }

        var document = await GetMetadataDocumentAsync(cancellationToken);
        var entityType = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "EntityType" &&
            string.Equals((string?)element.Attribute("Name"), entityLogicalName, StringComparison.OrdinalIgnoreCase));
        var property = entityType?.Elements().FirstOrDefault(element =>
            element.Name.LocalName == "Property" &&
            string.Equals((string?)element.Attribute("Name"), propertyName, StringComparison.OrdinalIgnoreCase));
        var edmType = (string?)property?.Attribute("Type") ?? string.Empty;

        return PropertyTypeCache.GetOrAdd(cacheKey, edmType);
    }

    /// <summary>
    /// Returns the CRM attribute type of every attribute of one entity (e.g. "Money", "Picklist",
    /// "Lookup", "DateTime"). The legacy SDK returned strongly typed values, so the legacy gateway
    /// needs the attribute type to rebuild Money/OptionSetValue/EntityReference values.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetAttributeTypesAsync(
        string entityLogicalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|attributes|{entityLogicalName}";
        if (AttributeTypeCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var document = await GetJsonAsync(
            $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
            "/Attributes?$select=LogicalName,AttributeType",
            cancellationToken);
        if (document.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                var name = item.TryGetProperty("LogicalName", out var nameProperty) ? nameProperty.GetString() : null;
                var type = item.TryGetProperty("AttributeType", out var typeProperty) ? typeProperty.GetString() : null;
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(type))
                {
                    types[name] = type;
                }
            }
        }

        return AttributeTypeCache.GetOrAdd(cacheKey, types);
    }

    /// <summary>
    /// Returns the options of a picklist/state/status attribute with every localized label,
    /// replacing the legacy StringMap SQL query (GlobalCode.GetOptionSetLookup / GetOptionSetDisplay).
    /// </summary>
    public async Task<IReadOnlyList<CrmOptionSetOption>> GetOptionSetOptionsAsync(
        string entityLogicalName,
        string attributeLogicalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|optionset|{entityLogicalName}|{attributeLogicalName}";
        if (OptionSetCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var types = await GetAttributeTypesAsync(entityLogicalName, cancellationToken);
        var attributeType = types.TryGetValue(attributeLogicalName, out var knownType) ? knownType : "Picklist";
        var metadataType = attributeType switch
        {
            "State" => "Microsoft.Dynamics.CRM.StateAttributeMetadata",
            "Status" => "Microsoft.Dynamics.CRM.StatusAttributeMetadata",
            "MultiSelectPicklist" => "Microsoft.Dynamics.CRM.MultiSelectPicklistAttributeMetadata",
            _ => "Microsoft.Dynamics.CRM.PicklistAttributeMetadata"
        };

        var path = $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
                   $"/Attributes(LogicalName='{Uri.EscapeDataString(attributeLogicalName)}')/{metadataType}" +
                   "?$select=LogicalName&$expand=OptionSet($select=Options)";
        using var document = await GetJsonAsync(path, cancellationToken);

        var options = new List<CrmOptionSetOption>();
        if (document.RootElement.TryGetProperty("OptionSet", out var optionSet)
            && optionSet.ValueKind == JsonValueKind.Object
            && optionSet.TryGetProperty("Options", out var optionValues)
            && optionValues.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in optionValues.EnumerateArray())
            {
                var value = option.TryGetProperty("Value", out var valueProperty) && valueProperty.TryGetInt32(out var parsed)
                    ? parsed
                    : 0;
                var labels = new Dictionary<int, string>();
                if (option.TryGetProperty("Label", out var label) && label.ValueKind == JsonValueKind.Object)
                {
                    if (label.TryGetProperty("LocalizedLabels", out var localizedLabels)
                        && localizedLabels.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var localizedLabel in localizedLabels.EnumerateArray())
                        {
                            var languageCode = localizedLabel.TryGetProperty("LanguageCode", out var language)
                                               && language.TryGetInt32(out var languageId)
                                ? languageId
                                : 0;
                            var text = localizedLabel.TryGetProperty("Label", out var labelText)
                                ? labelText.GetString() ?? string.Empty
                                : string.Empty;
                            labels[languageCode] = text;
                        }
                    }

                    if (label.TryGetProperty("UserLocalizedLabel", out var userLabel)
                        && userLabel.ValueKind == JsonValueKind.Object)
                    {
                        var text = userLabel.TryGetProperty("Label", out var userLabelText)
                            ? userLabelText.GetString() ?? string.Empty
                            : string.Empty;
                        if (!string.IsNullOrEmpty(text))
                        {
                            // -1 marks the caller's own language, used when the requested langId is absent.
                            labels[-1] = text;
                        }
                    }
                }

                options.Add(new CrmOptionSetOption(value, labels));
            }
        }

        return OptionSetCache.GetOrAdd(cacheKey, options);
    }

    /// <summary>
    /// Raw attribute metadata for RetrieveAttributeRequest. The typed cast is
    /// chosen from the attribute's AttributeType so picklist/state/status option sets expand.
    /// </summary>
    public async Task<JsonElement> GetAttributeMetadataAsync(
        string entityLogicalName,
        string attributeLogicalName,
        CancellationToken cancellationToken)
    {
        var types = await GetAttributeTypesAsync(entityLogicalName, cancellationToken);
        var attributeType = types.TryGetValue(attributeLogicalName, out var knownType) ? knownType : "String";
        var metadataType = attributeType switch
        {
            "Picklist" => "Microsoft.Dynamics.CRM.PicklistAttributeMetadata",
            "MultiSelectPicklist" => "Microsoft.Dynamics.CRM.MultiSelectPicklistAttributeMetadata",
            "State" => "Microsoft.Dynamics.CRM.StateAttributeMetadata",
            "Status" => "Microsoft.Dynamics.CRM.StatusAttributeMetadata",
            _ => null
        };

        var path = $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
                   $"/Attributes(LogicalName='{Uri.EscapeDataString(attributeLogicalName)}')";
        path += metadataType is null
            // Base AttributeMetadata has DisplayName/Description; OptionSet only exists on
            // the enum-derived types, so the cast (and expand) is used only for those.
            ? "?$select=LogicalName,AttributeType,DisplayName,Description"
            : $"/{metadataType}?$select=LogicalName,AttributeType,DisplayName,Description&$expand=OptionSet($select=Options)";

        using var document = await GetJsonAsync(path, cancellationToken);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Finds the collection-valued navigation property CRM uses for a relationship schema name
    /// (e.g. "new_hr_searchlabor_new_candidate"), for Associate/Disassociate calls.
    /// </summary>
    public async Task<string> GetCollectionNavigationPropertyAsync(
        string sourceEntityLogicalName,
        string relationshipSchemaName,
        string targetEntityLogicalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|rel|{sourceEntityLogicalName}|{relationshipSchemaName}|{targetEntityLogicalName}";
        if (NavigationPropertyCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var jsonPropertyName = await TryGetCollectionNavigationPropertyFromJsonAsync(
            sourceEntityLogicalName,
            relationshipSchemaName,
            targetEntityLogicalName,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(jsonPropertyName))
        {
            return NavigationPropertyCache.GetOrAdd(cacheKey, jsonPropertyName);
        }

        var document = await GetMetadataDocumentAsync(cancellationToken);
        var entityType = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "EntityType" &&
            string.Equals((string?)element.Attribute("Name"), sourceEntityLogicalName, StringComparison.OrdinalIgnoreCase));
        var navigationProperty = entityType?.Elements().FirstOrDefault(element =>
        {
            if (element.Name.LocalName != "NavigationProperty"
                || !string.Equals((string?)element.Attribute("Collection"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var targetType = (string?)element.Attribute("Type");
            var targetMatches = targetType?.EndsWith("." + targetEntityLogicalName, StringComparison.OrdinalIgnoreCase) == true
                || string.Equals(targetType, targetEntityLogicalName, StringComparison.OrdinalIgnoreCase);
            if (!targetMatches)
            {
                return false;
            }

            var relationship = (string?)element.Attribute("Relationship");
            return relationship?.EndsWith("." + relationshipSchemaName, StringComparison.OrdinalIgnoreCase) == true
                || string.Equals((string?)element.Attribute("Name"), relationshipSchemaName, StringComparison.OrdinalIgnoreCase);
        });
        var propertyName = (string?)navigationProperty?.Attribute("Name");
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            throw new InvalidOperationException(
                $"CRM metadata has no collection navigation property for relationship '{relationshipSchemaName}' " +
                $"from '{sourceEntityLogicalName}' to '{targetEntityLogicalName}'.");
        }

        return NavigationPropertyCache.GetOrAdd(cacheKey, propertyName);
    }

    private async Task<CrmEntitySetInfo?> TryGetEntitySetInfoFromJsonAsync(
        string logicalName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(
                $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(logicalName)}')" +
                "?$select=LogicalName,EntitySetName,PrimaryIdAttribute",
                cancellationToken);
            var root = document.RootElement;
            var setName = root.TryGetProperty("EntitySetName", out var setProperty) ? setProperty.GetString() : null;
            var primaryId = root.TryGetProperty("PrimaryIdAttribute", out var idProperty) ? idProperty.GetString() : null;
            return string.IsNullOrWhiteSpace(setName) || string.IsNullOrWhiteSpace(primaryId)
                ? null
                : new CrmEntitySetInfo(setName, primaryId);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // The JSON metadata endpoint is unavailable for this entity/org; use $metadata instead.
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> TryGetNavigationPropertyFromJsonAsync(
        string sourceEntityLogicalName,
        string lookupAttributeLogicalName,
        string targetEntityLogicalName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(
                $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(sourceEntityLogicalName)}')" +
                "/ManyToOneRelationships?$select=SchemaName,ReferencingAttribute,ReferencedEntity,ReferencingEntityNavigationPropertyName",
                cancellationToken);
            if (!document.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? fallback = null;
            var attributeLogicalName = lookupAttributeLogicalName.StartsWith('_')
                && lookupAttributeLogicalName.EndsWith("_value", StringComparison.OrdinalIgnoreCase)
                    ? lookupAttributeLogicalName[1..^"_value".Length]
                    : lookupAttributeLogicalName;
            foreach (var relationship in values.EnumerateArray())
            {
                var attribute = relationship.TryGetProperty("ReferencingAttribute", out var attributeProperty)
                    ? attributeProperty.GetString()
                    : null;
                if (!string.Equals(attribute, attributeLogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var navigationProperty = relationship.TryGetProperty("ReferencingEntityNavigationPropertyName", out var navigationPropertyElement)
                    ? navigationPropertyElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(navigationProperty))
                {
                    continue;
                }

                var referencedEntity = relationship.TryGetProperty("ReferencedEntity", out var entityProperty)
                    ? entityProperty.GetString()
                    : null;
                if (string.Equals(referencedEntity, targetEntityLogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    return navigationProperty;
                }

                fallback ??= navigationProperty;
            }

            return fallback;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // The JSON metadata endpoint is unavailable for this entity/org; use $metadata instead.
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> TryGetEdmTypeFromJsonAsync(
        string entityLogicalName,
        string propertyName,
        CancellationToken cancellationToken)
    {
        try
        {
            var types = await GetAttributeTypesAsync(entityLogicalName, cancellationToken);
            if (!types.TryGetValue(propertyName, out var attributeType))
            {
                return null;
            }

            if (string.Equals(attributeType, "DateTime", StringComparison.OrdinalIgnoreCase))
            {
                var format = await TryGetDateTimeFormatAsync(entityLogicalName, propertyName, cancellationToken);
                return string.Equals(format, "DateOnly", StringComparison.OrdinalIgnoreCase)
                    ? "Edm.Date"
                    : "Edm.DateTimeOffset";
            }

            return attributeType switch
            {
                "Uniqueidentifier" => "Edm.Guid",
                "Money" => "Edm.Decimal",
                "Decimal" => "Edm.Decimal",
                "Double" => "Edm.Double",
                "Integer" => "Edm.Int32",
                "BigInt" => "Edm.Int64",
                "Boolean" => "Edm.Boolean",
                "String" => "Edm.String",
                "Memo" => "Edm.String",
                _ => null
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // The JSON metadata endpoint is unavailable for this entity/org; use $metadata instead.
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> TryGetDateTimeFormatAsync(
        string entityLogicalName,
        string attributeLogicalName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(
                $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
                $"/Attributes(LogicalName='{Uri.EscapeDataString(attributeLogicalName)}')" +
                "/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata?$select=Format",
                cancellationToken);
            return document.RootElement.TryGetProperty("Format", out var formatProperty)
                ? formatProperty.GetString()
                : null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // The JSON metadata endpoint is unavailable for this entity/org; use $metadata instead.
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> TryGetCollectionNavigationPropertyFromJsonAsync(
        string sourceEntityLogicalName,
        string relationshipSchemaName,
        string targetEntityLogicalName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(
                $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(sourceEntityLogicalName)}')" +
                "/ManyToManyRelationships?$select=SchemaName,Entity1LogicalName,Entity2LogicalName," +
                "Entity1NavigationPropertyName,Entity2NavigationPropertyName",
                cancellationToken);
            if (!document.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var relationship in values.EnumerateArray())
            {
                var schemaName = relationship.TryGetProperty("SchemaName", out var schemaProperty)
                    ? schemaProperty.GetString()
                    : null;
                if (!string.Equals(schemaName, relationshipSchemaName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var entity1 = relationship.TryGetProperty("Entity1LogicalName", out var entity1Property)
                    ? entity1Property.GetString()
                    : null;
                var entity2 = relationship.TryGetProperty("Entity2LogicalName", out var entity2Property)
                    ? entity2Property.GetString()
                    : null;
                var entity1Navigation = relationship.TryGetProperty("Entity1NavigationPropertyName", out var nav1Property)
                    ? nav1Property.GetString()
                    : null;
                var entity2Navigation = relationship.TryGetProperty("Entity2NavigationPropertyName", out var nav2Property)
                    ? nav2Property.GetString()
                    : null;

                // Entity1NavigationPropertyName is the collection on Entity1 that returns Entity2
                // records, so use the source entity's own navigation property.
                if (string.Equals(entity1, sourceEntityLogicalName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entity1Navigation))
                {
                    return entity1Navigation;
                }

                if (string.Equals(entity2, sourceEntityLogicalName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entity2Navigation))
                {
                    return entity2Navigation;
                }

                if (string.Equals(entity1, targetEntityLogicalName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entity2Navigation))
                {
                    return entity2Navigation;
                }

                if (string.Equals(entity2, targetEntityLogicalName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entity1Navigation))
                {
                    return entity1Navigation;
                }
            }

            return null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // The JSON metadata endpoint is unavailable for this entity/org; use $metadata instead.
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<XDocument> GetMetadataDocumentAsync(CancellationToken cancellationToken)
    {
        var cacheKey = _organizationUri.AbsoluteUri;
        if (MetadataDocumentCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var metadataLock = MetadataDocumentLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await metadataLock.WaitAsync(cancellationToken);
        try
        {
            if (MetadataDocumentCache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            var document = await DownloadMetadataDocumentAsync(cancellationToken);
            return MetadataDocumentCache.GetOrAdd(cacheKey, document);
        }
        finally
        {
            metadataLock.Release();
        }
    }

    private async Task<XDocument> DownloadMetadataDocumentAsync(CancellationToken cancellationToken)
    {
        var metadataUri = new Uri(_organizationUri, $"api/data/{ApiVersion}/$metadata");
        var content = await ReadMetadataAsync(metadataUri, cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            // Same one-retry rule as GetJsonAsync: the first authenticated request
            // in a process can come back as 200 with an empty body.
            content = await ReadMetadataAsync(metadataUri, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException(
                $"CRM metadata endpoint returned an empty response after two attempts. Url: {metadataUri}.");
        }

        return XDocument.Parse(content);
    }

    private async Task<string> ReadMetadataAsync(Uri metadataUri, CancellationToken cancellationToken)
    {
        using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, metadataUri);
        metadataRequest.Headers.Accept.Clear();
        metadataRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        using var response = await _http.SendAsync(metadataRequest, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<JsonDocument> GetJsonAsync(string relativePath, CancellationToken cancellationToken)
    {
        var includeAnnotations = !AnnotationsUnsupported;
        var result = await ReadJsonAsync(relativePath, includeAnnotations, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Content))
        {
            // On-premises CRM can answer a FetchXML read with 200 + an empty body when
            // the odata.include-annotations preference is present. Retry without it,
            // then remember the result so later reads skip the extra round trip.
            result = await ReadJsonAsync(relativePath, includeAnnotations: false, cancellationToken);
            if (!string.IsNullOrWhiteSpace(result.Content) && includeAnnotations)
            {
                AnnotationsUnsupported = true;
                Console.WriteLine(
                    "[CRM] odata.include-annotations is not supported by this organization; " +
                    "formatted values will be missing from CRM reads.");
            }
        }

        if (string.IsNullOrWhiteSpace(result.Content))
        {
            var headers = result.Headers.Length > 1000 ? result.Headers[..1000] : result.Headers;
            throw new CrmEmptyResponseException(
                result.RequestUri,
                result.StatusCode,
                result.ContentType,
                result.ContentLength,
                $"CRM returned an empty response for {result.RequestUri} after two attempts. " +
                $"Status: {(int)result.StatusCode} {result.StatusCode}. " +
                $"Content-Type: {result.ContentType ?? "none"}. " +
                $"Content-Length: {result.ContentLength?.ToString() ?? "none"}. " +
                $"Response headers: {headers}");
        }

        try
        {
            return JsonDocument.Parse(result.Content);
        }
        catch (JsonException ex)
        {
            var preview = result.Content.Length > 500 ? result.Content[..500] : result.Content;
            throw new InvalidOperationException(
                $"CRM returned invalid JSON for {result.RequestUri}. " +
                $"Status: {(int)result.StatusCode} {result.StatusCode}. " +
                $"Content-Type: {result.ContentType ?? "none"}. " +
                $"Body preview: {preview}", ex);
        }
    }

    private async Task<JsonReadResult> ReadJsonAsync(
        string relativePath,
        bool includeAnnotations,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_organizationUri, relativePath));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (includeAnnotations)
        {
            // Ask only for formatted values. The "*" wildcard makes some on-premises
            // deployments return 200 with an empty body instead of the rows.
            request.Headers.TryAddWithoutValidation(
                "Prefer",
                "odata.include-annotations=\"OData.Community.Display.V1.FormattedValue\"");
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var headers = string.Join("; ", response.Headers.Concat(response.Content.Headers)
            .Select(header => $"{header.Key}={string.Join(",", header.Value)}"));
        return new JsonReadResult(
            content,
            request.RequestUri,
            response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            response.Content.Headers.ContentLength,
            headers);
    }

    private sealed record JsonReadResult(
        string Content,
        Uri? RequestUri,
        HttpStatusCode StatusCode,
        string? ContentType,
        long? ContentLength,
        string Headers);

    /// <summary>
    /// Reads a FetchXML query. Some on-premises deployments silently drop the
    /// "fetchXml" query string and answer 200 with an empty body. When that happens,
    /// resend the same GET inside a $batch body and remember that FetchXML must use
    /// $batch for the rest of the process.
    /// </summary>
    private async Task<JsonDocument> GetFetchXmlJsonAsync(string relativePath, CancellationToken cancellationToken)
    {
        if (!FetchXmlViaBatch)
        {
            try
            {
                return await GetJsonAsync(relativePath, cancellationToken);
            }
            catch (CrmEmptyResponseException)
            {
                // Fall through to the $batch transport.
            }
        }

        var document = await GetJsonViaBatchAsync(relativePath, cancellationToken);
        if (!FetchXmlViaBatch)
        {
            FetchXmlViaBatch = true;
            Console.WriteLine(
                "[CRM] Direct FetchXML queries return an empty response from this gateway; " +
                "using $batch for FetchXML reads.");
        }

        return document;
    }

    private async Task<JsonDocument> GetJsonViaBatchAsync(string relativePath, CancellationToken cancellationToken)
    {
        var batchId = "batch_" + Guid.NewGuid().ToString("N");
        var innerUrl = new Uri(_organizationUri, relativePath).AbsoluteUri;
        var innerRequest =
            $"GET {innerUrl} HTTP/1.1\r\n" +
            "Accept: application/json\r\n" +
            "OData-Version: 4.0\r\n" +
            "OData-MaxVersion: 4.0\r\n" +
            (AnnotationsUnsupported
                ? string.Empty
                : "Prefer: odata.include-annotations=\"OData.Community.Display.V1.FormattedValue\"\r\n") +
            "\r\n";
        var body =
            $"--{batchId}\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n" +
            "\r\n" +
            innerRequest +
            $"--{batchId}--\r\n";

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(_organizationUri, $"api/data/{ApiVersion}/$batch"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(body, Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/mixed")
        {
            Parameters = { new NameValueHeaderValue("boundary", $"\"{batchId}\"") }
        };
        LogWireRequest(request);

        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        var responseContentType = response.Content.Headers.ContentType;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            throw new CrmEmptyResponseException(
                request.RequestUri,
                response.StatusCode,
                responseContentType?.ToString(),
                response.Content.Headers.ContentLength,
                "CRM returned an empty response for a $batch FetchXML request.");
        }

        var boundary = responseContentType?.Parameters
            .FirstOrDefault(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase))?
            .Value?
            .Trim('"');
        if (string.IsNullOrWhiteSpace(boundary))
        {
            throw new InvalidOperationException(
                $"CRM $batch response did not include a multipart boundary. " +
                $"Content-Type: {responseContentType?.ToString() ?? "none"}. " +
                $"Body preview: {Preview(responseBody)}");
        }

        var (statusCode, reasonPhrase, partBody) = ParseBatchPart(responseBody, boundary);
        if (statusCode < 200 || statusCode > 299)
        {
            throw new HttpRequestException(
                $"CRM $batch FetchXML request failed with HTTP {statusCode} {reasonPhrase}. " +
                $"Body: {Preview(partBody)}",
                null,
                (HttpStatusCode)statusCode);
        }

        if (string.IsNullOrWhiteSpace(partBody))
        {
            throw new CrmEmptyResponseException(
                request.RequestUri,
                (HttpStatusCode)statusCode,
                responseContentType?.ToString(),
                null,
                "CRM $batch FetchXML part was empty.");
        }

        try
        {
            return JsonDocument.Parse(partBody);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"CRM returned invalid JSON inside a $batch response. Body preview: {Preview(partBody)}", ex);
        }
    }

    private static (int StatusCode, string ReasonPhrase, string Body) ParseBatchPart(string responseBody, string boundary)
    {
        var delimiter = "--" + boundary;
        foreach (var rawPart in responseBody.Split(delimiter, StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim('\r', '\n');
            if (part.Length == 0 || part == "--")
            {
                continue;
            }

            var partHeadersEnd = IndexOfBlankLine(part);
            if (partHeadersEnd < 0)
            {
                continue;
            }

            var partHeaders = part[..partHeadersEnd];
            if (!partHeaders.Contains("application/http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var embedded = part[(partHeadersEnd + BlankLineLength(part, partHeadersEnd))..];
            var statusLineEnd = embedded.IndexOf('\n');
            if (statusLineEnd < 0)
            {
                continue;
            }

            var statusLine = embedded[..statusLineEnd].Trim();
            var statusParts = statusLine.Split(' ', 3);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out var statusCode))
            {
                continue;
            }

            var reasonPhrase = statusParts.Length > 2 ? statusParts[2] : string.Empty;
            var embeddedHeadersEnd = IndexOfBlankLine(embedded);
            var partBody = embeddedHeadersEnd < 0
                ? string.Empty
                : embedded[(embeddedHeadersEnd + BlankLineLength(embedded, embeddedHeadersEnd))..]
                    .Trim('\r', '\n', '\uFEFF');
            return (statusCode, reasonPhrase, partBody);
        }

        throw new InvalidOperationException(
            $"CRM $batch response did not contain an application/http part. Body preview: {Preview(responseBody)}");
    }

    private static int IndexOfBlankLine(string text)
    {
        var crlf = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var lf = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (crlf < 0)
        {
            return lf;
        }

        return lf < 0 ? crlf : Math.Min(crlf, lf);
    }

    private static int BlankLineLength(string text, int index) =>
        text.AsSpan(index).StartsWith("\r\n\r\n", StringComparison.Ordinal) ? 4 : 2;

    private static string Preview(string value) =>
        value.Length > 800 ? value[..800] : value;

    public async Task<JsonElement?> RetrieveAsync(string entityLogicalName, Guid id, CancellationToken cancellationToken)
    {
        var info = await GetEntitySetInfoAsync(entityLogicalName, cancellationToken);
        using var document = await GetJsonAsync(
            $"api/data/{ApiVersion}/{Uri.EscapeDataString(info.EntitySetName)}({id:D})",
            cancellationToken);
        return document.RootElement.Clone();
    }

    public async Task<Guid> CreateAsync(string entityLogicalName, IReadOnlyDictionary<string, object?> attributes, CancellationToken cancellationToken)
    {
        var info = await GetEntitySetInfoAsync(entityLogicalName, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(_organizationUri, $"api/data/{ApiVersion}/{Uri.EscapeDataString(info.EntitySetName)}"))
        {
            Content = JsonBody(attributes)
        };
        LogWireRequest(request);
        // No "Prefer" header here: on-premises CRM is strict about OData write payloads,
        // and the created record's id is read from the Location/OData-EntityId headers.
        using var response = await _http.SendAsync(request, cancellationToken);
        try
        {
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            var fields = string.Join(", ", attributes.Keys);
            var references = DescribeReferenceBindings(attributes);
            throw new HttpRequestException(
                $"CRM create for '{entityLogicalName}' failed. Url: {request.RequestUri}. Payload properties: {fields}. " +
                (references.Length == 0 ? string.Empty : $"Lookup bindings: {references}. ") +
                $"Request body: {DescribeRequestBody(attributes)} " + ex.Message,
                ex,
                ex.StatusCode);
        }
        if (response.Headers.Location is { } location)
        {
            if (TryExtractRecordId(location, out var idFromLocation))
                return idFromLocation;
        }
        if (response.Headers.TryGetValues("OData-EntityId", out var entityIds)
            && Uri.TryCreate(entityIds.FirstOrDefault(), UriKind.Absolute, out var entityIdUri)
            && TryExtractRecordId(entityIdUri, out var idFromHeader))
        {
            return idFromHeader;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty(info.PrimaryIdAttribute, out var idValue)
                && Guid.TryParse(idValue.ToString(), out var idFromBody))
            {
                return idFromBody;
            }
        }

        throw new InvalidOperationException("CRM created the record but did not return its primary key.");
    }

    private static void LogWireRequest(HttpRequestMessage request)
    {
        // Wire-level diagnostics for write operations: set ISV_CRM_WIRE_LOG=1 before
        // starting the app to dump the exact method, URL, headers, and body it sends,
        // for byte-for-byte comparison with the replay script in tools/injaz-debug.
        if (!string.Equals(Environment.GetEnvironmentVariable("ISV_CRM_WIRE_LOG"), "1", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var headers = string.Join("; ",
                request.Headers.Select(header => $"{header.Key}={string.Join(",", header.Value)}")
                    .Concat(request.Content?.Headers.Select(header => $"{header.Key}={string.Join(",", header.Value)}")
                        ?? Array.Empty<string>()));
            var body = request.Content is null
                ? "<no content>"
                : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Console.WriteLine($"[CRM-WIRE] {request.Method} {request.RequestUri}");
            Console.WriteLine($"[CRM-WIRE] Headers: {headers}");
            Console.WriteLine($"[CRM-WIRE] Body: {body}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CRM-WIRE] logging failed: {ex.Message}");
        }
    }

    private static string DescribeRequestBody(IReadOnlyDictionary<string, object?> payload)
    {
        // The exact JSON the app sent, so a failed create can be replayed and bisected
        // outside the app. Truncated to keep result rows readable.
        try
        {
            var json = JsonSerializer.Serialize(payload);
            return json.Length > 1500 ? json[..1500] + "…(truncated)" : json;
        }
        catch (Exception ex)
        {
            return $"<request body could not be serialized: {ex.Message}>";
        }
    }

    private static string DescribeReferenceBindings(IReadOnlyDictionary<string, object?> attributes)
    {
        // Show only the target set and a short ID prefix. Never include imported names,
        // passport/visa values, or complete CRM record identifiers in error messages.
        return string.Join("; ", attributes
            .Where(attribute => attribute.Key.EndsWith("@odata.bind", StringComparison.Ordinal)
                && attribute.Value is string)
            .Select(attribute =>
            {
                var property = attribute.Key[..^"@odata.bind".Length];
                var binding = (string)attribute.Value!;
                var open = binding.LastIndexOf('(');
                var close = binding.LastIndexOf(')');
                var target = open > 0 ? binding[..open] : "<unparsed>";
                var idPrefix = open >= 0 && close > open
                    ? binding[(open + 1)..close].TrimStart('{')[..Math.Min(8, binding[(open + 1)..close].TrimStart('{').Length)]
                    : "unknown";
                return $"{property} -> {target} (id prefix {idPrefix})";
            }));
    }

    private static bool TryExtractRecordId(Uri uri, out Guid id)
    {
        var lastSegment = uri.Segments.LastOrDefault()?.TrimEnd('/');
        if (lastSegment is not null)
        {
            var open = lastSegment.LastIndexOf('(');
            var close = lastSegment.LastIndexOf(')');
            if (open >= 0 && close > open && Guid.TryParse(lastSegment[(open + 1)..close], out id))
                return true;
            if (Guid.TryParse(lastSegment, out id))
                return true;
        }
        id = Guid.Empty;
        return false;
    }

    public async Task UpdateAsync(string entityLogicalName, Guid id, IReadOnlyDictionary<string, object?> attributes, CancellationToken cancellationToken)
    {
        var info = await GetEntitySetInfoAsync(entityLogicalName, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Patch,
            new Uri(_organizationUri, $"api/data/{ApiVersion}/{Uri.EscapeDataString(info.EntitySetName)}({id:D})"))
        {
            Content = JsonBody(attributes)
        };
        LogWireRequest(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        try
        {
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            var fields = string.Join(", ", attributes.Keys);
            throw new HttpRequestException(
                $"CRM update for '{entityLogicalName}' failed. Url: {request.RequestUri}. Payload properties: {fields}. " +
                $"Request body: {DescribeRequestBody(attributes)} " + ex.Message,
                ex,
                ex.StatusCode);
        }
    }

    public async Task DeleteAsync(string entityLogicalName, Guid id, CancellationToken cancellationToken)
    {
        var info = await GetEntitySetInfoAsync(entityLogicalName, cancellationToken);
        using var response = await _http.DeleteAsync(
            new Uri(_organizationUri, $"api/data/{ApiVersion}/{Uri.EscapeDataString(info.EntitySetName)}({id:D})"),
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Posts a JSON body to an arbitrary CRM Web API path (actions, associations, functions).</summary>
    public async Task PostAsync(string relativePath, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_organizationUri, relativePath))
        {
            Content = body is null ? null : JsonBody(body)
        };
        LogWireRequest(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Posts a JSON body and returns the parsed JSON response (for CRM functions).</summary>
    public async Task<JsonElement?> PostJsonAsync(string relativePath, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_organizationUri, relativePath))
        {
            Content = body is null ? null : JsonBody(body)
        };
        LogWireRequest(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }

    /// <summary>Deletes an arbitrary CRM Web API path (used by disassociate calls).</summary>
    public async Task DeletePathAsync(string relativePath, CancellationToken cancellationToken)
    {
        using var response = await _http.DeleteAsync(new Uri(_organizationUri, relativePath), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<IReadOnlyList<JsonElement>> FetchXmlAsync(
        string rootEntityLogicalName,
        Func<int, string?, string> createFetchXml,
        CancellationToken cancellationToken)
    {
        var entitySet = await GetEntitySetInfoAsync(rootEntityLogicalName, cancellationToken);
        var results = new List<JsonElement>();
        string? pagingCookie = null;

        for (var page = 1; page <= 10000; page++)
        {
            var fetchXml = createFetchXml(page, pagingCookie);
            var relativePath = $"api/data/{ApiVersion}/{Uri.EscapeDataString(entitySet.EntitySetName)}?fetchXml={Uri.EscapeDataString(fetchXml)}";
            using var document = await GetFetchXmlJsonAsync(relativePath, cancellationToken);
            var root = document.RootElement;
            if (root.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                results.AddRange(values.EnumerateArray().Select(item => item.Clone()));
            }

            var moreRecords = root.TryGetProperty("@Microsoft.Dynamics.CRM.morerecords", out var more)
                && more.ValueKind == JsonValueKind.True;
            if (!moreRecords)
            {
                return results;
            }

            pagingCookie = root.TryGetProperty("@Microsoft.Dynamics.CRM.fetchxmlpagingcookie", out var cookie)
                && cookie.ValueKind == JsonValueKind.String
                    ? ExtractPagingCookie(cookie.GetString())
                    : null;
        }

        throw new InvalidOperationException("CRM returned more than 10,000 pages; narrow the report filters and retry.");
    }

    public Task<IReadOnlyList<JsonElement>> RetrieveMultipleAsync(
        string rootEntityLogicalName,
        string fetchXml,
        CancellationToken cancellationToken) =>
        // The raw-fetch overload must advance the paging cookie itself; resubmitting the
        // same fetchXml would return page 1 forever for result sets larger than one page.
        FetchXmlAsync(
            rootEntityLogicalName,
            (page, pagingCookie) => ApplyPaging(fetchXml, page, pagingCookie),
            cancellationToken);

    private static string ApplyPaging(string fetchXml, int page, string? pagingCookie)
    {
        try
        {
            var document = XDocument.Parse(fetchXml);
            var root = document.Root;
            if (root is null || root.Name.LocalName != "fetch")
            {
                return fetchXml;
            }

            // FetchXML cannot combine "top" with paging attributes, and a top query never
            // spans pages (top is at most 5000), so leave it exactly as written.
            if (root.Attribute("top") is not null)
            {
                return fetchXml;
            }

            root.SetAttributeValue("page", page);
            if (string.IsNullOrEmpty(pagingCookie))
            {
                root.Attribute("paging-cookie")?.Remove();
            }
            else
            {
                root.SetAttributeValue("paging-cookie", pagingCookie);
            }

            return document.ToString(SaveOptions.DisableFormatting);
        }
        catch (System.Xml.XmlException)
        {
            return fetchXml;
        }
    }

    private static string? ExtractPagingCookie(string? annotation)
    {
        if (string.IsNullOrWhiteSpace(annotation))
        {
            return null;
        }

        try
        {
            var cookieElement = XDocument.Parse(annotation).Root;
            var encodedCookie = (string?)cookieElement?.Attribute("pagingcookie");
            return string.IsNullOrWhiteSpace(encodedCookie)
                ? null
                : Uri.UnescapeDataString(Uri.UnescapeDataString(encodedCookie));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var message = body;
        try
        {
            using var error = JsonDocument.Parse(body);
            if (error.RootElement.TryGetProperty("error", out var errorObject)
                && errorObject.TryGetProperty("message", out var errorMessage)
                && errorMessage.ValueKind == JsonValueKind.String)
            {
                message = errorMessage.GetString() ?? body;
                if (errorObject.TryGetProperty("code", out var errorCode)
                    && errorCode.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(errorCode.GetString()))
                {
                    message += $" (CRM code: {errorCode.GetString()})";
                }
                if (errorObject.TryGetProperty("innererror", out var innerError)
                    && innerError.ValueKind == JsonValueKind.Object
                    && innerError.TryGetProperty("message", out var innerMessage)
                    && innerMessage.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(innerMessage.GetString()))
                {
                    message += $" Inner error: {innerMessage.GetString()}";
                }
            }
        }
        catch (JsonException)
        {
            // Keep the server response text for non-JSON error pages.
        }

        // IIS error pages are HTML; keep their <title> (e.g. "401.1 - Unauthorized") instead of the markup.
        if (message.TrimStart().StartsWith('<'))
        {
            var titleStart = message.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            var titleEnd = titleStart < 0 ? -1 : message.IndexOf("</title>", titleStart, StringComparison.OrdinalIgnoreCase);
            if (titleStart >= 0 && titleEnd > titleStart)
            {
                message = System.Net.WebUtility.HtmlDecode(message[(titleStart + "<title>".Length)..titleEnd].Trim());
            }
        }

        if (message.Length > 1200)
        {
            message = message[..1200];
        }

        throw new HttpRequestException(
            $"CRM Web API returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {message}",
            null,
            response.StatusCode);
    }

    /// <summary>
    /// JSON request body with a known Content-Length. JsonContent streams the body chunked
    /// (no Content-Length); on-premises CRM behind IIS Windows authentication can lose a chunked
    /// body during the NTLM/Negotiate handshake, so writes with a body failed while GETs and
    /// DELETEs worked. A buffered string body is resent intact.
    /// </summary>
    private static HttpContent JsonBody(object body)
        => new StringContent(JsonSerializer.Serialize(body, JsonBodyOptions), Encoding.UTF8, "application/json");

    private static readonly JsonSerializerOptions JsonBodyOptions = new(JsonSerializerDefaults.Web);

    public void Dispose() => _http.Dispose();
}

public sealed record CrmEntitySetInfo(string EntitySetName, string PrimaryIdAttribute);

/// <summary>One option of a CRM picklist, with labels keyed by LCID (-1 = caller's language).</summary>
public sealed record CrmOptionSetOption(int Value, IReadOnlyDictionary<int, string> Labels);
