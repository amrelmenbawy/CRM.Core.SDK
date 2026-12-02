using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>Gateway workarounds, metadata fallbacks and cancellation in the HTTP layer.</summary>
public class TransportTests
{
    private static readonly Guid ServiceId = Guid.Parse("8b7f2a0e-1c3d-4e5f-9a6b-7c8d9e0f1a2b");
    private static readonly Guid SlotId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static HttpResponseMessage BatchResponse(string innerJson)
    {
        const string boundary = "batchresponse_7f2c";
        var body =
            $"--{boundary}\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n" +
            "\r\n" +
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/json; odata.metadata=minimal\r\n" +
            "OData-Version: 4.0\r\n" +
            "\r\n" +
            innerJson + "\r\n" +
            $"--{boundary}--\r\n";
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/mixed")
        {
            Parameters = { new NameValueHeaderValue("boundary", boundary) }
        };
        return response;
    }

    private static FakeCrmHandler GatewayThatDropsFetchXml(FakeCrmHandler crm)
        => crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("name", "String"))
            .On("GET", "accounts?fetchXml=", (_, _) => FakeCrmHandler.EmptyOk())
            .On("POST", "$batch", (_, _) => BatchResponse($$"""{"value":[{{TestCrm.AccountRows(1, 2)}}]}"""));

    [Fact]
    public void FetchXml_that_comes_back_empty_is_resent_in_a_batch_and_the_org_remembers_it()
    {
        var (service, crm, client) = TestCrm.Create();
        GatewayThatDropsFetchXml(crm);

        var first = service.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") });
        var directReadsAfterFirst = TestCrm.FetchRequests(crm).Count(request => request.Method == "GET");
        var second = service.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") });

        Assert.Equal(new[] { "A1", "A2" }, first.Entities.Select(entity => (string)entity["name"]!).ToArray());
        Assert.Equal(2, second.Entities.Count);
        // Second query goes straight to $batch: no further direct FetchXML GETs.
        Assert.Equal(directReadsAfterFirst, TestCrm.FetchRequests(crm).Count(request => request.Method == "GET"));
        var batches = crm.Requests.Where(request => request.Method == "POST" && request.Path.EndsWith("$batch", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, batches.Count);
        Assert.Contains($"GET {crm.OrgUrl}api/data/v9.0/accounts?fetchXml=", batches[0].Body);
        Assert.Contains($"Prefer: {CrmWebApiClient.AllAnnotationsPreference}\r\n", batches[0].Body);
        // Empty FetchXML answers say nothing about annotations: the org keeps reading them all.
        Assert.Equal(AnnotationLevel.All, client.ReadAnnotations);
    }

    [Fact]
    public void Batch_fallback_learned_by_one_org_does_not_change_another()
    {
        var (dropping, droppingCrm, _) = TestCrm.Create();
        GatewayThatDropsFetchXml(droppingCrm);
        var (healthy, healthyCrm, _) = TestCrm.Create();
        healthyCrm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("name", "String"))
            .OnGet("accounts?fetchXml=", $$"""{"value":[{{TestCrm.AccountRows(1, 1)}}]}""");

        dropping.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") });
        var rows = healthy.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") });

        Assert.Single(rows.Entities);
        Assert.DoesNotContain(healthyCrm.Requests, request => request.Path.Contains("$batch", StringComparison.Ordinal));
    }

    private const string CsdlForTimeSlots = """
        <?xml version="1.0" encoding="utf-8"?>
        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
          <edmx:DataServices>
            <Schema Namespace="Microsoft.Dynamics.CRM" Alias="mscrm" xmlns="http://docs.oasis-open.org/odata/ns/edm">
              <EntityType Name="new_service" BaseType="mscrm.crmbaseentity">
                <NavigationProperty Name="new_primaryslotid" Type="mscrm.new_timeslot" />
                <NavigationProperty Name="new_service_new_timeslot_backup" Type="Collection(mscrm.new_timeslot)" />
                <NavigationProperty Name="new_new_timeslot_new_service" Type="Collection(mscrm.new_timeslot)" />
              </EntityType>
            </Schema>
          </edmx:DataServices>
        </edmx:Edmx>
        """;

    private static FakeCrmHandler ServiceWithoutRelationshipJson(FakeCrmHandler crm)
        => crm.WithEntity("new_service", "new_services", "new_serviceid")
            .WithEntity("new_timeslot", "new_timeslots", "new_timeslotid")
            // No route for .../ManyToManyRelationships: the fake answers 404, as some orgs do.
            .OnGet("$metadata", CsdlForTimeSlots)
            .On("POST", "/$ref", (_, _) => FakeCrmHandler.NoContent());

    [Fact]
    public void Associate_falls_back_to_the_metadata_document_and_picks_the_relationship_by_name()
    {
        var (service, crm, _) = TestCrm.Create();
        ServiceWithoutRelationshipJson(crm);

        service.Associate("new_service", ServiceId, new Relationship("new_new_timeslot_new_service"),
            new EntityReferenceCollection { new EntityReference("new_timeslot", SlotId) });

        Assert.Contains(crm.Requests, request => request.Path.Contains("ManyToManyRelationships", StringComparison.Ordinal));
        Assert.Contains(crm.Requests, request => request.Path.EndsWith("$metadata", StringComparison.Ordinal));
        var post = Assert.Single(crm.Requests, request => request.Method == "POST");
        Assert.Equal($"api/data/v9.0/new_services({ServiceId})/new_new_timeslot_new_service/$ref", post.Path);
    }

    [Fact]
    public void Associate_with_a_relationship_the_metadata_document_lacks_throws()
    {
        var (service, crm, _) = TestCrm.Create();
        ServiceWithoutRelationshipJson(crm);

        var error = Assert.Throws<InvalidOperationException>(() => service.Associate(
            "new_service", ServiceId, new Relationship("new_unknown_relationship"),
            new EntityReferenceCollection { new EntityReference("new_timeslot", SlotId) }));

        Assert.Contains("new_unknown_relationship", error.Message);
        Assert.DoesNotContain(crm.Requests, request => request.Method == "POST");
    }

    [Theory]
    [InlineData("Collection(mscrm.new_timeslot)", true)]
    [InlineData("Collection(Microsoft.Dynamics.CRM.new_timeslot)", true)]
    [InlineData("mscrm.new_timeslot", false)]
    [InlineData("Collection(mscrm.new_timeslotx)", false)]
    [InlineData(null, false)]
    public void IsCollectionOf_matches_collection_types_of_the_target_only(string? edmType, bool expected)
        => Assert.Equal(expected, CrmWebApiClient.IsCollectionOf(edmType, "new_timeslot"));

    [Fact]
    public async Task Cancelled_token_stops_the_call_before_it_reaches_crm()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RetrieveAsync("account", ServiceId, new ColumnSet(true), cancellation.Token));
        Assert.Empty(crm.Requests);
    }

    [Fact]
    public async Task Cancelling_while_reading_pages_stops_before_the_next_page()
    {
        var (_, crm, client) = TestCrm.Create();
        using var cancellation = new CancellationTokenSource();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("name", "String"))
            .On("GET", "accounts?fetchXml=", (_, _) =>
            {
                cancellation.Cancel();
                return FakeCrmHandler.Json(
                    $$"""
                    {"value":[{{TestCrm.AccountRows(1, 2)}}],
                     "@Microsoft.Dynamics.CRM.morerecords":true,
                     "@Microsoft.Dynamics.CRM.fetchxmlpagingcookie":{{TestCrm.Quote(FakeCrmHandler.PagingCookieAnnotation("<cookie page=\"1\" />", 2))}}}
                    """);
            });

        // The client's read-all helper loops over pages; cancellation must stop it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RetrieveMultipleAsync(
            "account", "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>", cancellation.Token));
        Assert.Single(TestCrm.FetchRequests(crm));
    }
}
