using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// Paging: PageInfo and caller-paged FetchXML return one page with MoreRecords and the paging
/// cookie (SDK semantics); unpaged queries read every page. All against the fake CRM.
/// </summary>
public class PagingTests
{
    private const string Cookie = "<cookie page=\"1\"><accountid last=\"{A2}\" first=\"{A1}\" /></cookie>";

    private static FakeCrmHandler AddAccount(FakeCrmHandler crm)
        => crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("name", "String"));

    private static string Page(string rows, bool? more, string? cookieAnnotation = null)
    {
        var annotations = (more is null ? string.Empty : $",\"@Microsoft.Dynamics.CRM.morerecords\":{(more.Value ? "true" : "false")}")
            + (cookieAnnotation is null ? string.Empty : $",\"@Microsoft.Dynamics.CRM.fetchxmlpagingcookie\":{TestCrm.Quote(cookieAnnotation)}");
        return $"{{\"value\":[{rows}]{annotations}}}";
    }

    [Fact]
    public void PageInfo_requests_exactly_one_page_and_returns_more_records_and_the_cookie()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=",
            Page(TestCrm.AccountRows(1, 2), more: true, FakeCrmHandler.PagingCookieAnnotation(Cookie, 2)));
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
        query.PageInfo.Count = 2;
        query.PageInfo.PageNumber = 1;

        var result = service.RetrieveMultiple(query);

        var fetch = TestCrm.FetchXmlOf(Assert.Single(TestCrm.FetchRequests(crm)));
        Assert.Contains("page=\"1\"", fetch);
        Assert.Contains("count=\"2\"", fetch);
        Assert.DoesNotContain("top=", fetch);
        Assert.Equal(2, result.Entities.Count);
        Assert.True(result.MoreRecords);
        Assert.Equal(Cookie, result.PagingCookie);
        Assert.Equal("account", result.EntityName);
    }

    [Fact]
    public void Sdk_style_paging_loop_reads_every_page_using_the_cookie()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).On("GET", "accounts?fetchXml=", (request, _) =>
        {
            var fetch = Uri.UnescapeDataString(request.RequestUri!.Query);
            return fetch.Contains("page=\"1\"", StringComparison.Ordinal)
                ? FakeCrmHandler.Json(Page(TestCrm.AccountRows(1, 2), more: true, FakeCrmHandler.PagingCookieAnnotation(Cookie, 2)))
                : FakeCrmHandler.Json(Page(TestCrm.AccountRows(3, 1), more: false));
        });
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
        query.PageInfo.Count = 2;
        query.PageInfo.PageNumber = 1;
        var all = new List<Entity>();

        // The usual Microsoft SDK paging loop, unchanged.
        while (true)
        {
            var page = service.RetrieveMultiple(query);
            all.AddRange(page.Entities);
            if (!page.MoreRecords)
            {
                break;
            }

            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = page.PagingCookie;
        }

        Assert.Equal(new[] { "A1", "A2", "A3" }, all.Select(entity => (string)entity["name"]!).ToArray());
        var second = TestCrm.FetchXmlOf(TestCrm.FetchRequests(crm)[1]);
        Assert.Contains("page=\"2\"", second);
        Assert.Contains("paging-cookie=\"&lt;cookie page=&quot;1&quot;&gt;", second);
    }

    [Fact]
    public void Unpaged_query_follows_the_paging_cookie_across_pages()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).On("GET", "accounts?fetchXml=", (request, _) =>
            Uri.UnescapeDataString(request.RequestUri!.Query).Contains("paging-cookie", StringComparison.Ordinal)
                ? FakeCrmHandler.Json(Page(TestCrm.AccountRows(3, 1), more: false))
                : FakeCrmHandler.Json(Page(TestCrm.AccountRows(1, 2), more: true, FakeCrmHandler.PagingCookieAnnotation(Cookie, 2))));

        var result = service.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") });

        Assert.Equal(3, result.Entities.Count);
        Assert.Equal(2, TestCrm.FetchRequests(crm).Count);
        Assert.False(result.MoreRecords);
    }

    [Fact]
    public async Task Full_page_without_a_morerecords_annotation_is_followed_by_page_number()
    {
        // Older versions, or a gateway that only accepts formatted values, return no paging
        // annotations. A full page must not end the read silently.
        var (_, crm, client) = TestCrm.Create();
        AddAccount(crm).On("GET", "accounts?fetchXml=", (request, _) =>
            Uri.UnescapeDataString(request.RequestUri!.Query).Contains("page=\"1\"", StringComparison.Ordinal)
                ? FakeCrmHandler.Json(Page(TestCrm.AccountRows(1, 2), more: null))
                : FakeCrmHandler.Json(Page(TestCrm.AccountRows(3, 1), more: null)));

        var rows = await client.FetchXmlAsync(
            "account",
            (page, cookie) => $"<fetch count=\"2\" page=\"{page}\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>",
            CancellationToken.None);

        Assert.Equal(3, rows.Count);
        var fetches = TestCrm.FetchRequests(crm);
        Assert.Equal(2, fetches.Count);
        Assert.DoesNotContain("paging-cookie", TestCrm.FetchXmlOf(fetches[1]));
    }

    [Fact]
    public void Caller_paged_FetchExpression_is_sent_as_written()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=", Page(TestCrm.AccountRows(21, 10), more: true));

        var result = service.RetrieveMultiple(new FetchExpression(
            "<fetch page=\"3\" count=\"10\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>"));

        var fetch = TestCrm.FetchXmlOf(Assert.Single(TestCrm.FetchRequests(crm)));
        Assert.Contains("page=\"3\"", fetch);
        Assert.Contains("count=\"10\"", fetch);
        Assert.Equal(10, result.Entities.Count);
        Assert.True(result.MoreRecords);
    }

    [Fact]
    public void FetchExpression_with_count_only_returns_one_page()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=",
            Page(TestCrm.AccountRows(1, 2), more: true, FakeCrmHandler.PagingCookieAnnotation(Cookie, 2)));

        var result = service.RetrieveMultiple(new FetchExpression(
            "<fetch count=\"2\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>"));

        Assert.Single(TestCrm.FetchRequests(crm));
        Assert.Equal(2, result.Entities.Count);
        Assert.True(result.MoreRecords);
        Assert.Equal(Cookie, result.PagingCookie);
    }

    [Fact]
    public void Unpaged_FetchExpression_reads_every_page()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).On("GET", "accounts?fetchXml=", (request, _) =>
            Uri.UnescapeDataString(request.RequestUri!.Query).Contains("page=\"1\"", StringComparison.Ordinal)
                ? FakeCrmHandler.Json(Page(TestCrm.AccountRows(1, 2), more: true, FakeCrmHandler.PagingCookieAnnotation(Cookie, 2)))
                : FakeCrmHandler.Json(Page(TestCrm.AccountRows(3, 2), more: false)));

        var result = service.RetrieveMultiple(new FetchExpression(
            "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>"));

        Assert.Equal(4, result.Entities.Count);
        Assert.False(result.MoreRecords);
    }

    [Fact]
    public void Top_query_is_read_once_even_when_the_page_is_full()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=", Page(TestCrm.AccountRows(1, 2), more: null));

        var result = service.RetrieveMultiple(new QueryExpression("account") { TopCount = 2 });

        Assert.Single(TestCrm.FetchRequests(crm));
        Assert.False(result.MoreRecords);
    }

    [Fact]
    public void Aggregate_query_is_read_once()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=", """{"value":[{"total":7}]}""");

        var result = service.RetrieveMultiple(new FetchExpression(
            "<fetch aggregate=\"true\"><entity name=\"account\"><attribute name=\"accountid\" alias=\"total\" aggregate=\"count\" /></entity></fetch>"));

        Assert.Single(TestCrm.FetchRequests(crm));
        Assert.False(result.MoreRecords);
    }

    [Fact]
    public void Empty_page_ends_an_unpaged_read()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccount(crm).OnGet("accounts?fetchXml=", Page(string.Empty, more: true));

        var result = service.RetrieveMultiple(new QueryExpression("account"));

        Assert.Empty(result.Entities);
        Assert.Single(TestCrm.FetchRequests(crm));
    }

    [Fact]
    public void PageInfo_is_never_null_and_count_zero_means_no_paging()
    {
        var query = new QueryExpression("account");

        query.PageInfo.PageNumber = 1;

        Assert.NotNull(query.PageInfo);
        Assert.Equal(0, query.PageInfo.Count);
        Assert.DoesNotContain("page=", FetchXmlBuilder.Build(query));
        Assert.NotNull(new QueryByAttribute("account").PageInfo);
    }
}
