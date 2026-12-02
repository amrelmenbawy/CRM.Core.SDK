using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>Golden tests: each supported QueryExpression shape → the exact FetchXML sent to CRM.</summary>
public class FetchXmlBuilderTests
{
    private const string ServiceId = "8b7f2a0e-1c3d-4e5f-9a6b-7c8d9e0f1a2b";

    [Fact]
    public void AddTimeSlot_service_query_translates_to_expected_fetchxml()
    {
        // Same shape as HourlyServiceContract/AddTimeSlot.aspx.cs GetserviceDetails.
        var query = new QueryExpression("new_service") { ColumnSet = new ColumnSet("new_name") };
        query.Criteria.AddCondition("new_serviceid", ConditionOperator.Equal, ServiceId);
        query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

        Assert.Equal(
            "<fetch mapping=\"logical\"><entity name=\"new_service\"><attribute name=\"new_name\" />" +
            "<filter type=\"and\"><condition attribute=\"new_serviceid\" operator=\"eq\" value=\"" + ServiceId + "\" />" +
            "<condition attribute=\"statecode\" operator=\"eq\" value=\"0\" /></filter></entity></fetch>",
            FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void AddTimeSlot_intersect_query_translates_to_expected_fetchxml()
    {
        // Same shape as AddTimeSlot.aspx.cs GetTimeSlotIDsByServiceId (N:N intersect entity).
        var query = new QueryExpression("new_new_timeslot_new_service") { ColumnSet = new ColumnSet("new_timeslotid") };
        query.Criteria.AddCondition("new_serviceid", ConditionOperator.Equal, ServiceId);

        Assert.Equal(
            "<fetch mapping=\"logical\"><entity name=\"new_new_timeslot_new_service\"><attribute name=\"new_timeslotid\" />" +
            "<filter type=\"and\"><condition attribute=\"new_serviceid\" operator=\"eq\" value=\"" + ServiceId + "\" />" +
            "</filter></entity></fetch>",
            FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void Links_nested_filters_in_and_orders_translate_to_expected_fetchxml()
    {
        var query = new QueryExpression("contact") { Distinct = true, TopCount = 10, ColumnSet = new ColumnSet("fullname") };
        var link = query.AddLink("account", "parentcustomerid", "accountid", JoinOperator.LeftOuter);
        link.EntityAlias = "acc";
        link.Columns = new ColumnSet("name");
        link.LinkCriteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var either = query.Criteria.AddFilter(LogicalOperator.Or);
        either.AddCondition("firstname", ConditionOperator.BeginsWith, "Ah");
        either.AddCondition("lastname", ConditionOperator.Null);
        query.Criteria.AddCondition(new ConditionExpression("contactid", ConditionOperator.In, new List<Guid>
        {
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222")
        }));
        query.AddOrder("acc.name", OrderType.Descending);
        query.AddOrder("fullname", OrderType.Ascending);

        Assert.Equal(
            "<fetch mapping=\"logical\" distinct=\"true\" top=\"10\"><entity name=\"contact\"><attribute name=\"fullname\" />" +
            "<filter type=\"and\"><condition attribute=\"contactid\" operator=\"in\">" +
            "<value>11111111-1111-1111-1111-111111111111</value><value>22222222-2222-2222-2222-222222222222</value></condition>" +
            "<filter type=\"or\"><condition attribute=\"firstname\" operator=\"like\" value=\"Ah%\" />" +
            "<condition attribute=\"lastname\" operator=\"null\" /></filter></filter>" +
            "<link-entity name=\"account\" from=\"accountid\" to=\"parentcustomerid\" alias=\"acc\" link-type=\"outer\">" +
            "<attribute name=\"name\" /><filter type=\"and\"><condition attribute=\"statecode\" operator=\"eq\" value=\"0\" /></filter>" +
            "<order attribute=\"name\" descending=\"true\" /></link-entity>" +
            "<order attribute=\"fullname\" /></entity></fetch>",
            FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void Unaliased_links_get_sdk_style_aliases()
    {
        var query = new QueryExpression("contact");
        query.AddLink("account", "parentcustomerid", "accountid").Columns = new ColumnSet("name");
        query.AddLink("systemuser", "ownerid", "systemuserid").Columns = new ColumnSet("fullname");

        var fetchXml = FetchXmlBuilder.Build(query);

        Assert.Contains("<link-entity name=\"account\" from=\"accountid\" to=\"parentcustomerid\" alias=\"account1\">", fetchXml);
        Assert.Contains("<link-entity name=\"systemuser\" from=\"systemuserid\" to=\"ownerid\" alias=\"systemuser2\">", fetchXml);
    }

    [Fact]
    public void Equal_null_becomes_null_operator_and_all_columns_becomes_all_attributes()
    {
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet(true) };
        query.Criteria.AddCondition("parentaccountid", ConditionOperator.Equal, null);

        Assert.Equal(
            "<fetch mapping=\"logical\"><entity name=\"account\"><all-attributes />" +
            "<filter type=\"and\"><condition attribute=\"parentaccountid\" operator=\"null\" /></filter></entity></fetch>",
            FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void QueryByAttribute_translates_like_equal_conditions()
    {
        var query = new QueryByAttribute { EntityName = "new_setting", ColumnSet = new ColumnSet("new_value") };
        query.AddAttributeValue("new_name", "CompanyNameEN");

        Assert.Equal(
            "<fetch mapping=\"logical\"><entity name=\"new_setting\"><attribute name=\"new_value\" />" +
            "<filter type=\"and\"><condition attribute=\"new_name\" operator=\"eq\" value=\"CompanyNameEN\" /></filter></entity></fetch>",
            FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void Order_on_unknown_alias_throws()
    {
        var query = new QueryExpression("contact");
        query.AddOrder("missing.name", OrderType.Ascending);

        Assert.Throws<NotSupportedException>(() => FetchXmlBuilder.Build(query));
    }

    [Fact]
    public void Unknown_operator_throws_instead_of_returning_wrong_rows()
    {
        var query = new QueryExpression("contact");
        query.Criteria.AddCondition("fullname", (ConditionOperator)999, "x");

        Assert.Throws<NotSupportedException>(() => FetchXmlBuilder.Build(query));
    }
}
