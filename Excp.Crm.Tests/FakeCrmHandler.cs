using System.Net;
using System.Text;

namespace Excp.Crm.Tests;

/// <summary>
/// In-memory CRM Web API for tests. Routes are matched on "METHOD path-and-query" (unescaped,
/// relative to the org URL); the first route whose key is contained in the request wins.
/// Every request is recorded so tests can assert what the layer sent.
/// </summary>
internal sealed class FakeCrmHandler : HttpMessageHandler
{
    private readonly List<(string Method, string Contains, Func<HttpRequestMessage, string?, HttpResponseMessage> Respond)> _routes = new();

    public FakeCrmHandler(string orgUrl)
    {
        OrgUrl = orgUrl.TrimEnd('/') + "/";
    }

    public string OrgUrl { get; }

    public List<RecordedRequest> Requests { get; } = new();

    public FakeCrmHandler OnGet(string contains, string json) => On("GET", contains, json);

    public FakeCrmHandler On(string method, string contains, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes.Add((method, contains, (_, _) => Json(json, status)));
        return this;
    }

    public FakeCrmHandler On(string method, string contains, Func<HttpRequestMessage, string?, HttpResponseMessage> respond)
    {
        _routes.Add((method, contains, respond));
        return this;
    }

    /// <summary>EntityDefinitions answers for one entity: set name, primary key and attribute types.</summary>
    public FakeCrmHandler WithEntity(string logicalName, string entitySetName, string primaryId, params (string Name, string Type)[] attributes)
    {
        OnGet($"EntityDefinitions(LogicalName='{logicalName}')?$select=LogicalName,EntitySetName,PrimaryIdAttribute",
            $$"""{"LogicalName":"{{logicalName}}","EntitySetName":"{{entitySetName}}","PrimaryIdAttribute":"{{primaryId}}"}""");
        var values = string.Join(",", attributes.Select(a => $$"""{"LogicalName":"{{a.Name}}","AttributeType":"{{a.Type}}"}"""));
        OnGet($"EntityDefinitions(LogicalName='{logicalName}')/Attributes?$select=LogicalName,AttributeType",
            $$"""{"value":[{{values}}]}""");
        return this;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);

    /// <summary>200 with an empty body, as some on-premises gateways answer reads they dislike.</summary>
    public static HttpResponseMessage EmptyOk() => new(HttpStatusCode.OK) { Content = new StringContent(string.Empty) };

    /// <summary>The Prefer header a request carried, or null.</summary>
    public static string? PreferOf(HttpRequestMessage request)
        => request.Headers.TryGetValues("Prefer", out var values) ? string.Join(",", values) : null;

    /// <summary>
    /// The @Microsoft.Dynamics.CRM.fetchxmlpagingcookie annotation CRM returns: a &lt;cookie&gt;
    /// element whose pagingcookie attribute holds the real cookie URL-encoded twice.
    /// </summary>
    public static string PagingCookieAnnotation(string cookieXml, int nextPage)
        => $"<cookie pagenumber=\"{nextPage}\" pagingcookie=\"{Uri.EscapeDataString(Uri.EscapeDataString(cookieXml))}\" istracking=\"False\" />";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Behave like a real handler: a cancelled call never reaches CRM.
        cancellationToken.ThrowIfCancellationRequested();

        // Read the length before the body: a streamed body only gets a length once buffered.
        var contentLength = request.Content?.Headers.ContentLength;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var absolute = request.RequestUri!.AbsoluteUri;
        var relative = Uri.UnescapeDataString(absolute.StartsWith(OrgUrl, StringComparison.Ordinal)
            ? absolute[OrgUrl.Length..]
            : absolute);
        Requests.Add(new RecordedRequest(request.Method.Method, relative, body,
            request.Headers.TryGetValues("Prefer", out var prefer) ? string.Join(",", prefer) : null,
            contentLength));

        foreach (var route in _routes)
        {
            if (route.Method == request.Method.Method && relative.Contains(route.Contains, StringComparison.Ordinal))
            {
                return route.Respond(request, body);
            }
        }

        var message = System.Text.Json.JsonSerializer.Serialize($"No fake route for {request.Method} {relative}");
        return Json("{\"error\":{\"code\":\"0x0\",\"message\":" + message + "}}", HttpStatusCode.NotFound);
    }
}

internal sealed record RecordedRequest(string Method, string Path, string? Body, string? Prefer, long? ContentLength);
