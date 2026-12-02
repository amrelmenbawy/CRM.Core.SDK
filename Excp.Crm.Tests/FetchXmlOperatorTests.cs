using System.Xml.Linq;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>
/// Condition operators, value formatting and paging attributes in the generated FetchXML.
/// Operator names follow Microsoft's FetchXML operator reference
/// (https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/reference/operators).
/// </summary>
public class FetchXmlOperatorTests
{
    private static string ConditionXml(ConditionOperator conditionOperator, params object[] values)
    {
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
        query.Criteria.AddCondition("x", conditionOperator, values);
        return XDocument.Parse(FetchXmlBuilder.Build(query))
            .Descendants("condition")
            .Single()
            .ToString(SaveOptions.DisableFormatting);
    }

    private static XElement FetchElement(string fetchXml) => XDocument.Parse(fetchXml).Root!;

    [Theory]
    [InlineData(ConditionOperator.Null, "null")]
    [InlineData(ConditionOperator.NotNull, "not-null")]
    [InlineData(ConditionOperator.Yesterday, "yesterday")]
    [InlineData(ConditionOperator.Today, "today")]
    [InlineData(ConditionOperator.Tomorrow, "tomorrow")]
    [InlineData(ConditionOperator.LastWeek, "last-week")]
    [InlineData(ConditionOperator.ThisWeek, "this-week")]
    [InlineData(ConditionOperator.NextWeek, "next-week")]
    [InlineData(ConditionOperator.LastMonth, "last-month")]
    [InlineData(ConditionOperator.ThisMonth, "this-month")]
    [InlineData(ConditionOperator.NextMonth, "next-month")]
    [InlineData(ConditionOperator.LastYear, "last-year")]
    [InlineData(ConditionOperator.ThisYear, "this-year")]
    [InlineData(ConditionOperator.NextYear, "next-year")]
    [InlineData(ConditionOperator.EqualUserId, "eq-userid")]
    [InlineData(ConditionOperator.NotEqualUserId, "ne-userid")]
    [InlineData(ConditionOperator.EqualBusinessId, "eq-businessid")]
    [InlineData(ConditionOperator.NotEqualBusinessId, "ne-businessid")]
    [InlineData(ConditionOperator.EqualUserLanguage, "eq-userlanguage")]
    [InlineData(ConditionOperator.EqualUserTeams, "eq-userteams")]
    [InlineData(ConditionOperator.EqualUserOrUserTeams, "eq-useroruserteams")]
    [InlineData(ConditionOperator.EqualUserOrUserHierarchy, "eq-useroruserhierarchy")]
    [InlineData(ConditionOperator.EqualUserOrUserHierarchyAndTeams, "eq-useroruserhierarchyandteams")]
    [InlineData(ConditionOperator.Last7Days, "last-seven-days")]
    [InlineData(ConditionOperator.Next7Days, "next-seven-days")]
    [InlineData(ConditionOperator.ThisFiscalYear, "this-fiscal-year")]
    [InlineData(ConditionOperator.ThisFiscalPeriod, "this-fiscal-period")]
    [InlineData(ConditionOperator.NextFiscalYear, "next-fiscal-year")]
    [InlineData(ConditionOperator.NextFiscalPeriod, "next-fiscal-period")]
    [InlineData(ConditionOperator.LastFiscalYear, "last-fiscal-year")]
    [InlineData(ConditionOperator.LastFiscalPeriod, "last-fiscal-period")]
    public void Operators_without_a_value_send_no_value(ConditionOperator conditionOperator, string expected)
        => Assert.Equal($"<condition attribute=\"x\" operator=\"{expected}\" />", ConditionXml(conditionOperator));

    [Theory]
    [InlineData(ConditionOperator.LastXHours, "last-x-hours")]
    [InlineData(ConditionOperator.NextXHours, "next-x-hours")]
    [InlineData(ConditionOperator.LastXDays, "last-x-days")]
    [InlineData(ConditionOperator.NextXDays, "next-x-days")]
    [InlineData(ConditionOperator.LastXWeeks, "last-x-weeks")]
    [InlineData(ConditionOperator.NextXWeeks, "next-x-weeks")]
    [InlineData(ConditionOperator.LastXMonths, "last-x-months")]
    [InlineData(ConditionOperator.NextXMonths, "next-x-months")]
    [InlineData(ConditionOperator.LastXYears, "last-x-years")]
    [InlineData(ConditionOperator.NextXYears, "next-x-years")]
    [InlineData(ConditionOperator.OlderThanXMinutes, "olderthan-x-minutes")]
    [InlineData(ConditionOperator.OlderThanXHours, "olderthan-x-hours")]
    [InlineData(ConditionOperator.OlderThanXDays, "olderthan-x-days")]
    [InlineData(ConditionOperator.OlderThanXWeeks, "olderthan-x-weeks")]
    [InlineData(ConditionOperator.OlderThanXMonths, "olderthan-x-months")]
    [InlineData(ConditionOperator.OlderThanXYears, "olderthan-x-years")]
    [InlineData(ConditionOperator.LastXFiscalYears, "last-x-fiscal-years")]
    [InlineData(ConditionOperator.LastXFiscalPeriods, "last-x-fiscal-periods")]
    [InlineData(ConditionOperator.NextXFiscalYears, "next-x-fiscal-years")]
    [InlineData(ConditionOperator.NextXFiscalPeriods, "next-x-fiscal-periods")]
    [InlineData(ConditionOperator.InFiscalYear, "in-fiscal-year")]
    [InlineData(ConditionOperator.InFiscalPeriod, "in-fiscal-period")]
    public void Relative_date_operators_send_their_count(ConditionOperator conditionOperator, string expected)
        => Assert.Equal($"<condition attribute=\"x\" operator=\"{expected}\" value=\"3\" />", ConditionXml(conditionOperator, 3));

    [Theory]
    [InlineData(ConditionOperator.Under, "under")]
    [InlineData(ConditionOperator.NotUnder, "not-under")]
    [InlineData(ConditionOperator.UnderOrEqual, "eq-or-under")]
    [InlineData(ConditionOperator.Above, "above")]
    [InlineData(ConditionOperator.AboveOrEqual, "eq-or-above")]
    public void Hierarchy_operators_send_the_record_id(ConditionOperator conditionOperator, string expected)
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");

        Assert.Equal(
            $"<condition attribute=\"x\" operator=\"{expected}\" value=\"{id}\" />",
            ConditionXml(conditionOperator, id));
    }

    [Theory]
    [InlineData(ConditionOperator.InFiscalPeriodAndYear, "in-fiscal-period-and-year")]
    [InlineData(ConditionOperator.InOrBeforeFiscalPeriodAndYear, "in-or-before-fiscal-period-and-year")]
    [InlineData(ConditionOperator.InOrAfterFiscalPeriodAndYear, "in-or-after-fiscal-period-and-year")]
    public void Fiscal_period_and_year_operators_send_two_value_elements(ConditionOperator conditionOperator, string expected)
        => Assert.Equal(
            $"<condition attribute=\"x\" operator=\"{expected}\"><value>3</value><value>2026</value></condition>",
            ConditionXml(conditionOperator, 3, 2026));

    [Theory]
    [InlineData(ConditionOperator.ContainValues, "contain-values")]
    [InlineData(ConditionOperator.DoesNotContainValues, "not-contain-values")]
    public void Multi_select_operators_send_one_value_element_per_option(ConditionOperator conditionOperator, string expected)
        => Assert.Equal(
            $"<condition attribute=\"x\" operator=\"{expected}\"><value>1</value><value>2</value></condition>",
            ConditionXml(conditionOperator, 1, 2));

    [Theory]
    [InlineData(ConditionOperator.ChildOf)]
    [InlineData(ConditionOperator.Mask)]
    [InlineData(ConditionOperator.NotMask)]
    [InlineData(ConditionOperator.MasksSelect)]
    [InlineData(ConditionOperator.NotOn)]
    [InlineData(ConditionOperator.EqualRoleBusinessId)]
    public void Operators_missing_from_the_fetchxml_reference_throw_instead_of_being_dropped(ConditionOperator conditionOperator)
    {
        var error = Assert.Throws<NotSupportedException>(() => ConditionXml(conditionOperator, 1));

        Assert.Contains(conditionOperator.ToString(), error.Message);
    }

    [Theory]
    [InlineData(ConditionOperator.Equal, "eq", "5")]
    [InlineData(ConditionOperator.NotEqual, "ne", "5")]
    [InlineData(ConditionOperator.GreaterThan, "gt", "5")]
    [InlineData(ConditionOperator.GreaterEqual, "ge", "5")]
    [InlineData(ConditionOperator.LessThan, "lt", "5")]
    [InlineData(ConditionOperator.LessEqual, "le", "5")]
    [InlineData(ConditionOperator.Like, "like", "5")]
    [InlineData(ConditionOperator.NotLike, "not-like", "5")]
    [InlineData(ConditionOperator.BeginsWith, "like", "5%")]
    [InlineData(ConditionOperator.DoesNotBeginWith, "not-like", "5%")]
    [InlineData(ConditionOperator.EndsWith, "like", "%5")]
    [InlineData(ConditionOperator.DoesNotEndWith, "not-like", "%5")]
    [InlineData(ConditionOperator.Contains, "like", "%5%")]
    [InlineData(ConditionOperator.DoesNotContain, "not-like", "%5%")]
    public void Single_value_operators_send_one_value(ConditionOperator conditionOperator, string expected, string value)
        => Assert.Equal($"<condition attribute=\"x\" operator=\"{expected}\" value=\"{value}\" />", ConditionXml(conditionOperator, 5));

    [Theory]
    [InlineData(ConditionOperator.Between, "between")]
    [InlineData(ConditionOperator.NotBetween, "not-between")]
    public void Range_operators_send_two_value_elements(ConditionOperator conditionOperator, string expected)
        => Assert.Equal(
            $"<condition attribute=\"x\" operator=\"{expected}\"><value>10</value><value>20</value></condition>",
            ConditionXml(conditionOperator, 10, 20));

    [Fact]
    public void Every_other_condition_operator_has_a_fetchxml_translation()
    {
        var unsupported = new[]
        {
            ConditionOperator.ChildOf, ConditionOperator.Mask, ConditionOperator.NotMask,
            ConditionOperator.MasksSelect, ConditionOperator.NotOn, ConditionOperator.EqualRoleBusinessId
        };
        foreach (var conditionOperator in Enum.GetValues<ConditionOperator>().Except(unsupported))
        {
            var xml = ConditionXml(conditionOperator, 1, 2);
            Assert.Contains("operator=\"", xml);
        }
    }

    [Fact]
    public void Utc_dates_are_sent_as_utc_with_a_z_suffix()
        => Assert.Equal(
            "<condition attribute=\"x\" operator=\"gt\" value=\"2026-01-15T21:30:00Z\" />",
            ConditionXml(ConditionOperator.GreaterThan, new DateTime(2026, 1, 15, 21, 30, 0, DateTimeKind.Utc)));

    [Fact]
    public void Local_dates_are_converted_to_utc()
    {
        var local = new DateTime(2026, 1, 15, 21, 30, 0, DateTimeKind.Local);
        var expected = local.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(
            $"<condition attribute=\"x\" operator=\"lt\" value=\"{expected}\" />",
            ConditionXml(ConditionOperator.LessThan, local));
    }

    [Fact]
    public void Unspecified_dates_keep_the_form_crm_reads_in_the_users_time_zone()
        => Assert.Equal(
            "<condition attribute=\"x\" operator=\"ge\" value=\"2026-01-15 21:30:00\" />",
            ConditionXml(ConditionOperator.GreaterEqual, new DateTime(2026, 1, 15, 21, 30, 0, DateTimeKind.Unspecified)));

    [Theory]
    [InlineData(ConditionOperator.On, "on")]
    [InlineData(ConditionOperator.OnOrAfter, "on-or-after")]
    [InlineData(ConditionOperator.OnOrBefore, "on-or-before")]
    public void Day_operators_send_the_date_only(ConditionOperator conditionOperator, string expected)
        => Assert.Equal(
            $"<condition attribute=\"x\" operator=\"{expected}\" value=\"2026-01-15\" />",
            ConditionXml(conditionOperator, new DateTime(2026, 1, 15, 21, 30, 0, DateTimeKind.Utc)));

    [Fact]
    public void Sdk_values_are_written_in_invariant_crm_form()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");

        Assert.Contains($"value=\"{id}\"", ConditionXml(ConditionOperator.Equal, new EntityReference("account", id)));
        Assert.Contains($"value=\"{id}\"", ConditionXml(ConditionOperator.Equal, id));
        Assert.Contains("value=\"1\"", ConditionXml(ConditionOperator.Equal, true));
        Assert.Contains("value=\"0\"", ConditionXml(ConditionOperator.Equal, false));
        Assert.Contains("value=\"3\"", ConditionXml(ConditionOperator.Equal, new OptionSetValue(3)));
        Assert.Contains("value=\"12.5\"", ConditionXml(ConditionOperator.Equal, new Money(12.5m)));
        Assert.Contains("value=\"12.5\"", ConditionXml(ConditionOperator.Equal, 12.5m));
        Assert.Contains("value=\"0.1\"", ConditionXml(ConditionOperator.Equal, 0.1d));
    }

    [Fact]
    public void In_sends_one_value_element_per_item()
        => Assert.Equal(
            "<condition attribute=\"x\" operator=\"not-in\"><value>1</value><value>2</value><value>3</value></condition>",
            ConditionXml(ConditionOperator.NotIn, 1, 2, 3));

    [Fact]
    public void Page_info_becomes_page_count_and_paging_cookie()
    {
        const string cookie = "<cookie page=\"2\"><accountid last=\"{A}\" first=\"{B}\" /></cookie>";
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("name") };
        query.PageInfo = new PagingInfo { Count = 50, PageNumber = 3, PagingCookie = cookie };

        var fetch = FetchElement(FetchXmlBuilder.Build(query));

        Assert.Equal("3", (string?)fetch.Attribute("page"));
        Assert.Equal("50", (string?)fetch.Attribute("count"));
        Assert.Equal(cookie, (string?)fetch.Attribute("paging-cookie"));
        Assert.Null(fetch.Attribute("top"));
    }

    [Fact]
    public void Page_number_below_one_is_sent_as_the_first_page()
    {
        var query = new QueryExpression("account") { PageInfo = new PagingInfo { Count = 10, PageNumber = 0 } };

        var fetch = FetchElement(FetchXmlBuilder.Build(query));

        Assert.Equal("1", (string?)fetch.Attribute("page"));
        Assert.Null(fetch.Attribute("paging-cookie"));
    }

    [Fact]
    public void No_page_count_means_no_paging_attributes()
    {
        var fetch = FetchElement(FetchXmlBuilder.Build(new QueryExpression("account")));

        Assert.Null(fetch.Attribute("page"));
        Assert.Null(fetch.Attribute("count"));
        Assert.Null(fetch.Attribute("paging-cookie"));
    }

    [Fact]
    public void Top_count_wins_over_page_info()
    {
        var query = new QueryExpression("account") { TopCount = 5, PageInfo = new PagingInfo { Count = 50, PageNumber = 2 } };

        var fetch = FetchElement(FetchXmlBuilder.Build(query));

        Assert.Equal("5", (string?)fetch.Attribute("top"));
        Assert.Null(fetch.Attribute("page"));
        Assert.Null(fetch.Attribute("count"));
    }

    [Fact]
    public void Query_by_attribute_passes_its_page_info_through()
    {
        var query = new QueryByAttribute("account") { ColumnSet = new ColumnSet("name") };
        query.AddAttributeValue("statecode", 0);
        query.PageInfo = new PagingInfo { Count = 25, PageNumber = 2, PagingCookie = "<cookie page=\"1\" />" };

        var fetch = FetchElement(FetchXmlBuilder.Build(query));

        Assert.Equal("2", (string?)fetch.Attribute("page"));
        Assert.Equal("25", (string?)fetch.Attribute("count"));
        Assert.Equal("<cookie page=\"1\" />", (string?)fetch.Attribute("paging-cookie"));
    }
}
