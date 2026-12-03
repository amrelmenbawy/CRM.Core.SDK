using System.Xml.Linq;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// SDK members found missing while porting Mueen.API to .NET 10:
/// RelatedEntityCollection.Contains, Entity.RowVersion and ConditionExpression.EntityName.
/// </summary>
public class PortingGapTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");

    [Fact]
    public void RelatedEntities_Contains_checks_the_relationship_key()
    {
        var entity = new Entity("new_service");
        entity.RelatedEntities[new Relationship("new_service_resourcegroup")] = new EntityCollection();

        Assert.True(entity.RelatedEntities.Contains(new Relationship("new_service_resourcegroup")));
        Assert.False(entity.RelatedEntities.Contains(new Relationship("other")));
    }

    [Fact]
    public void Contains_on_attributes_and_formatted_values_matches_the_sdk()
    {
        var entity = new Entity("contact");
        entity.Attributes["statuscode"] = new OptionSetValue(1);
        entity.FormattedValues["statuscode"] = "Active";

        Assert.True(entity.Attributes.Contains(key: "statuscode"));
        Assert.True(entity.FormattedValues.Contains("StatusCode"));
        Assert.False(entity.FormattedValues.Contains("fullname"));
        Assert.Null(entity.ExtensionData);
    }

    [Fact]
    public void RowVersion_comes_from_the_odata_etag_and_survives_ToEntity()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid", ("contactid", "Uniqueidentifier"), ("fullname", "String"))
            .OnGet("contacts?fetchXml=",
                $$"""{"value":[{"@odata.etag":"W/\"7731250\"","contactid":"{{ContactId}}","fullname":"Yara"}]}""");

        var entity = Assert.Single(service.RetrieveMultiple(new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname") }).Entities);

        Assert.Equal("7731250", entity.RowVersion);
        Assert.Equal("7731250", entity.ToEntity<Entity>().RowVersion);
    }

    [Theory]
    [InlineData("W/\"123\"", "123")]
    [InlineData("\"123\"", "123")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseRowVersion_strips_weak_marker_and_quotes(string? etag, string? expected)
    {
        Assert.Equal(expected, WebApiOrganizationService.ParseRowVersion(etag));
    }

    private static QueryExpression AdditionalServicesQuery(string conditionEntityName, string? linkAlias)
    {
        // Shape of Mueen.API ServiceManager.GetMandatoryAdditionalServicesAndChosenByIds:
        // OR across a link-entity column and a root column.
        var query = new QueryExpression("new_additionalservice") { ColumnSet = new ColumnSet("new_name") };
        var link = query.AddLink("new_serviceadditionalservices", "new_additionalserviceid", "new_additionalservice", JoinOperator.Inner);
        if (linkAlias != null)
            link.EntityAlias = linkAlias;
        var either = new FilterExpression(LogicalOperator.Or);
        either.AddCondition(new ConditionExpression("new_mandatory", ConditionOperator.Equal, 1) { EntityName = conditionEntityName });
        either.AddCondition(new ConditionExpression("new_additionalserviceid", ConditionOperator.Equal, ContactId) { EntityName = "new_additionalservice" });
        query.Criteria.AddFilter(either);
        return query;
    }

    private static List<XElement> Conditions(string fetchXml) =>
        XDocument.Parse(fetchXml).Descendants("condition").ToList();

    [Fact]
    public void EntityName_alias_is_sent_and_root_entity_name_is_dropped()
    {
        var conditions = Conditions(FetchXmlBuilder.Build(AdditionalServicesQuery("svc", "svc")));

        Assert.Equal("svc", (string?)conditions[0].Attribute("entityname"));
        Assert.Null(conditions[1].Attribute("entityname"));
    }

    [Fact]
    public void EntityName_link_logical_name_maps_to_its_alias()
    {
        // Mueen sets EntityAlias to the link's logical name; an unaliased link gets "<name>1".
        var aliased = Conditions(FetchXmlBuilder.Build(AdditionalServicesQuery("new_serviceadditionalservices", "new_serviceadditionalservices")));
        var generated = Conditions(FetchXmlBuilder.Build(AdditionalServicesQuery("new_serviceadditionalservices", null)));

        Assert.Equal("new_serviceadditionalservices", (string?)aliased[0].Attribute("entityname"));
        Assert.Equal("new_serviceadditionalservices1", (string?)generated[0].Attribute("entityname"));
    }

    [Fact]
    public void EntityName_that_matches_nothing_is_rejected()
    {
        Assert.Throws<NotSupportedException>(() => FetchXmlBuilder.Build(AdditionalServicesQuery("account", "svc")));
    }

    [Fact]
    public void EntityName_inside_link_criteria_is_rejected()
    {
        var query = new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname") };
        var link = query.AddLink("account", "parentcustomerid", "accountid");
        link.EntityAlias = "acc";
        link.LinkCriteria.AddCondition(new ConditionExpression("name", ConditionOperator.Equal, "x") { EntityName = "acc" });

        Assert.Throws<NotSupportedException>(() => FetchXmlBuilder.Build(query));
    }
}
