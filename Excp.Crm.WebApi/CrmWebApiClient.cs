using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Excp.Crm.Sdk;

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
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> LookupTargetsCache = new(StringComparer.OrdinalIgnoreCase);

    // What each org's gateway accepts (annotation preference, direct FetchXML URLs) is learned
    // at run time and kept per org URL, so one org's quirk never changes requests to another org.
    private static readonly ConcurrentDictionary<string, OrgState> OrgStates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Formatted values, lookup entity types and FetchXML paging annotations.</summary>
    internal const string AllAnnotationsPreference =
        "odata.include-annotations=\"OData.Community.Display.V1.FormattedValue," +
        "Microsoft.Dynamics.CRM.lookuplogicalname," +
        "Microsoft.Dynamics.CRM.fetchxmlpagingcookie," +
        "Microsoft.Dynamics.CRM.morerecords," +
        "Microsoft.Dynamics.CRM.totalrecordcount," +
        "Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded\"";

    internal const string FormattedValuesPreference =
        "odata.include-annotations=\"OData.Community.Display.V1.FormattedValue\"";

    private readonly HttpClient _http;
    private readonly Uri _organizationUri;
    private readonly OrgState _state;

    /// <summary>Web API version segment, e.g. "v9.0" or "v8.2". Set per app from Crm:ApiVersion.</summary>
    private string ApiVersion => Version.Segment;

    /// <summary>The configured CRM Web API version.</summary>
    public CrmApiVersion Version { get; }

    /// <summary>Relative Web API root for this org, e.g. "api/data/v9.0".</summary>
    public string ApiPath => $"api/data/{ApiVersion}";

    public bool UsesWindowsAuthentication { get; }

    /// <summary>True when this org's FetchXML reads are tunnelled through $batch because direct fetchXml URLs return an empty response.</summary>
    public bool FetchXmlUsesBatch => _state.FetchXmlViaBatch;

    /// <summary>The read annotations this org's gateway currently accepts (learned at run time).</summary>
    internal AnnotationLevel ReadAnnotations => _state.Annotations;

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
        _state = OrgStates.GetOrAdd(_organizationUri.AbsoluteUri, _ => new OrgState());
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
    /// Raw relationship metadata for RetrieveRelationshipRequest, by schema name or MetadataId.
    /// CRM answers with the concrete type in "@odata.type" (OneToMany or ManyToMany).
    /// Not cached: callers keep the result themselves, as with the SDK.
    /// </summary>
    public async Task<JsonElement> GetRelationshipMetadataAsync(
        string? schemaName,
        Guid metadataId,
        CancellationToken cancellationToken)
    {
        string key;
        if (!string.IsNullOrWhiteSpace(schemaName))
        {
            key = $"SchemaName='{Uri.EscapeDataString(schemaName.Replace("'", "''", StringComparison.Ordinal))}'";
        }
        else if (metadataId != Guid.Empty)
        {
            key = metadataId.ToString("D");
        }
        else
        {
            throw new ArgumentException("RetrieveRelationshipRequest needs Name (the schema name) or MetadataId.");
        }

        using var document = await GetJsonAsync($"api/data/{ApiVersion}/RelationshipDefinitions({key})", cancellationToken);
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
        // OData v4 CSDL: a collection-valued navigation property is typed
        // Type="Collection(mscrm.<target>)" and, for CRM relationships, named after the
        // relationship's schema name. There is no Collection or Relationship attribute in v4.
        var navigationProperty = entityType?.Elements().FirstOrDefault(element =>
            element.Name.LocalName == "NavigationProperty"
            && string.Equals((string?)element.Attribute("Name"), relationshipSchemaName, StringComparison.OrdinalIgnoreCase)
            && IsCollectionOf((string?)element.Attribute("Type"), targetEntityLogicalName));
        var propertyName = (string?)navigationProperty?.Attribute("Name");
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            throw new InvalidOperationException(
                $"CRM metadata has no collection navigation property for relationship '{relationshipSchemaName}' " +
                $"from '{sourceEntityLogicalName}' to '{targetEntityLogicalName}'.");
        }

        return NavigationPropertyCache.GetOrAdd(cacheKey, propertyName);
    }

    /// <summary>True for "Collection(mscrm.target)" or "Collection(Microsoft.Dynamics.CRM.target)".</summary>
    internal static bool IsCollectionOf(string? edmType, string targetEntityLogicalName)
    {
        if (edmType is null
            || !edmType.StartsWith("Collection(", StringComparison.Ordinal)
            || !edmType.EndsWith(')'))
        {
            return false;
        }

        var elementType = edmType["Collection(".Length..^1];
        return elementType.EndsWith("." + targetEntityLogicalName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The entity types a lookup can point to (LookupAttributeMetadata.Targets), cached per org.
    /// Used when CRM did not return the lookuplogicalname annotation. Empty when unknown.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetLookupTargetsAsync(
        string entityLogicalName,
        string attributeLogicalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{_organizationUri.AbsoluteUri}|targets|{entityLogicalName}|{attributeLogicalName}";
        if (LookupTargetsCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var targets = new List<string>();
        try
        {
            using var document = await GetJsonAsync(
                $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
                $"/Attributes(LogicalName='{Uri.EscapeDataString(attributeLogicalName)}')" +
                "/Microsoft.Dynamics.CRM.LookupAttributeMetadata?$select=Targets",
                cancellationToken);
            if (document.RootElement.TryGetProperty("Targets", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                targets.AddRange(values.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!)
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // Not a lookup, or the metadata endpoint is unavailable: the targets stay unknown.
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Same: unknown targets.
        }

        return LookupTargetsCache.GetOrAdd(cacheKey, targets);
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
                // Only the DateOnly *behavior* is exposed as Edm.Date. A User Local column is
                // Edm.DateTimeOffset even when its *format* is "Date Only". The format is used
                // only when the behavior is unavailable (CRM versions before behaviors existed).
                var (format, behavior) = await TryGetDateTimeSettingsAsync(entityLogicalName, propertyName, cancellationToken);
                var dateOnly = behavior is not null
                    ? string.Equals(behavior, "DateOnly", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(format, "DateOnly", StringComparison.OrdinalIgnoreCase);
                return dateOnly ? "Edm.Date" : "Edm.DateTimeOffset";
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

    private async Task<(string? Format, string? Behavior)> TryGetDateTimeSettingsAsync(
        string entityLogicalName,
        string attributeLogicalName,
        CancellationToken cancellationToken)
    {
        var basePath =
            $"api/data/{ApiVersion}/EntityDefinitions(LogicalName='{Uri.EscapeDataString(entityLogicalName)}')" +
            $"/Attributes(LogicalName='{Uri.EscapeDataString(attributeLogicalName)}')" +
            "/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata";
        try
        {
            using var document = await GetJsonAsync(basePath + "?$select=Format,DateTimeBehavior", cancellationToken);
            return (ReadFormat(document.RootElement), ReadBehavior(document.RootElement));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest)
        {
            // Older versions without DateTimeBehavior reject the $select; ask for the format alone.
            return (await TryReadFormatOnlyAsync(basePath, cancellationToken), null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return (null, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, null);
        }

        static string? ReadFormat(JsonElement root)
            => root.TryGetProperty("Format", out var format) && format.ValueKind == JsonValueKind.String
                ? format.GetString()
                : null;

        // DateTimeBehavior is a complex value ({"Value":"DateOnly"}); accept a plain string too.
        static string? ReadBehavior(JsonElement root)
        {
            if (!root.TryGetProperty("DateTimeBehavior", out var behavior))
            {
                return null;
            }

            return behavior.ValueKind switch
            {
                JsonValueKind.String => behavior.GetString(),
                JsonValueKind.Object when behavior.TryGetProperty("Value", out var value)
                                          && value.ValueKind == JsonValueKind.String => value.GetString(),
                _ => null
            };
        }
    }

    private async Task<string?> TryReadFormatOnlyAsync(string basePath, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(basePath + "?$select=Format", cancellationToken);
            return document.RootElement.TryGetProperty("Format", out var format) && format.ValueKind == JsonValueKind.String
                ? format.GetString()
                : null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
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
        var level = _state.Annotations;
        var result = await ReadJsonAsync(relativePath, level, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Content))
        {
            // The first authenticated request in a process can come back as 200 with an empty
            // body, so retry once as-is before blaming the annotation preference.
            result = await ReadJsonAsync(relativePath, level, cancellationToken);
        }

        while (string.IsNullOrWhiteSpace(result.Content) && level != AnnotationLevel.None)
        {
            // Some on-premises gateways answer 200 + an empty body when the request carries an
            // odata.include-annotations preference they dislike. Step down one level, and
            // remember it for this org only so later reads skip the extra round trips.
            level++;
            result = await ReadJsonAsync(relativePath, level, cancellationToken);
            if (!string.IsNullOrWhiteSpace(result.Content))
            {
                _state.Lower(level);
                Console.WriteLine(level == AnnotationLevel.FormattedValuesOnly
                    ? $"[CRM] {_organizationUri.Host}: only formatted-value annotations are accepted; " +
                      "lookup entity types come from metadata and FetchXML paging falls back to page numbers."
                    : $"[CRM] {_organizationUri.Host}: odata.include-annotations is not accepted; " +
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

    /// <summary>
    /// The Prefer header for reads. Annotations are listed by name: the "*" wildcard makes some
    /// on-premises deployments return 200 with an empty body instead of the rows. Writes never
    /// carry it (on-premises CRM v9 rejects writes with read preferences).
    /// </summary>
    internal static string? PreferenceFor(AnnotationLevel level) => level switch
    {
        AnnotationLevel.All => AllAnnotationsPreference,
        AnnotationLevel.FormattedValuesOnly => FormattedValuesPreference,
        _ => null
    };

    private async Task<JsonReadResult> ReadJsonAsync(
        string relativePath,
        AnnotationLevel level,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_organizationUri, relativePath));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (PreferenceFor(level) is { } preference)
        {
            request.Headers.TryAddWithoutValidation("Prefer", preference);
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
        if (!_state.FetchXmlViaBatch)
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
        if (!_state.FetchXmlViaBatch)
        {
            _state.FetchXmlViaBatch = true;
            Console.WriteLine(
                $"[CRM] {_organizationUri.Host}: direct FetchXML queries return an empty response from this gateway; " +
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
            (PreferenceFor(_state.Annotations) is { } preference ? $"Prefer: {preference}\r\n" : string.Empty) +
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
            throw WithContext(
                CreateFailure((HttpStatusCode)statusCode, partBody),
                $"CRM $batch FetchXML request failed with HTTP {statusCode} {reasonPhrase}. ");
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
        var parts = ParseBatchResponses(responseBody, boundary);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException(
                $"CRM $batch response did not contain an application/http part. Body preview: {Preview(responseBody)}");
        }

        return (parts[0].StatusCode, parts[0].ReasonPhrase, parts[0].Body);
    }

    /// <summary>
    /// Every embedded HTTP response of a multipart/mixed $batch answer, in order. Change sets
    /// (nested multipart parts) are flattened in place.
    /// </summary>
    internal static List<CrmBatchResult> ParseBatchResponses(string responseBody, string boundary)
    {
        var results = new List<CrmBatchResult>();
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

            var partHeaders = ReadHeaders(part[..partHeadersEnd]);
            var partContent = part[(partHeadersEnd + BlankLineLength(part, partHeadersEnd))..];
            if (partHeaders.TryGetValue("Content-Type", out var partType)
                && partType.StartsWith("multipart/mixed", StringComparison.OrdinalIgnoreCase)
                && BoundaryOf(partType) is { } innerBoundary)
            {
                results.AddRange(ParseBatchResponses(partContent, innerBoundary));
                continue;
            }

            if (partType is null || !partType.Contains("application/http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A bodiless answer ("HTTP/1.1 204 No Content" and nothing else) has no line break
            // left after the part was trimmed.
            var statusLineEnd = partContent.IndexOf('\n');
            if (statusLineEnd < 0)
            {
                statusLineEnd = partContent.Length;
            }

            var statusLine = partContent[..statusLineEnd].Trim();
            var statusParts = statusLine.Split(' ', 3);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out var statusCode))
            {
                continue;
            }

            var reasonPhrase = statusParts.Length > 2 ? statusParts[2] : string.Empty;
            // The blank line ends the embedded response's headers; it can follow the status
            // line directly (no headers), in which case it starts at statusLineEnd - 1 or earlier.
            var blankLine = IndexOfBlankLine(partContent);
            var headersStart = Math.Min(statusLineEnd + 1, partContent.Length);
            var embeddedHeaders = blankLine < 0
                ? ReadHeaders(partContent[headersStart..])
                : blankLine > headersStart
                    ? ReadHeaders(partContent[headersStart..blankLine])
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var partBody = blankLine < 0
                ? string.Empty
                : partContent[(blankLine + BlankLineLength(partContent, blankLine))..].Trim('\r', '\n', '\uFEFF');

            results.Add(new CrmBatchResult(statusCode, reasonPhrase, embeddedHeaders, partBody));
        }

        return results;
    }

    private static Dictionary<string, string> ReadHeaders(string block)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in block.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return headers;
    }

    private static string? BoundaryOf(string contentType)
    {
        foreach (var parameter in contentType.Split(';'))
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length == 2 && string.Equals(pair[0].Trim(), "boundary", StringComparison.OrdinalIgnoreCase))
            {
                return pair[1].Trim().Trim('"');
            }
        }

        return null;
    }

    /// <summary>CRM's limit on requests in one $batch (and in one ExecuteMultiple).</summary>
    internal const int MaxBatchRequests = 1000;

    /// <summary>
    /// Sends up to <see cref="MaxBatchRequests"/> write operations in one $batch POST, each as its
    /// own (non-transactional) part, and returns one result per answered part, in order.
    /// With <paramref name="continueOnError"/> CRM runs every operation (Prefer:
    /// odata.continue-on-error); without it CRM stops at the first failure, so the list ends with
    /// that failure (CRM then also sets the failure's status on the whole $batch response).
    /// Bodies are never logged except through the opt-in wire log.
    /// </summary>
    public async Task<IReadOnlyList<CrmBatchResult>> ExecuteBatchAsync(
        IReadOnlyList<CrmBatchOperation> operations,
        bool continueOnError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0)
        {
            return Array.Empty<CrmBatchResult>();
        }

        if (operations.Count > MaxBatchRequests)
        {
            throw new ArgumentException(
                $"A CRM $batch takes at most {MaxBatchRequests} requests; got {operations.Count}.", nameof(operations));
        }

        var batchId = "batch_" + Guid.NewGuid().ToString("N");
        var body = new StringBuilder();
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            body.Append("--").Append(batchId).Append("\r\n")
                .Append("Content-Type: application/http\r\n")
                .Append("Content-Transfer-Encoding: binary\r\n")
                .Append("Content-ID: ").Append(index + 1).Append("\r\n")
                .Append("\r\n")
                .Append(operation.Method.Method).Append(' ')
                .Append(new Uri(_organizationUri, operation.RelativePath).AbsoluteUri)
                .Append(" HTTP/1.1\r\n");
            if (operation.Headers is not null)
            {
                foreach (var header in operation.Headers)
                {
                    body.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                }
            }

            if (operation.Body is not null)
            {
                body.Append("Content-Type: application/json; charset=utf-8\r\n")
                    .Append("\r\n")
                    .Append(JsonSerializer.Serialize(operation.Body, JsonBodyOptions))
                    .Append("\r\n");
            }
            else
            {
                body.Append("\r\n");
            }
        }

        body.Append("--").Append(batchId).Append("--\r\n");

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(_organizationUri, $"api/data/{ApiVersion}/$batch"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (continueOnError)
        {
            request.Headers.TryAddWithoutValidation("Prefer", "odata.continue-on-error");
        }

        request.Content = new StringContent(body.ToString(), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/mixed")
        {
            Parameters = { new NameValueHeaderValue("boundary", $"\"{batchId}\"") }
        };
        LogWireRequest(request);

        using var response = await _http.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType;
        var boundary = string.Equals(contentType?.MediaType, "multipart/mixed", StringComparison.OrdinalIgnoreCase)
            ? contentType!.Parameters
                .FirstOrDefault(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase))?
                .Value?
                .Trim('"')
            : null;
        if (string.IsNullOrWhiteSpace(boundary) && responseBody.StartsWith("--", StringComparison.Ordinal))
        {
            // Some gateways send the multipart body with another Content-Type on error responses;
            // the body's first line is still "--<boundary>".
            var firstLineEnd = responseBody.IndexOfAny(['\r', '\n']);
            boundary = (firstLineEnd < 0 ? responseBody : responseBody[..firstLineEnd])[2..].Trim();
        }

        // Without continue-on-error, on-premises CRM stops at the first failing request and gives
        // the whole $batch that request's status (e.g. 404), while the body is still the normal
        // multipart answer: the parts that ran, ending with the failure. So a multipart body is
        // read whatever the outer status; only a non-multipart error means the batch itself failed.
        if (string.IsNullOrWhiteSpace(boundary))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw CreateFailure(response.StatusCode, responseBody);
            }

            throw new InvalidOperationException(
                $"CRM $batch response did not include a multipart boundary. " +
                $"Content-Type: {contentType?.ToString() ?? "none"}. " +
                $"Status: {(int)response.StatusCode} {response.StatusCode}.");
        }

        var results = ParseBatchResponses(responseBody, boundary);
        if (!response.IsSuccessStatusCode && results.Count == 0)
        {
            throw CreateFailure(response.StatusCode, responseBody);
        }

        return results;
    }

    /// <summary>The record id CRM reports for a create (OData-EntityId or Location header), if any.</summary>
    internal static bool TryGetCreatedId(CrmBatchResult result, out Guid id)
    {
        foreach (var header in new[] { "OData-EntityId", "Location" })
        {
            if (result.Headers.TryGetValue(header, out var value)
                && Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && TryExtractRecordId(uri, out id))
            {
                return true;
            }
        }

        id = Guid.Empty;
        return false;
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
            // Property names and redacted lookup bindings only: field values can hold personal
            // data and exception messages end up in logs.
            throw WithContext(ex,
                $"CRM create for '{entityLogicalName}' failed. Url: {request.RequestUri}. Payload properties: {fields}. " +
                (references.Length == 0 ? string.Empty : $"Lookup bindings: {references}. "));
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
        // Without If-Match a PATCH to a missing id creates the record (upsert). The SDK's Update
        // never creates, it fails with "does not exist"; If-Match: * gives the same behaviour.
        request.Headers.TryAddWithoutValidation("If-Match", "*");
        LogWireRequest(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        try
        {
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            var fields = string.Join(", ", attributes.Keys);
            var references = DescribeReferenceBindings(attributes);
            throw WithContext(ex,
                $"CRM update for '{entityLogicalName}' failed. Url: {request.RequestUri}. Payload properties: {fields}. " +
                (references.Length == 0 ? string.Empty : $"Lookup bindings: {references}. "));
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

    /// <summary>CRM's default and maximum FetchXML page size.</summary>
    internal const int DefaultPageSize = 5000;

    /// <summary>
    /// Reads every page of a FetchXML query. <paramref name="createFetchXml"/> receives the page
    /// number and the previous page's paging cookie (null when CRM returned none, in which case
    /// CRM pages by page number alone).
    /// </summary>
    public async Task<IReadOnlyList<JsonElement>> FetchXmlAsync(
        string rootEntityLogicalName,
        Func<int, string?, string> createFetchXml,
        CancellationToken cancellationToken)
    {
        var results = new List<JsonElement>();
        string? pagingCookie = null;

        for (var page = 1; page <= 10000; page++)
        {
            var result = await FetchXmlPageAsync(rootEntityLogicalName, createFetchXml(page, pagingCookie), cancellationToken);
            results.AddRange(result.Records);
            if (!result.MoreRecords || result.Records.Count == 0)
            {
                return results;
            }

            pagingCookie = result.PagingCookie;
        }

        throw new InvalidOperationException("CRM returned more than 10,000 pages; narrow the report filters and retry.");
    }

    /// <summary>
    /// Sends one FetchXML request exactly as written and returns that page with CRM's
    /// "more records" flag and paging cookie.
    /// </summary>
    public async Task<CrmFetchPage> FetchXmlPageAsync(
        string rootEntityLogicalName,
        string fetchXml,
        CancellationToken cancellationToken)
    {
        var entitySet = await GetEntitySetInfoAsync(rootEntityLogicalName, cancellationToken);
        var relativePath = $"api/data/{ApiVersion}/{Uri.EscapeDataString(entitySet.EntitySetName)}?fetchXml={Uri.EscapeDataString(fetchXml)}";
        using var document = await GetFetchXmlJsonAsync(relativePath, cancellationToken);
        return ReadFetchPage(document.RootElement, ReadPagingShape(fetchXml));
    }

    /// <summary>
    /// Client helper (not the SDK path): when the FetchXML sets <c>page</c>, <c>count</c> or
    /// <c>paging-cookie</c>, exactly that page is returned; otherwise every page is read and
    /// returned together. <see cref="WebApiOrganizationService.RetrieveMultipleAsync"/> instead
    /// returns one page, like the SDK.
    /// </summary>
    public async Task<CrmFetchPage> RetrieveMultiplePageAsync(
        string rootEntityLogicalName,
        string fetchXml,
        CancellationToken cancellationToken)
    {
        if (ReadPagingShape(fetchXml).CallerPaged)
        {
            return await FetchXmlPageAsync(rootEntityLogicalName, fetchXml, cancellationToken);
        }

        // The raw-fetch overload must advance the paging cookie itself; resubmitting the
        // same fetchXml would return page 1 forever for result sets larger than one page.
        var records = await FetchXmlAsync(
            rootEntityLogicalName,
            (page, pagingCookie) => ApplyPaging(fetchXml, page, pagingCookie),
            cancellationToken);
        return new CrmFetchPage(records, false, null);
    }

    /// <summary>Kept for existing callers: same rules as <see cref="RetrieveMultiplePageAsync"/>, rows only.</summary>
    public async Task<IReadOnlyList<JsonElement>> RetrieveMultipleAsync(
        string rootEntityLogicalName,
        string fetchXml,
        CancellationToken cancellationToken)
        => (await RetrieveMultiplePageAsync(rootEntityLogicalName, fetchXml, cancellationToken)).Records;

    private static CrmFetchPage ReadFetchPage(JsonElement root, PagingShape shape)
    {
        var records = root.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(item => item.Clone()).ToList()
            : new List<JsonElement>();

        var pagingCookie = root.TryGetProperty("@Microsoft.Dynamics.CRM.fetchxmlpagingcookie", out var cookie)
                           && cookie.ValueKind == JsonValueKind.String
            ? ExtractPagingCookie(cookie.GetString())
            : null;

        bool moreRecords;
        if (root.TryGetProperty("@Microsoft.Dynamics.CRM.morerecords", out var more)
            && more.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            moreRecords = more.ValueKind == JsonValueKind.True;
        }
        else
        {
            // No morerecords annotation (older versions, or a gateway that only accepts some
            // annotations). A full page may be followed by more rows, so report "more" rather
            // than silently truncating; the next request then comes back short or empty.
            // Top and aggregate queries never page.
            moreRecords = !shape.Unpaged && records.Count > 0 && records.Count >= shape.PageSize;
        }

        var totalRecordCount = root.TryGetProperty("@Microsoft.Dynamics.CRM.totalrecordcount", out var total)
                               && total.ValueKind == JsonValueKind.Number
                               && total.TryGetInt32(out var totalValue)
            ? totalValue
            : -1;
        var limitExceeded = root.TryGetProperty("@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded", out var exceeded)
                            && exceeded.ValueKind == JsonValueKind.True;

        return new CrmFetchPage(records, moreRecords, pagingCookie)
        {
            TotalRecordCount = totalRecordCount,
            TotalRecordCountLimitExceeded = limitExceeded
        };
    }

    private readonly record struct PagingShape(bool CallerPaged, bool Unpaged, int PageSize);

    private static PagingShape ReadPagingShape(string fetchXml)
    {
        try
        {
            var root = XDocument.Parse(fetchXml).Root;
            if (root is null || root.Name.LocalName != "fetch")
            {
                return new PagingShape(false, false, DefaultPageSize);
            }

            var callerPaged = root.Attribute("page") is not null
                              || root.Attribute("count") is not null
                              || root.Attribute("paging-cookie") is not null;
            var unpaged = root.Attribute("top") is not null
                          || string.Equals((string?)root.Attribute("aggregate"), "true", StringComparison.OrdinalIgnoreCase);
            var pageSize = int.TryParse((string?)root.Attribute("count"), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                           && count > 0
                ? count
                : DefaultPageSize;
            return new PagingShape(callerPaged, unpaged, pageSize);
        }
        catch (System.Xml.XmlException)
        {
            return new PagingShape(false, false, DefaultPageSize);
        }
    }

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
        throw CreateFailure(response.StatusCode, body);
    }

    /// <summary>
    /// The exception for a failed CRM call. When CRM answered with its JSON error object the result
    /// is a <see cref="FaultException{TDetail}"/> of <see cref="OrganizationServiceFault"/> (error
    /// code, message, inner error), like the SDK; otherwise (IIS pages, gateways) a plain
    /// <see cref="HttpRequestException"/>. Both carry the HTTP status code.
    /// </summary>
    internal static HttpRequestException CreateFailure(HttpStatusCode statusCode, string? body)
    {
        body ??= string.Empty;
        var message = body;
        OrganizationServiceFault? fault = null;
        try
        {
            using var error = JsonDocument.Parse(body);
            if (error.RootElement.ValueKind == JsonValueKind.Object
                && error.RootElement.TryGetProperty("error", out var errorObject)
                && errorObject.ValueKind == JsonValueKind.Object
                && errorObject.TryGetProperty("message", out var errorMessage)
                && errorMessage.ValueKind == JsonValueKind.String)
            {
                message = errorMessage.GetString() ?? body;
                fault = new OrganizationServiceFault { Message = message };
                if (errorObject.TryGetProperty("code", out var errorCode)
                    && errorCode.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(errorCode.GetString()))
                {
                    message += $" (CRM code: {errorCode.GetString()})";
                    fault.ErrorCode = OrganizationServiceFault.ParseErrorCode(errorCode.GetString()) ?? 0;
                }

                if (errorObject.TryGetProperty("innererror", out var innerError)
                    && innerError.ValueKind == JsonValueKind.Object)
                {
                    if (innerError.TryGetProperty("message", out var innerMessage)
                        && innerMessage.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(innerMessage.GetString()))
                    {
                        message += $" Inner error: {innerMessage.GetString()}";
                        fault.InnerFault = new OrganizationServiceFault
                        {
                            ErrorCode = fault.ErrorCode,
                            Message = innerMessage.GetString()!
                        };
                    }

                    if (innerError.TryGetProperty("type", out var innerType) && innerType.ValueKind == JsonValueKind.String)
                    {
                        fault.ErrorDetails["type"] = innerType.GetString();
                    }

                    if (innerError.TryGetProperty("stacktrace", out var stackTrace) && stackTrace.ValueKind == JsonValueKind.String)
                    {
                        fault.TraceText = stackTrace.GetString();
                    }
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

        var text = $"CRM Web API returned HTTP {(int)statusCode} ({statusCode}): {message}";
        return fault is null
            ? new HttpRequestException(text, null, statusCode)
            : new FaultException<OrganizationServiceFault>(fault, text, null, statusCode);
    }

    /// <summary>
    /// The same failure with <paramref name="context"/> in front of its message, keeping its type
    /// (a CRM fault stays a <see cref="FaultException{TDetail}"/>) and status code.
    /// </summary>
    internal static HttpRequestException WithContext(HttpRequestException failure, string context)
        => failure is FaultException<OrganizationServiceFault> fault
            ? new FaultException<OrganizationServiceFault>(fault.Detail, context + fault.Message, fault, fault.StatusCode)
            : new HttpRequestException(context + failure.Message, failure, failure.StatusCode);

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

/// <summary>One write inside a $batch: method, path relative to the org URL, JSON body, extra headers.</summary>
public sealed record CrmBatchOperation(
    HttpMethod Method,
    string RelativePath,
    IReadOnlyDictionary<string, object?>? Body = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>One embedded response of a $batch answer.</summary>
public sealed record CrmBatchResult(
    int StatusCode,
    string ReasonPhrase,
    IReadOnlyDictionary<string, string> Headers,
    string Body)
{
    public bool IsSuccess => StatusCode is >= 200 and <= 299;

    /// <summary>The failure as the same exception a single call would throw (a CRM fault when CRM sent one).</summary>
    public HttpRequestException ToException() => CrmWebApiClient.CreateFailure((HttpStatusCode)StatusCode, Body);
}

/// <summary>One page of FetchXML results with CRM's paging state, as the SDK's EntityCollection reports it.</summary>
public sealed record CrmFetchPage(IReadOnlyList<JsonElement> Records, bool MoreRecords, string? PagingCookie)
{
    /// <summary>CRM's total row count when the FetchXML set <c>returntotalrecordcount</c>; -1 otherwise.</summary>
    public int TotalRecordCount { get; init; } = -1;

    /// <summary>True when the total exceeded what CRM counts.</summary>
    public bool TotalRecordCountLimitExceeded { get; init; }
}

/// <summary>Which read annotations an org's gateway accepts; lower levels are fallbacks.</summary>
internal enum AnnotationLevel
{
    /// <summary>Formatted values, lookup entity types and FetchXML paging annotations.</summary>
    All = 0,

    /// <summary>Formatted values only.</summary>
    FormattedValuesOnly = 1,

    /// <summary>No Prefer header.</summary>
    None = 2
}

/// <summary>What one org's gateway was found to accept. Shared by every client of that org URL.</summary>
internal sealed class OrgState
{
    private int _annotations;
    private volatile bool _fetchXmlViaBatch;

    public AnnotationLevel Annotations => (AnnotationLevel)Volatile.Read(ref _annotations);

    public bool FetchXmlViaBatch
    {
        get => _fetchXmlViaBatch;
        set => _fetchXmlViaBatch = value;
    }

    /// <summary>Moves to a lower annotation level; never back up within the process.</summary>
    public void Lower(AnnotationLevel level)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _annotations);
            if ((int)level <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _annotations, (int)level, current) != current);
    }
}

/// <summary>One option of a CRM picklist, with labels keyed by LCID (-1 = caller's language).</summary>
public sealed record CrmOptionSetOption(int Value, IReadOnlyDictionary<int, string> Labels);
