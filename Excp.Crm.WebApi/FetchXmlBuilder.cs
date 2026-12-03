using System.Globalization;
using System.Xml.Linq;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.WebApi;

/// <summary>
/// Translates QueryExpression / QueryByAttribute objects into FetchXML, which the
/// CRM Web API accepts through the fetchXml parameter. Anything the translator cannot express
/// throws instead of silently returning wrong rows.
/// </summary>
public static class FetchXmlBuilder
{
    public static string Build(QueryExpression query)
    {
        var fetch = new XElement("fetch", new XAttribute("mapping", "logical"));
        if (query.Distinct)
        {
            fetch.Add(new XAttribute("distinct", "true"));
        }

        if (query.TopCount > 0)
        {
            fetch.Add(new XAttribute("top", query.TopCount));
        }
        else
        {
            AddPaging(fetch, query.PageInfo);
        }

        var entity = new XElement("entity", new XAttribute("name", query.EntityName));
        AddColumns(entity, query.ColumnSet);
        AddFilter(entity, query.Criteria);
        var linkCounter = new LinkCounter();
        foreach (var link in query.LinkEntities)
        {
            entity.Add(BuildLink(link, linkCounter));
        }

        foreach (var order in query.Orders)
        {
            var separator = order.AttributeName.LastIndexOf('.');
            if (separator <= 0)
            {
                entity.Add(BuildOrder(order.AttributeName, order.OrderType));
                continue;
            }

            // "alias.attribute": FetchXML sorts on a link-entity column with an <order> inside
            // that link-entity (an alias attribute on <order> means an aggregate alias instead).
            var alias = order.AttributeName[..separator];
            var linkElement = entity.Descendants("link-entity")
                .FirstOrDefault(link => string.Equals((string?)link.Attribute("alias"), alias, StringComparison.OrdinalIgnoreCase))
                ?? throw new NotSupportedException(
                    $"Order '{order.AttributeName}' refers to link-entity alias '{alias}', but the query has no link-entity with that alias.");
            linkElement.Add(BuildOrder(order.AttributeName[(separator + 1)..], order.OrderType));
        }

        ResolveConditionEntityNames(entity, query.EntityName);
        fetch.Add(entity);
        return fetch.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// ConditionExpression.EntityName → FetchXML entityname: must name a link-entity alias. The root
    /// entity's own name is dropped (a root-filter condition is on the root already); a link-entity's
    /// logical name is mapped to its alias. Anything else is an error, never a silent change of meaning.
    /// </summary>
    private static void ResolveConditionEntityNames(XElement rootEntity, string rootEntityName)
    {
        var links = rootEntity.Descendants("link-entity").ToList();
        foreach (var condition in rootEntity.Descendants("condition").ToList())
        {
            var attribute = condition.Attribute("entityname");
            if (attribute == null)
            {
                continue;
            }

            if (condition.Ancestors("link-entity").Any())
            {
                throw new NotSupportedException(
                    $"ConditionExpression.EntityName ('{attribute.Value}') is only supported in the root entity's criteria, not in LinkCriteria.");
            }

            var name = attribute.Value;
            if (links.Any(link => string.Equals((string?)link.Attribute("alias"), name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (string.Equals(name, rootEntityName, StringComparison.OrdinalIgnoreCase))
            {
                attribute.Remove();
                continue;
            }

            var byName = links.Where(link => string.Equals((string?)link.Attribute("name"), name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1 && byName[0].Attribute("alias") is { } alias)
            {
                attribute.Value = alias.Value;
                continue;
            }

            throw new NotSupportedException(
                $"ConditionExpression.EntityName '{name}' does not match the root entity or exactly one link-entity alias or name in the query.");
        }
    }

    public static string Build(QueryByAttribute query)
    {
        var expression = new QueryExpression(query.EntityName)
        {
            ColumnSet = query.ColumnSet,
            TopCount = query.TopCount,
            PageInfo = query.PageInfo
        };
        for (var index = 0; index < query.Attributes.Count; index++)
        {
            expression.Criteria.AddCondition(
                new ConditionExpression(query.Attributes[index], ConditionOperator.Equal, query.Values[index]));
        }

        foreach (var order in query.Orders)
        {
            expression.Orders.Add(order);
        }

        return Build(expression);
    }

    /// <summary>
    /// SDK paging → FetchXML paging. A <see cref="PagingInfo.Count"/> above 0 asks for exactly one
    /// page: <c>page</c>, <c>count</c> and, from the second page on, the caller's paging cookie.
    /// CRM then reports whether more rows exist, like the SDK. Count 0 means "no paging requested".
    /// </summary>
    private static void AddPaging(XElement fetch, PagingInfo? paging)
    {
        if (paging is null)
        {
            return;
        }

        if (paging.ReturnTotalRecordCount)
        {
            fetch.Add(new XAttribute("returntotalrecordcount", "true"));
        }

        if (paging.Count <= 0)
        {
            return;
        }

        fetch.Add(new XAttribute("page", Math.Max(paging.PageNumber, 1)));
        fetch.Add(new XAttribute("count", paging.Count));
        if (!string.IsNullOrWhiteSpace(paging.PagingCookie))
        {
            fetch.Add(new XAttribute("paging-cookie", paging.PagingCookie));
        }
    }

    private static void AddColumns(XElement parent, ColumnSet columnSet)
    {
        if (columnSet.AllColumns)
        {
            parent.Add(new XElement("all-attributes"));
            return;
        }

        foreach (var column in columnSet.Columns)
        {
            if (!string.IsNullOrWhiteSpace(column))
            {
                parent.Add(new XElement("attribute", new XAttribute("name", column)));
            }
        }
    }

    private static void AddFilter(XElement parent, FilterExpression filter)
    {
        if (filter.Conditions.Count == 0 && filter.Filters.Count == 0)
        {
            return;
        }

        parent.Add(BuildFilter(filter));
    }

    private static XElement BuildFilter(FilterExpression filter)
    {
        var element = new XElement("filter",
            new XAttribute("type", filter.FilterOperator == LogicalOperator.Or ? "or" : "and"));
        foreach (var condition in filter.Conditions)
        {
            element.Add(BuildCondition(condition));
        }

        foreach (var child in filter.Filters)
        {
            element.Add(BuildFilter(child));
        }

        return element;
    }

    private static XElement BuildCondition(ConditionExpression condition)
    {
        var element = new XElement("condition", new XAttribute("attribute", condition.AttributeName));
        if (!string.IsNullOrWhiteSpace(condition.EntityName))
        {
            // Resolved to a link-entity alias (or dropped for the root entity) in ResolveConditionEntityNames.
            element.Add(new XAttribute("entityname", condition.EntityName));
        }

        var value = condition.Value;

        switch (condition.Operator)
        {
            case ConditionOperator.Null:
                return element.AddAttribute("operator", "null");
            case ConditionOperator.NotNull:
                return element.AddAttribute("operator", "not-null");
            case ConditionOperator.Equal when value is null:
                return element.AddAttribute("operator", "null");
            case ConditionOperator.NotEqual when value is null:
                return element.AddAttribute("operator", "not-null");
            case ConditionOperator.In:
            case ConditionOperator.NotIn:
            case ConditionOperator.ContainValues:
            case ConditionOperator.DoesNotContainValues:
                element.AddAttribute("operator", condition.Operator switch
                {
                    ConditionOperator.In => "in",
                    ConditionOperator.NotIn => "not-in",
                    ConditionOperator.ContainValues => "contain-values",
                    _ => "not-contain-values"
                });
                foreach (var item in condition.Values)
                {
                    element.Add(new XElement("value", FormatValue(item)));
                }

                return element;
            case ConditionOperator.Between:
            case ConditionOperator.NotBetween:
            case ConditionOperator.InFiscalPeriodAndYear:
            case ConditionOperator.InOrBeforeFiscalPeriodAndYear:
            case ConditionOperator.InOrAfterFiscalPeriodAndYear:
                element.AddAttribute("operator", condition.Operator switch
                {
                    ConditionOperator.Between => "between",
                    ConditionOperator.NotBetween => "not-between",
                    ConditionOperator.InFiscalPeriodAndYear => "in-fiscal-period-and-year",
                    ConditionOperator.InOrBeforeFiscalPeriodAndYear => "in-or-before-fiscal-period-and-year",
                    _ => "in-or-after-fiscal-period-and-year"
                });
                element.Add(new XElement("value", FormatValue(condition.Values.ElementAtOrDefault(0))));
                element.Add(new XElement("value", FormatValue(condition.Values.ElementAtOrDefault(1))));
                return element;
            case ConditionOperator.BeginsWith:
            case ConditionOperator.DoesNotBeginWith:
                element.AddAttribute("operator",
                    condition.Operator == ConditionOperator.BeginsWith ? "like" : "not-like");
                element.Add(new XAttribute("value", FormatValue(value) + "%"));
                return element;
            case ConditionOperator.EndsWith:
            case ConditionOperator.DoesNotEndWith:
                element.AddAttribute("operator",
                    condition.Operator == ConditionOperator.EndsWith ? "like" : "not-like");
                element.Add(new XAttribute("value", "%" + FormatValue(value)));
                return element;
            case ConditionOperator.Contains:
            case ConditionOperator.DoesNotContain:
                element.AddAttribute("operator",
                    condition.Operator == ConditionOperator.Contains ? "like" : "not-like");
                element.Add(new XAttribute("value", "%" + FormatValue(value) + "%"));
                return element;
            case ConditionOperator.LastXHours:
            case ConditionOperator.NextXHours:
            case ConditionOperator.LastXDays:
            case ConditionOperator.NextXDays:
            case ConditionOperator.LastXWeeks:
            case ConditionOperator.NextXWeeks:
            case ConditionOperator.LastXMonths:
            case ConditionOperator.NextXMonths:
            case ConditionOperator.OlderThanXMonths:
            case ConditionOperator.LastXYears:
            case ConditionOperator.NextXYears:
            case ConditionOperator.OlderThanXMinutes:
            case ConditionOperator.OlderThanXHours:
            case ConditionOperator.OlderThanXDays:
            case ConditionOperator.OlderThanXWeeks:
            case ConditionOperator.OlderThanXYears:
            case ConditionOperator.LastXFiscalYears:
            case ConditionOperator.LastXFiscalPeriods:
            case ConditionOperator.NextXFiscalYears:
            case ConditionOperator.NextXFiscalPeriods:
                element.AddAttribute("operator", RelativeOperator(condition.Operator));
                element.Add(new XAttribute("value", FormatValue(value)));
                return element;
            case ConditionOperator.ChildOf:
            case ConditionOperator.Mask:
            case ConditionOperator.NotMask:
            case ConditionOperator.MasksSelect:
            case ConditionOperator.NotOn:
            case ConditionOperator.EqualRoleBusinessId:
                throw new NotSupportedException(
                    $"Condition operator '{condition.Operator}' has no operator in Microsoft's FetchXML operator " +
                    "reference, so the Web API layer cannot send it.");
            default:
                element.AddAttribute("operator", SimpleOperator(condition.Operator));
                if (condition.Operator is ConditionOperator.On or ConditionOperator.OnOrAfter or ConditionOperator.OnOrBefore
                    && value is DateTime dateValue)
                {
                    element.Add(new XAttribute("value", dateValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                }
                else if (!IsValueLessOperator(condition.Operator))
                {
                    element.Add(new XAttribute("value", FormatValue(value)));
                }

                return element;
        }
    }

    private static bool IsValueLessOperator(ConditionOperator conditionOperator) => conditionOperator is
        ConditionOperator.Yesterday or ConditionOperator.Today or ConditionOperator.Tomorrow or
        ConditionOperator.ThisWeek or ConditionOperator.ThisMonth or ConditionOperator.ThisYear or
        ConditionOperator.NextWeek or ConditionOperator.NextMonth or ConditionOperator.NextYear or
        ConditionOperator.LastWeek or ConditionOperator.LastMonth or ConditionOperator.LastYear or
        ConditionOperator.EqualUserTeams or ConditionOperator.EqualUserOrUserTeams or
        ConditionOperator.EqualUserId or ConditionOperator.NotEqualUserId or
        ConditionOperator.EqualBusinessId or ConditionOperator.NotEqualBusinessId or
        ConditionOperator.EqualUserLanguage or
        ConditionOperator.Last7Days or ConditionOperator.Next7Days or
        ConditionOperator.ThisFiscalYear or ConditionOperator.ThisFiscalPeriod or
        ConditionOperator.NextFiscalYear or ConditionOperator.NextFiscalPeriod or
        ConditionOperator.LastFiscalYear or ConditionOperator.LastFiscalPeriod or
        ConditionOperator.EqualUserOrUserHierarchy or ConditionOperator.EqualUserOrUserHierarchyAndTeams;

    /// <summary>Numbers unaliased link-entities the way the SDK names them: account1, contact2, ...</summary>
    private sealed class LinkCounter
    {
        public int Next() => ++Value;

        private int Value { get; set; }
    }

    private static XElement BuildLink(LinkEntity link, LinkCounter counter)
    {
        var element = new XElement("link-entity",
            new XAttribute("name", link.LinkToEntityName),
            new XAttribute("from", link.LinkToAttributeName),
            new XAttribute("to", link.LinkFromAttributeName));
        // The SDK returns an unaliased link's columns as "<entity><n>.<attribute>", n counting
        // link-entities from 1 in query order. Give the link that alias explicitly so the Web API
        // returns the same keys.
        var index = counter.Next();
        var alias = string.IsNullOrWhiteSpace(link.EntityAlias) ? link.LinkToEntityName + index : link.EntityAlias;
        element.Add(new XAttribute("alias", alias));

        if (link.JoinOperator == JoinOperator.LeftOuter)
        {
            element.Add(new XAttribute("link-type", "outer"));
        }
        else if (link.JoinOperator == JoinOperator.Natural)
        {
            element.Add(new XAttribute("link-type", "natural"));
        }

        AddColumns(element, link.Columns);
        AddFilter(element, link.LinkCriteria);
        foreach (var nested in link.LinkEntities)
        {
            element.Add(BuildLink(nested, counter));
        }

        foreach (var order in link.Orders)
        {
            element.Add(BuildOrder(order.AttributeName, order.OrderType));
        }

        return element;
    }

    private static XElement BuildOrder(string attributeName, OrderType orderType)
    {
        var element = new XElement("order", new XAttribute("attribute", attributeName));
        if (orderType == OrderType.Descending)
        {
            element.Add(new XAttribute("descending", "true"));
        }

        return element;
    }

    private static string SimpleOperator(ConditionOperator conditionOperator) => conditionOperator switch
    {
        ConditionOperator.Equal => "eq",
        ConditionOperator.NotEqual => "ne",
        ConditionOperator.Like => "like",
        ConditionOperator.NotLike => "not-like",
        ConditionOperator.GreaterThan => "gt",
        ConditionOperator.LessThan => "lt",
        ConditionOperator.GreaterEqual => "ge",
        ConditionOperator.LessEqual => "le",
        ConditionOperator.On => "on",
        ConditionOperator.OnOrAfter => "on-or-after",
        ConditionOperator.OnOrBefore => "on-or-before",
        ConditionOperator.Yesterday => "yesterday",
        ConditionOperator.Today => "today",
        ConditionOperator.Tomorrow => "tomorrow",
        ConditionOperator.LastWeek => "last-week",
        ConditionOperator.ThisWeek => "this-week",
        ConditionOperator.NextWeek => "next-week",
        ConditionOperator.LastMonth => "last-month",
        ConditionOperator.ThisMonth => "this-month",
        ConditionOperator.NextMonth => "next-month",
        ConditionOperator.LastYear => "last-year",
        ConditionOperator.ThisYear => "this-year",
        ConditionOperator.NextYear => "next-year",
        ConditionOperator.EqualUserTeams => "eq-userteams",
        ConditionOperator.EqualUserOrUserTeams => "eq-useroruserteams",
        ConditionOperator.EqualUserId => "eq-userid",
        ConditionOperator.NotEqualUserId => "ne-userid",
        ConditionOperator.EqualBusinessId => "eq-businessid",
        ConditionOperator.NotEqualBusinessId => "ne-businessid",
        ConditionOperator.EqualUserLanguage => "eq-userlanguage",
        ConditionOperator.Last7Days => "last-seven-days",
        ConditionOperator.Next7Days => "next-seven-days",
        ConditionOperator.ThisFiscalYear => "this-fiscal-year",
        ConditionOperator.ThisFiscalPeriod => "this-fiscal-period",
        ConditionOperator.NextFiscalYear => "next-fiscal-year",
        ConditionOperator.NextFiscalPeriod => "next-fiscal-period",
        ConditionOperator.LastFiscalYear => "last-fiscal-year",
        ConditionOperator.LastFiscalPeriod => "last-fiscal-period",
        ConditionOperator.InFiscalYear => "in-fiscal-year",
        ConditionOperator.InFiscalPeriod => "in-fiscal-period",
        ConditionOperator.EqualUserOrUserHierarchy => "eq-useroruserhierarchy",
        ConditionOperator.EqualUserOrUserHierarchyAndTeams => "eq-useroruserhierarchyandteams",
        ConditionOperator.Under => "under",
        ConditionOperator.NotUnder => "not-under",
        ConditionOperator.UnderOrEqual => "eq-or-under",
        ConditionOperator.Above => "above",
        ConditionOperator.AboveOrEqual => "eq-or-above",
        _ => throw new NotSupportedException(
            $"Condition operator '{conditionOperator}' has no FetchXML translation yet.")
    };

    private static string RelativeOperator(ConditionOperator conditionOperator) => conditionOperator switch
    {
        ConditionOperator.LastXHours => "last-x-hours",
        ConditionOperator.NextXHours => "next-x-hours",
        ConditionOperator.LastXDays => "last-x-days",
        ConditionOperator.NextXDays => "next-x-days",
        ConditionOperator.LastXWeeks => "last-x-weeks",
        ConditionOperator.NextXWeeks => "next-x-weeks",
        ConditionOperator.LastXMonths => "last-x-months",
        ConditionOperator.NextXMonths => "next-x-months",
        ConditionOperator.OlderThanXMonths => "olderthan-x-months",
        ConditionOperator.LastXYears => "last-x-years",
        ConditionOperator.NextXYears => "next-x-years",
        ConditionOperator.OlderThanXMinutes => "olderthan-x-minutes",
        ConditionOperator.OlderThanXHours => "olderthan-x-hours",
        ConditionOperator.OlderThanXDays => "olderthan-x-days",
        ConditionOperator.OlderThanXWeeks => "olderthan-x-weeks",
        ConditionOperator.OlderThanXYears => "olderthan-x-years",
        ConditionOperator.LastXFiscalYears => "last-x-fiscal-years",
        ConditionOperator.LastXFiscalPeriods => "last-x-fiscal-periods",
        ConditionOperator.NextXFiscalYears => "next-x-fiscal-years",
        ConditionOperator.NextXFiscalPeriods => "next-x-fiscal-periods",
        _ => throw new NotSupportedException(
            $"Relative condition operator '{conditionOperator}' has no FetchXML translation yet.")
    };

    private static string FormatValue(object? value) => value switch
    {
        null => string.Empty,
        EntityReference reference => reference.Id.ToString("D"),
        Guid guid => guid.ToString("D"),
        DateTime dateTime => FormatDateTime(dateTime),
        bool boolean => boolean ? "1" : "0",
        Money money => money.Value.ToString(CultureInfo.InvariantCulture),
        OptionSetValue optionSet => optionSet.Value.ToString(CultureInfo.InvariantCulture),
        decimal decimalValue => decimalValue.ToString(CultureInfo.InvariantCulture),
        double doubleValue => doubleValue.ToString("R", CultureInfo.InvariantCulture),
        float floatValue => floatValue.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    /// <summary>
    /// A FetchXML date value with no time-zone designator is read in the calling CRM user's
    /// time zone. UTC and local values are therefore sent in UTC with a "Z" suffix so they mean
    /// the same instant whatever the service account's time-zone setting. Unspecified values
    /// keep the designator-free form (CRM user's local time), as before.
    /// </summary>
    private static string FormatDateTime(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        DateTimeKind.Local => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        _ => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
    };

    private static XElement AddAttribute(this XElement element, string name, string value)
    {
        element.Add(new XAttribute(name, value));
        return element;
    }
}
