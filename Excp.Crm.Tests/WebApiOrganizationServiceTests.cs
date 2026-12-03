using System.Net;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// Mapping tests: recorded Web API JSON → SDK-shaped values, and SDK calls → the exact Web API
/// requests. A fake HTTP handler stands in for CRM; each test uses its own org URL because
/// metadata caches are keyed per org.
/// </summary>
public class WebApiOrganizationServiceTests
{
    private static readonly Guid ServiceId = Guid.Parse("8b7f2a0e-1c3d-4e5f-9a6b-7c8d9e0f1a2b");
    private static readonly Guid SlotA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid SlotB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static (WebApiOrganizationService Service, FakeCrmHandler Crm) Create(string apiVersion = "9.0")
    {
        var url = $"https://crm.test/org{Guid.NewGuid():N}";
        var crm = new FakeCrmHandler(url);
        var client = new CrmWebApiClient(
            new CrmConnectionOptions { Url = url, ApiVersion = apiVersion, UseWindowsAuthentication = false },
            crm);
        return (new WebApiOrganizationService(client), crm);
    }

    private static void AddServiceAndTimeSlot(FakeCrmHandler crm)
    {
        crm.WithEntity("new_service", "new_services", "new_serviceid", ("new_serviceid", "Uniqueidentifier"), ("new_name", "String"))
            .WithEntity("new_timeslot", "new_timeslots", "new_timeslotid", ("new_timeslotid", "Uniqueidentifier"))
            .OnGet("EntityDefinitions(LogicalName='new_service')/ManyToManyRelationships",
                """
                {"value":[{"SchemaName":"new_new_timeslot_new_service",
                  "Entity1LogicalName":"new_timeslot","Entity2LogicalName":"new_service",
                  "Entity1NavigationPropertyName":"new_new_timeslot_new_service",
                  "Entity2NavigationPropertyName":"new_new_timeslot_new_service"}]}
                """);
    }

    [Fact]
    public void RetrieveMultiple_maps_web_api_json_to_sdk_values()
    {
        var (service, crm) = Create();
        crm.WithEntity("new_timeslot", "new_timeslots", "new_timeslotid",
                ("new_timeslotid", "Uniqueidentifier"), ("new_displaynameen", "String"), ("new_shift", "Picklist"),
                ("new_hours", "Decimal"), ("new_price", "Money"), ("new_serviceid", "Lookup"), ("createdon", "DateTime"))
            .OnGet("new_timeslots?fetchXml=",
                $$"""
                {"value":[{
                  "new_timeslotid":"{{SlotA}}",
                  "new_displaynameen":"Morning 4h",
                  "new_shift":1,
                  "new_shift@OData.Community.Display.V1.FormattedValue":"Morning",
                  "new_hours":4.5,
                  "new_price":150.25,
                  "_new_serviceid_value":"{{ServiceId}}",
                  "_new_serviceid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"new_service",
                  "_new_serviceid_value@OData.Community.Display.V1.FormattedValue":"Cleaning",
                  "createdon":"2026-11-01T08:30:00Z"
                }]}
                """);
        var query = new QueryExpression("new_timeslot")
        {
            ColumnSet = new ColumnSet("new_displaynameen", "new_shift", "new_hours", "new_price", "new_serviceid", "createdon")
        };

        var entity = Assert.Single(service.RetrieveMultiple(query).Entities);

        Assert.Equal(SlotA, entity.Id);
        Assert.Equal("new_timeslot", entity.LogicalName);
        Assert.Equal("Morning 4h", entity["new_displaynameen"]);
        Assert.Equal(1, Assert.IsType<OptionSetValue>(entity["new_shift"]).Value);
        Assert.Equal("Morning", entity.FormattedValues["new_shift"]);
        Assert.Equal(4.5m, entity["new_hours"]);
        Assert.Equal(150.25m, Assert.IsType<Money>(entity["new_price"]).Value);
        var service1 = Assert.IsType<EntityReference>(entity["new_serviceid"]);
        Assert.Equal("new_service", service1.LogicalName);
        Assert.Equal(ServiceId, service1.Id);
        Assert.Equal("Cleaning", service1.Name);
        Assert.Equal(new DateTime(2026, 11, 1, 8, 30, 0, DateTimeKind.Utc), entity["createdon"]);

        var fetch = Assert.Single(crm.Requests, request => request.Path.Contains("?fetchXml=", StringComparison.Ordinal));
        // Unpaged query: one request without paging attributes; CRM returns its default page (SDK behaviour).
        Assert.StartsWith("api/data/v9.0/new_timeslots?fetchXml=<fetch mapping=\"logical\">", fetch.Path);
        Assert.Contains("OData.Community.Display.V1.FormattedValue", fetch.Prefer);
    }

    [Fact]
    public void RetrieveMultiple_on_intersect_entity_returns_guid_ids_like_the_sdk()
    {
        var (service, crm) = Create();
        crm.WithEntity("new_new_timeslot_new_service", "new_new_timeslot_new_serviceset", "new_new_timeslot_new_serviceid",
                ("new_new_timeslot_new_serviceid", "Uniqueidentifier"), ("new_timeslotid", "Uniqueidentifier"),
                ("new_serviceid", "Uniqueidentifier"))
            .OnGet("new_new_timeslot_new_serviceset?fetchXml=",
                $$"""
                {"value":[
                  {"new_new_timeslot_new_serviceid":"11111111-0000-0000-0000-000000000001","new_timeslotid":"{{SlotA}}"},
                  {"new_new_timeslot_new_serviceid":"11111111-0000-0000-0000-000000000002","new_timeslotid":"{{SlotB}}"}
                ]}
                """);

        // Same code as legacy AddTimeSlot.aspx.cs GetTimeSlotIDsByServiceId.
        var query = new QueryExpression("new_new_timeslot_new_service") { ColumnSet = new ColumnSet("new_timeslotid") };
        query.Criteria.AddCondition("new_serviceid", ConditionOperator.Equal, ServiceId.ToString());
        var ids = service.RetrieveMultiple(query).Entities.Select(t => t.Attributes["new_timeslotid"]!.ToString()).ToList();

        Assert.Equal(new[] { SlotA.ToString(), SlotB.ToString() }, ids);
    }

    [Fact]
    public void Associate_posts_one_ref_per_related_record()
    {
        var (service, crm) = Create();
        AddServiceAndTimeSlot(crm);
        crm.On("POST", "/$ref", (_, _) => FakeCrmHandler.NoContent());

        service.Associate("new_service", ServiceId, new Relationship("new_new_timeslot_new_service"),
            new EntityReferenceCollection { new EntityReference("new_timeslot", SlotA), new EntityReference("new_timeslot", SlotB) });

        var posts = crm.Requests.Where(request => request.Method == "POST").ToList();
        Assert.Equal(2, posts.Count);
        Assert.All(posts, post => Assert.Equal(
            $"api/data/v9.0/new_services({ServiceId})/new_new_timeslot_new_service/$ref", post.Path));
        Assert.Contains($"\"@odata.id\":\"{crm.OrgUrl}api/data/v9.0/new_timeslots({SlotA})\"", posts[0].Body);
        Assert.Contains($"\"@odata.id\":\"{crm.OrgUrl}api/data/v9.0/new_timeslots({SlotB})\"", posts[1].Body);
        // A known Content-Length (not a chunked body) survives the Windows-authentication handshake.
        Assert.All(posts, post => Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(post.Body!), post.ContentLength));
    }

    [Fact]
    public void Associate_retries_with_a_relative_reference_when_crm_cannot_resolve_the_absolute_one()
    {
        var (service, crm) = Create();
        AddServiceAndTimeSlot(crm);
        crm.On("POST", "/$ref", (_, body) => body!.Contains("https://", StringComparison.Ordinal)
            ? FakeCrmHandler.Json("""{"error":{"code":"0x80048466","message":"EntityRefererence link cannot be null"}}""", HttpStatusCode.BadRequest)
            : FakeCrmHandler.NoContent());

        service.Associate("new_service", ServiceId, new Relationship("new_new_timeslot_new_service"),
            new EntityReferenceCollection { new EntityReference("new_timeslot", SlotA) });

        var posts = crm.Requests.Where(request => request.Method == "POST").ToList();
        Assert.Equal(2, posts.Count);
        Assert.Contains($"\"@odata.id\":\"new_timeslots({SlotA})\"", posts[1].Body);
    }

    [Fact]
    public void Disassociate_deletes_each_ref_by_id()
    {
        var (service, crm) = Create();
        AddServiceAndTimeSlot(crm);
        crm.On("DELETE", "/$ref?$id=", (_, _) => FakeCrmHandler.NoContent());

        service.Disassociate("new_service", ServiceId, new Relationship("new_new_timeslot_new_service"),
            new EntityReferenceCollection { new EntityReference("new_timeslot", SlotA) });

        var delete = Assert.Single(crm.Requests, request => request.Method == "DELETE");
        Assert.Equal(
            $"api/data/v9.0/new_services({ServiceId})/new_new_timeslot_new_service/$ref" +
            $"?$id={crm.OrgUrl}api/data/v9.0/new_timeslots({SlotA})",
            delete.Path);
    }

    [Fact]
    public void Create_binds_lookups_and_flattens_option_sets_and_money()
    {
        var (service, crm) = Create();
        var newId = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
        crm.WithEntity("new_service", "new_services", "new_serviceid")
            .WithEntity("new_timeslot", "new_timeslots", "new_timeslotid",
                ("new_timeslotid", "Uniqueidentifier"), ("new_name", "String"), ("new_shift", "Picklist"),
                ("new_price", "Money"), ("new_serviceid", "Lookup"))
            .OnGet("EntityDefinitions(LogicalName='new_timeslot')/ManyToOneRelationships",
                """
                {"value":[{"SchemaName":"new_service_new_timeslot","ReferencingAttribute":"new_serviceid",
                  "ReferencedEntity":"new_service","ReferencingEntityNavigationPropertyName":"new_serviceid"}]}
                """)
            .On("POST", "api/data/v9.0/new_timeslots", (_, _) =>
            {
                var response = FakeCrmHandler.NoContent();
                response.Headers.Add("OData-EntityId", $"{crm.OrgUrl}api/data/v9.0/new_timeslots({newId})");
                return response;
            });

        var entity = new Entity("new_timeslot")
        {
            ["new_name"] = "Evening 8h",
            ["new_shift"] = new OptionSetValue(2),
            ["new_price"] = new Money(10.5m),
            ["new_serviceid"] = new EntityReference("new_service", ServiceId)
        };

        var id = service.Create(entity);

        Assert.Equal(newId, id);
        var post = Assert.Single(crm.Requests, request => request.Method == "POST");
        Assert.Contains("\"new_name\":\"Evening 8h\"", post.Body);
        Assert.Contains("\"new_shift\":2", post.Body);
        Assert.Contains("\"new_price\":10.5", post.Body);
        Assert.Contains($"\"new_serviceid@odata.bind\":\"/new_services({ServiceId})\"", post.Body);
        Assert.NotNull(post.ContentLength);
    }

    [Fact]
    public void Iis_html_error_page_is_reduced_to_its_title()
    {
        var (service, crm) = Create();
        crm.On("GET", "EntityDefinitions(LogicalName='account')",
            "<!DOCTYPE html><html><head><title>IIS 10.0 Detailed Error - 401.1 - Unauthorized</title><style>body{}</style></head><body>...</body></html>",
            HttpStatusCode.Unauthorized);

        var error = Assert.Throws<HttpRequestException>(() => service.RetrieveMultiple(new QueryExpression("account")));

        Assert.EndsWith("IIS 10.0 Detailed Error - 401.1 - Unauthorized", error.Message);
    }

    [Fact]
    public void Configured_api_version_is_used_in_every_url()
    {
        var (service, crm) = Create("8.2");
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .OnGet("accounts?fetchXml=", """{"value":[]}""");

        service.RetrieveMultiple(new QueryExpression("account"));

        Assert.NotEmpty(crm.Requests);
        Assert.All(crm.Requests, request => Assert.StartsWith("api/data/v8.2/", request.Path));
    }

    [Fact]
    public void TopCount_query_is_sent_without_paging_attributes()
    {
        var (service, crm) = Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .OnGet("accounts?fetchXml=", """{"value":[]}""");

        service.RetrieveMultiple(new QueryExpression("account") { TopCount = 5 });

        var fetch = Assert.Single(crm.Requests, request => request.Path.Contains("?fetchXml=", StringComparison.Ordinal));
        Assert.Contains("top=\"5\"", fetch.Path);
        Assert.DoesNotContain("page=", fetch.Path);
    }

    [Fact]
    public void Execute_WhoAmI_returns_typed_response()
    {
        var (service, crm) = Create();
        var userId = Guid.NewGuid();
        crm.OnGet("api/data/v9.0/WhoAmI",
            $$"""{"UserId":"{{userId}}","BusinessUnitId":"{{Guid.NewGuid()}}","OrganizationId":"{{Guid.NewGuid()}}"}""");

        var response = Assert.IsType<WhoAmIResponse>(service.Execute(new WhoAmIRequest()));

        Assert.Equal(userId, response.UserId);
    }

    [Fact]
    public void Crm_error_surfaces_as_fault_exception_with_crm_message_and_code()
    {
        var (service, crm) = Create();
        crm.WithEntity("account", "accounts", "accountid")
            .On("GET", "accounts?fetchXml=",
                """{"error":{"code":"0x80040217","message":"account With Id = 1 Does Not Exist"}}""",
                HttpStatusCode.NotFound);

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.RetrieveMultiple(new QueryExpression("account")));

        Assert.Contains("Does Not Exist", error.Message);
        Assert.Equal("account With Id = 1 Does Not Exist", error.Detail.Message);
        Assert.Equal(unchecked((int)0x80040217), error.Detail.ErrorCode);
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }
}
