using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// Read annotations: which ones are requested, how an org that rejects them falls back (per org),
/// and how lookup entity types are filled when CRM leaves the annotation out.
/// </summary>
public class AnnotationAndLookupTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    [Fact]
    public void Reads_request_formatted_values_lookup_types_and_paging_annotations_by_name()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .OnGet("accounts?fetchXml=", """{"value":[]}""");

        service.RetrieveMultiple(new QueryExpression("account"));

        var prefer = Assert.Single(TestCrm.FetchRequests(crm)).Prefer;
        Assert.Equal(CrmWebApiClient.AllAnnotationsPreference, prefer);
        Assert.Contains("OData.Community.Display.V1.FormattedValue", prefer);
        Assert.Contains("Microsoft.Dynamics.CRM.lookuplogicalname", prefer);
        Assert.Contains("Microsoft.Dynamics.CRM.fetchxmlpagingcookie", prefer);
        Assert.Contains("Microsoft.Dynamics.CRM.morerecords", prefer);
        Assert.DoesNotContain("\"*\"", prefer);
    }

    [Fact]
    public void Org_that_rejects_the_annotation_list_falls_back_to_formatted_values_without_affecting_other_orgs()
    {
        var (serviceA, crmA, clientA) = TestCrm.Create();
        crmA.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .On("GET", "accounts?fetchXml=", (request, _) =>
                FakeCrmHandler.PreferOf(request)?.Contains("lookuplogicalname", StringComparison.Ordinal) == true
                    ? FakeCrmHandler.EmptyOk()
                    : FakeCrmHandler.Json("""{"value":[]}"""));
        var (serviceB, crmB, clientB) = TestCrm.Create();
        crmB.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .OnGet("accounts?fetchXml=", """{"value":[]}""");

        serviceA.RetrieveMultiple(new QueryExpression("account"));
        serviceA.RetrieveMultiple(new QueryExpression("account"));
        serviceB.RetrieveMultiple(new QueryExpression("account"));

        Assert.Equal(AnnotationLevel.FormattedValuesOnly, clientA.ReadAnnotations);
        Assert.Equal(CrmWebApiClient.FormattedValuesPreference, TestCrm.FetchRequests(crmA).Last().Prefer);
        Assert.Equal(AnnotationLevel.All, clientB.ReadAnnotations);
        Assert.Equal(CrmWebApiClient.AllAnnotationsPreference, Assert.Single(TestCrm.FetchRequests(crmB)).Prefer);
    }

    [Fact]
    public void Org_that_rejects_every_annotation_is_read_without_a_prefer_header()
    {
        var (service, crm, client) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .On("GET", "accounts?fetchXml=", (request, _) => FakeCrmHandler.PreferOf(request) is null
                ? FakeCrmHandler.Json("""{"value":[]}""")
                : FakeCrmHandler.EmptyOk());

        service.RetrieveMultiple(new QueryExpression("account"));

        Assert.Equal(AnnotationLevel.None, client.ReadAnnotations);
        Assert.Null(TestCrm.FetchRequests(crm).Last().Prefer);
    }

    [Fact]
    public void A_single_empty_first_response_is_retried_without_lowering_the_annotations()
    {
        var (service, crm, client) = TestCrm.Create();
        var calls = 0;
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"))
            .On("GET", "accounts?fetchXml=", (_, _) => ++calls == 1
                ? FakeCrmHandler.EmptyOk()
                : FakeCrmHandler.Json("""{"value":[]}"""));

        service.RetrieveMultiple(new QueryExpression("account"));

        Assert.Equal(2, calls);
        Assert.Equal(AnnotationLevel.All, client.ReadAnnotations);
    }

    [Fact]
    public void Lookup_entity_type_comes_from_single_target_metadata_when_the_annotation_is_missing()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid", ("contactid", "Uniqueidentifier"), ("new_accountid", "Lookup"))
            .OnGet("Attributes(LogicalName='new_accountid')/Microsoft.Dynamics.CRM.LookupAttributeMetadata?$select=Targets",
                """{"Targets":["account"]}""")
            .OnGet($"contacts({ContactId})",
                $$"""{"contactid":"{{ContactId}}","_new_accountid_value":"{{AccountId}}","_new_accountid_value@OData.Community.Display.V1.FormattedValue":"Contoso"}""");

        var contact = service.Retrieve("contact", ContactId, new ColumnSet("new_accountid"));

        var reference = Assert.IsType<EntityReference>(contact["new_accountid"]);
        Assert.Equal("account", reference.LogicalName);
        Assert.Equal(AccountId, reference.Id);
        Assert.Equal("Contoso", reference.Name);
    }

    [Fact]
    public void Polymorphic_lookup_without_the_annotation_fails_clearly_on_write_without_downloading_metadata()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid", ("contactid", "Uniqueidentifier"), ("parentcustomerid", "Customer"))
            .OnGet("Attributes(LogicalName='parentcustomerid')/Microsoft.Dynamics.CRM.LookupAttributeMetadata?$select=Targets",
                """{"Targets":["account","contact"]}""")
            .OnGet($"contacts({ContactId})",
                $$"""{"contactid":"{{ContactId}}","_parentcustomerid_value":"{{AccountId}}"}""");

        var contact = service.Retrieve("contact", ContactId, new ColumnSet("parentcustomerid"));
        var error = Assert.Throws<InvalidOperationException>(() => service.Update(contact));

        Assert.Equal(string.Empty, Assert.IsType<EntityReference>(contact["parentcustomerid"]).LogicalName);
        Assert.Contains("has no LogicalName", error.Message);
        Assert.DoesNotContain(crm.Requests, request => request.Path.Contains("$metadata", StringComparison.Ordinal));
    }

    [Fact]
    public void Retrieved_lookup_round_trips_through_update_when_the_annotation_is_present()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid")
            .WithEntity("contact", "contacts", "contactid", ("contactid", "Uniqueidentifier"), ("parentcustomerid", "Customer"))
            .OnGet("EntityDefinitions(LogicalName='contact')/ManyToOneRelationships",
                """
                {"value":[
                  {"ReferencingAttribute":"parentcustomerid","ReferencedEntity":"account","ReferencingEntityNavigationPropertyName":"parentcustomerid_account"},
                  {"ReferencingAttribute":"parentcustomerid","ReferencedEntity":"contact","ReferencingEntityNavigationPropertyName":"parentcustomerid_contact"}]}
                """)
            .OnGet($"contacts({ContactId})",
                $$"""{"contactid":"{{ContactId}}","_parentcustomerid_value":"{{AccountId}}","_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account"}""")
            .On("PATCH", $"contacts({ContactId})", (_, _) => FakeCrmHandler.NoContent());

        var contact = service.Retrieve("contact", ContactId, new ColumnSet("parentcustomerid"));
        service.Update(contact);

        var patch = Assert.Single(crm.Requests, request => request.Method == "PATCH");
        Assert.Equal($"{{\"parentcustomerid_account@odata.bind\":\"/accounts({AccountId})\"}}", patch.Body);
    }
}
