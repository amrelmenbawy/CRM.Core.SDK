using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// FetchXML result columns → SDK values: link-entity columns in both naming styles, aliased and
/// aggregate columns, and numbers that do not fit the declared type.
/// </summary>
public class ResultMappingTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("e0000000-0000-0000-0000-000000000001");

    private static (WebApiOrganizationService Service, FakeCrmHandler Crm) ContactWithAccount(string recordJson)
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid", ("contactid", "Uniqueidentifier"), ("fullname", "String"))
            .WithEntity("account", "accounts", "accountid",
                ("accountid", "Uniqueidentifier"), ("name", "String"), ("revenue", "Money"), ("primarycontactid", "Lookup"))
            .OnGet("contacts?fetchXml=", $"{{\"value\":[{recordJson}]}}");
        return (service, crm);
    }

    private static QueryExpression ContactWithAccountLink(params string[] accountColumns)
    {
        var query = new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname") };
        var link = query.AddLink("account", "parentcustomerid", "accountid");
        link.EntityAlias = "acc";
        link.Columns = new ColumnSet(accountColumns);
        return query;
    }

    [Theory]
    [InlineData("acc_x002e_")] // CRM v8.x encodes the dot (documented for the v8.2 Web API).
    [InlineData("acc.")]
    public void Link_entity_columns_map_to_aliased_values_in_either_naming_style(string prefix)
    {
        var (service, _) = ContactWithAccount(
            $$"""
            {"contactid":"{{ContactId}}","fullname":"Yara",
             "{{prefix}}name":"Contoso",
             "{{prefix}}revenue":1500.5,
             "{{prefix}}revenue@OData.Community.Display.V1.FormattedValue":"$1,500.50"}
            """);

        var entity = Assert.Single(service.RetrieveMultiple(ContactWithAccountLink("name", "revenue")).Entities);

        var name = Assert.IsType<AliasedValue>(entity["acc.name"]);
        Assert.Equal("account", name.EntityLogicalName);
        Assert.Equal("name", name.AttributeLogicalName);
        Assert.Equal("Contoso", name.Value);
        Assert.Equal(1500.5m, Assert.IsType<Money>(Assert.IsType<AliasedValue>(entity["acc.revenue"]).Value).Value);
        Assert.Equal("$1,500.50", entity.FormattedValues["acc.revenue"]);
        Assert.False(entity.Contains("acc_x002e_name"));
    }

    [Fact]
    public void Link_entity_lookup_maps_to_an_aliased_entity_reference()
    {
        var (service, _) = ContactWithAccount(
            $$"""
            {"contactid":"{{ContactId}}",
             "acc.primarycontactid":"{{ContactId}}",
             "acc.primarycontactid@Microsoft.Dynamics.CRM.lookuplogicalname":"contact",
             "acc.primarycontactid@OData.Community.Display.V1.FormattedValue":"Yara"}
            """);

        var entity = Assert.Single(service.RetrieveMultiple(ContactWithAccountLink("primarycontactid")).Entities);

        var aliased = Assert.IsType<AliasedValue>(entity["acc.primarycontactid"]);
        var reference = Assert.IsType<EntityReference>(aliased.Value);
        Assert.Equal("contact", reference.LogicalName);
        Assert.Equal(ContactId, reference.Id);
        Assert.Equal("Yara", reference.Name);
    }

    [Fact]
    public void Aggregate_columns_map_to_aliased_values_with_sdk_types()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("revenue", "Money"))
            .OnGet("accounts?fetchXml=", """{"value":[{"total":3,"sumrevenue":300.5,"avgrevenue":100.25}]}""");

        var entity = Assert.Single(service.RetrieveMultiple(new FetchExpression(
            "<fetch aggregate=\"true\"><entity name=\"account\">" +
            "<attribute name=\"accountid\" alias=\"total\" aggregate=\"count\" />" +
            "<attribute name=\"revenue\" alias=\"sumrevenue\" aggregate=\"sum\" />" +
            "<attribute name=\"revenue\" alias=\"avgrevenue\" aggregate=\"avg\" />" +
            "</entity></fetch>")).Entities);

        var total = Assert.IsType<AliasedValue>(entity["total"]);
        Assert.Equal("account", total.EntityLogicalName);
        Assert.Equal("accountid", total.AttributeLogicalName);
        Assert.Equal(3, total.Value);
        Assert.Equal(300.5m, Assert.IsType<Money>(Assert.IsType<AliasedValue>(entity["sumrevenue"]).Value).Value);
        Assert.Equal(100.25m, Assert.IsType<Money>(Assert.IsType<AliasedValue>(entity["avgrevenue"]).Value).Value);
        Assert.Equal(3, entity.GetAttributeValue<AliasedValue>("total")!.Value);
    }

    [Fact]
    public void Grouped_lookup_and_date_grouping_map_to_aliased_values()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid",
                ("accountid", "Uniqueidentifier"), ("ownerid", "Owner"), ("createdon", "DateTime"))
            .OnGet("accounts?fetchXml=",
                $$"""
                {"value":[{"owner":"{{UserId}}",
                  "owner@Microsoft.Dynamics.CRM.lookuplogicalname":"systemuser",
                  "owner@OData.Community.Display.V1.FormattedValue":"Amr",
                  "year":2026,"rows":5}]}
                """);

        var entity = Assert.Single(service.RetrieveMultiple(new FetchExpression(
            "<fetch aggregate=\"true\"><entity name=\"account\">" +
            "<attribute name=\"ownerid\" alias=\"owner\" groupby=\"true\" />" +
            "<attribute name=\"createdon\" alias=\"year\" groupby=\"true\" dategrouping=\"year\" />" +
            "<attribute name=\"accountid\" alias=\"rows\" aggregate=\"count\" />" +
            "</entity></fetch>")).Entities);

        var owner = Assert.IsType<EntityReference>(Assert.IsType<AliasedValue>(entity["owner"]).Value);
        Assert.Equal("systemuser", owner.LogicalName);
        Assert.Equal(UserId, owner.Id);
        Assert.Equal("Amr", owner.Name);
        Assert.Equal(2026, Assert.IsType<AliasedValue>(entity["year"]).Value);
        Assert.Equal(5, Assert.IsType<AliasedValue>(entity["rows"]).Value);
    }

    [Fact]
    public void Root_attribute_with_an_alias_maps_to_an_aliased_value()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("name", "String"))
            .OnGet("accounts?fetchXml=", $$"""{"value":[{"accountid":"{{AccountId}}","title":"Contoso"}]}""");

        var entity = Assert.Single(service.RetrieveMultiple(new FetchExpression(
            "<fetch><entity name=\"account\"><attribute name=\"accountid\" /><attribute name=\"name\" alias=\"title\" /></entity></fetch>")).Entities);

        var title = Assert.IsType<AliasedValue>(entity["title"]);
        Assert.Equal("name", title.AttributeLogicalName);
        Assert.Equal("Contoso", title.Value);
        Assert.Equal(AccountId, entity.Id);
    }

    [Fact]
    public void Number_that_does_not_fit_the_declared_type_does_not_throw()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("numberofemployees", "Integer"))
            .OnGet("accounts?fetchXml=", $$"""{"value":[{"accountid":"{{AccountId}}","numberofemployees":3000000000}]}""");

        var entity = Assert.Single(service.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("numberofemployees") }).Entities);

        Assert.Equal(3000000000L, entity["numberofemployees"]);
    }

    [Theory]
    [InlineData("acc_x002e_name", "acc.name")]
    [InlineData("a_x0040_b", "a@b")]
    [InlineData("new_xface_id", "new_xface_id")]
    [InlineData("_parentcustomerid_value", "_parentcustomerid_value")]
    public void Only_the_dot_and_at_escapes_are_decoded(string raw, string expected)
        => Assert.Equal(expected, WebApiOrganizationService.DecodeColumnName(raw));
}
