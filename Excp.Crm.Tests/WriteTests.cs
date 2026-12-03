using System.Net;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Tests;

/// <summary>
/// Retrieve / Update / Delete request shapes, clearing lookups, date-only columns, write errors
/// and values the Web API layer refuses to write.
/// </summary>
public class WriteTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    private static FakeCrmHandler AddContact(FakeCrmHandler crm)
        => crm.WithEntity("account", "accounts", "accountid")
            .WithEntity("contact", "contacts", "contactid",
                ("contactid", "Uniqueidentifier"), ("fullname", "String"), ("parentcustomerid", "Customer"),
                ("new_visitdate", "DateTime"), ("new_passportno", "String"), ("to", "PartyList"))
            .OnGet("EntityDefinitions(LogicalName='contact')/ManyToOneRelationships",
                """
                {"value":[
                  {"ReferencingAttribute":"parentcustomerid","ReferencedEntity":"account","ReferencingEntityNavigationPropertyName":"parentcustomerid_account"},
                  {"ReferencingAttribute":"parentcustomerid","ReferencedEntity":"contact","ReferencingEntityNavigationPropertyName":"parentcustomerid_contact"}]}
                """);

    [Fact]
    public void Retrieve_selects_lookups_by_their_value_property()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).OnGet($"contacts({ContactId})", $$"""{"contactid":"{{ContactId}}","fullname":"Yara"}""");

        var contact = service.Retrieve("contact", ContactId, new ColumnSet("fullname", "parentcustomerid"));

        var get = Assert.Single(crm.Requests, request => request.Path.Contains($"contacts({ContactId})", StringComparison.Ordinal));
        Assert.Equal($"api/data/v9.0/contacts({ContactId})?$select=contactid,fullname,_parentcustomerid_value", get.Path);
        Assert.Equal("Yara", contact["fullname"]);
        Assert.Equal(ContactId, contact.Id);
    }

    [Fact]
    public void Retrieve_with_all_columns_sends_no_select()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).OnGet($"contacts({ContactId})", $$"""{"contactid":"{{ContactId}}"}""");

        service.Retrieve("contact", ContactId, new ColumnSet(true));

        Assert.Single(crm.Requests, request => request.Path == $"api/data/v9.0/contacts({ContactId})");
    }

    [Fact]
    public void Update_patches_the_record_without_read_preferences()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        service.Update(new Entity("contact", ContactId) { ["contactid"] = ContactId, ["fullname"] = "Yara Ali" });

        var patch = Assert.Single(crm.Requests, request => request.Method == "PATCH");
        Assert.Equal($"api/data/v9.0/contacts({ContactId})", patch.Path);
        Assert.Equal("{\"fullname\":\"Yara Ali\"}", patch.Body);
        Assert.Null(patch.Prefer);
    }

    [Fact]
    public void Delete_sends_delete_to_the_record()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("DELETE", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        service.Delete("contact", ContactId);

        Assert.Equal($"api/data/v9.0/contacts({ContactId})", Assert.Single(crm.Requests, request => request.Method == "DELETE").Path);
    }

    [Fact]
    public void Setting_a_lookup_to_null_removes_the_reference_for_its_current_target()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm)
            .On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent())
            .OnGet($"contacts({ContactId})?$select=_parentcustomerid_value",
                $$"""{"_parentcustomerid_value":"{{AccountId}}","_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account"}""")
            .On("DELETE", "/$ref", (_, _) => FakeCrmHandler.NoContent());

        service.Update(new Entity("contact", ContactId) { ["fullname"] = "Yara", ["parentcustomerid"] = null });

        Assert.Equal("{\"fullname\":\"Yara\"}", Assert.Single(crm.Requests, request => request.Method == "PATCH").Body);
        var delete = Assert.Single(crm.Requests, request => request.Method == "DELETE");
        Assert.Equal($"api/data/v9.0/contacts({ContactId})/parentcustomerid_account/$ref", delete.Path);
    }

    [Fact]
    public void Clearing_an_empty_lookup_sends_nothing_further()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).OnGet($"contacts({ContactId})?$select=_parentcustomerid_value", """{"_parentcustomerid_value":null}""");

        service.Update(new Entity("contact", ContactId) { ["parentcustomerid"] = null });

        Assert.DoesNotContain(crm.Requests, request => request.Method is "PATCH" or "DELETE");
    }

    [Fact]
    public void Null_lookup_on_create_is_left_out_of_the_payload()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("POST", "api/data/v9.0/contacts", (_, _) =>
        {
            var response = FakeCrmHandler.NoContent();
            response.Headers.Add("OData-EntityId", $"https://crm.test/x/api/data/v9.0/contacts({ContactId})");
            return response;
        });

        service.Create(new Entity("contact") { ["fullname"] = "Yara", ["parentcustomerid"] = null });

        Assert.Equal("{\"fullname\":\"Yara\"}", Assert.Single(crm.Requests, request => request.Method == "POST").Body);
    }

    [Fact]
    public void Null_non_lookup_column_is_written_as_null()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        service.Update(new Entity("contact", ContactId) { ["fullname"] = null });

        Assert.Equal("{\"fullname\":null}", Assert.Single(crm.Requests, request => request.Method == "PATCH").Body);
    }

    [Fact]
    public void Activity_party_list_is_refused_with_a_clear_message()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm);
        var party = new Entity("activityparty") { ["partyid"] = new EntityReference("contact", ContactId) };

        var error = Assert.Throws<NotSupportedException>(() =>
            service.Update(new Entity("contact", ContactId) { ["to"] = new EntityCollection { Entities = { party } } }));

        Assert.Contains("activity party", error.Message);
        Assert.DoesNotContain(crm.Requests, request => request.Method == "PATCH");
    }

    [Fact]
    public void Aliased_value_is_refused_on_write()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm);

        Assert.Throws<InvalidOperationException>(() => service.Update(new Entity("contact", ContactId)
        {
            ["acc.name"] = new AliasedValue("account", "name", "Contoso")
        }));
    }

    [Theory]
    [InlineData("{\"Format\":\"DateOnly\",\"DateTimeBehavior\":{\"Value\":\"DateOnly\"}}", "2026-01-15")]
    [InlineData("{\"Format\":\"DateOnly\",\"DateTimeBehavior\":{\"Value\":\"UserLocal\"}}", "2026-01-15T21:30:00Z")]
    [InlineData("{\"Format\":\"DateAndTime\",\"DateTimeBehavior\":{\"Value\":\"TimeZoneIndependent\"}}", "2026-01-15T21:30:00Z")]
    public void Date_columns_are_written_by_their_behavior_not_their_format(string metadata, string expected)
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm)
            .OnGet("Attributes(LogicalName='new_visitdate')/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata", metadata)
            .On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        service.Update(new Entity("contact", ContactId)
        {
            ["new_visitdate"] = new DateTime(2026, 1, 15, 21, 30, 0, DateTimeKind.Utc)
        });

        Assert.Equal($"{{\"new_visitdate\":\"{expected}\"}}", Assert.Single(crm.Requests, request => request.Method == "PATCH").Body);
    }

    [Fact]
    public void Date_only_format_is_used_when_the_behavior_cannot_be_read()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm)
            .On("GET", "DateTimeAttributeMetadata?$select=Format,DateTimeBehavior",
                """{"error":{"code":"0x0","message":"Could not find a property named 'DateTimeBehavior'"}}""",
                HttpStatusCode.BadRequest)
            .OnGet("DateTimeAttributeMetadata?$select=Format", """{"Format":"DateOnly"}""")
            .On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        service.Update(new Entity("contact", ContactId) { ["new_visitdate"] = new DateTime(2026, 1, 15) });

        Assert.Equal("{\"new_visitdate\":\"2026-01-15\"}", Assert.Single(crm.Requests, request => request.Method == "PATCH").Body);
    }

    [Fact]
    public void Failed_update_names_the_columns_but_never_their_values()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("PATCH", $"contacts({ContactId})",
            """{"error":{"code":"0x80040265","message":"A plug-in rejected the update"}}""",
            HttpStatusCode.BadRequest);

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
            service.Update(new Entity("contact", ContactId) { ["new_passportno"] = "P1234567" }));

        Assert.Contains("new_passportno", error.Message);
        Assert.Contains("A plug-in rejected the update", error.Message);
        Assert.DoesNotContain("P1234567", error.Message);
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        // The fault itself carries CRM's text only, never the payload.
        Assert.Equal("A plug-in rejected the update", error.Detail.Message);
        Assert.Equal(unchecked((int)0x80040265), error.Detail.ErrorCode);
    }

    [Fact]
    public void Failed_create_never_includes_values_either()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContact(crm).On("POST", "api/data/v9.0/contacts",
            """{"error":{"code":"0x80040265","message":"Duplicate"}}""",
            HttpStatusCode.BadRequest);

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
            service.Create(new Entity("contact") { ["new_passportno"] = "P7654321" }));

        Assert.Contains("new_passportno", error.Message);
        Assert.DoesNotContain("P7654321", error.Message);
    }
}
