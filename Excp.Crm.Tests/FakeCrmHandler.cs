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

    /// <summary>
    /// Answers POST $batch like on-premises CRM: each part is run through the routes registered on
    /// this handler (and recorded like a direct request), in order, stopping after the first
    /// failure unless the batch carries Prefer: odata.continue-on-error. When it stops, the whole
    /// $batch response gets the failure's status (e.g. 404) with the multipart body, as the real
    /// Mueen CRM 9.0 test org does. Register it before any other "$batch" route.
    /// </summary>
    public FakeCrmHandler WithBatch()
        => On("POST", "$batch", (request, body) =>
        {
            var boundary = request.Content!.Headers.ContentType!.Parameters
                .First(parameter => parameter.Name == "boundary").Value!.Trim('"');
            var continueOnError = PreferOf(request)?.Contains("odata.continue-on-error", StringComparison.Ordinal) == true;
            var answer = new StringBuilder();
            const string responseBoundary = "batchresponse_fake";
            var outerStatus = HttpStatusCode.OK;
            foreach (var rawPart in body!.Split("--" + boundary, StringSplitOptions.RemoveEmptyEntries))
            {
                var part = rawPart.Trim('\r', '\n');
                if (part.Length == 0 || part == "--")
                {
                    continue;
                }

                var embedded = part[(part.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
                var headerEnd = embedded.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var head = (headerEnd < 0 ? embedded : embedded[..headerEnd]).Split("\r\n");
                var innerBody = headerEnd < 0 ? null : embedded[(headerEnd + 4)..].Trim('\r', '\n');
                var requestLine = head[0].Split(' ');
                using var inner = new HttpRequestMessage(new HttpMethod(requestLine[0]), requestLine[1]);
                foreach (var header in head.Skip(1))
                {
                    var colon = header.IndexOf(':');
                    var name = header[..colon];
                    var value = header[(colon + 1)..].Trim();
                    if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        inner.Headers.TryAddWithoutValidation(name, value);
                    }
                }

                if (!string.IsNullOrEmpty(innerBody))
                {
                    inner.Content = new StringContent(innerBody, Encoding.UTF8, "application/json");
                }

                using var innerResponse = SendAsync(inner, CancellationToken.None).GetAwaiter().GetResult();
                var innerText = innerResponse.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                answer.Append("--").Append(responseBoundary).Append("\r\n")
                    .Append("Content-Type: application/http\r\n")
                    .Append("Content-Transfer-Encoding: binary\r\n\r\n")
                    .Append("HTTP/1.1 ").Append((int)innerResponse.StatusCode).Append(' ').Append(innerResponse.ReasonPhrase).Append("\r\n");
                foreach (var header in innerResponse.Headers)
                {
                    answer.Append(header.Key).Append(": ").Append(string.Join(",", header.Value)).Append("\r\n");
                }

                if (innerText.Length > 0)
                {
                    answer.Append("Content-Type: application/json; odata.metadata=minimal\r\n");
                }

                answer.Append("\r\n").Append(innerText).Append("\r\n");
                if (!innerResponse.IsSuccessStatusCode && !continueOnError)
                {
                    outerStatus = innerResponse.StatusCode;
                    break;
                }
            }

            answer.Append("--").Append(responseBoundary).Append("--\r\n");
            var batchResponse = new HttpResponseMessage(outerStatus)
            {
                Content = new StringContent(answer.ToString(), Encoding.UTF8)
            };
            batchResponse.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("multipart/mixed")
            {
                Parameters = { new System.Net.Http.Headers.NameValueHeaderValue("boundary", responseBoundary) }
            };
            return batchResponse;
        });

    /// <summary>The If-Match header a request carried, or null.</summary>
    public static string? IfMatchOf(HttpRequestMessage request)
        => request.Headers.TryGetValues("If-Match", out var values) ? string.Join(",", values) : null;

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
            contentLength,
            IfMatchOf(request)));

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

internal sealed record RecordedRequest(string Method, string Path, string? Body, string? Prefer, long? ContentLength, string? IfMatch = null);
