using System.Text.Json;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// Shared setup for tests against the fake CRM. Every call gets its own org URL because
/// metadata caches and learned gateway behaviour are kept per org.
/// </summary>
internal static class TestCrm
{
    public static (WebApiOrganizationService Service, FakeCrmHandler Crm, CrmWebApiClient Client) Create(string apiVersion = "9.0")
    {
        var url = $"https://crm.test/org{Guid.NewGuid():N}";
        var crm = new FakeCrmHandler(url);
        var client = new CrmWebApiClient(
            new CrmConnectionOptions { Url = url, ApiVersion = apiVersion, UseWindowsAuthentication = false },
            crm);
        return (new WebApiOrganizationService(client), crm, client);
    }

    /// <summary>JSON string literal (quoted and escaped) for embedding a value in a fake response.</summary>
    public static string Quote(string value) => JsonSerializer.Serialize(value);

    /// <summary>Account rows {"accountid": ..., "name": "A{n}"} numbered from <paramref name="from"/>.</summary>
    public static string AccountRows(int from, int count) => string.Join(",",
        Enumerable.Range(from, count).Select(index =>
            $$"""{"accountid":"{{new Guid(index, 0, 0, new byte[8])}}","name":"A{{index}}"}"""));

    /// <summary>The FetchXML a recorded request carried in its fetchXml query parameter.</summary>
    public static string FetchXmlOf(RecordedRequest request)
    {
        var start = request.Path.IndexOf("fetchXml=", StringComparison.Ordinal);
        return start < 0 ? string.Empty : request.Path[(start + "fetchXml=".Length)..];
    }

    public static List<RecordedRequest> FetchRequests(FakeCrmHandler crm)
        => crm.Requests.Where(request => request.Path.Contains("?fetchXml=", StringComparison.Ordinal)).ToList();
}
