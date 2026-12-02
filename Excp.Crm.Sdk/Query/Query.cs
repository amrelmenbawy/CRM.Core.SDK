namespace Excp.Crm.Sdk.Query;

public sealed class ColumnSet
{
    public ColumnSet()
    {
    }

    public ColumnSet(bool allColumns) => AllColumns = allColumns;

    public ColumnSet(params string[] columns) => Columns.AddRange(columns ?? Array.Empty<string>());

    public bool AllColumns { get; set; }

    /// <summary>Like the SDK's DataCollection&lt;string&gt;: Add, Count, Contains all work.</summary>
    public List<string> Columns { get; } = new();

    public void AddColumn(string column) => Columns.Add(column);

    public void AddColumns(params string[] columns) => Columns.AddRange(columns);
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.QueryBase for the query types the legacy pages use.</summary>
public abstract class QueryBase
{
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.QueryExpression.</summary>
public sealed class QueryExpression : QueryBase
{
    public QueryExpression()
    {
    }

    public QueryExpression(string entityName) => EntityName = entityName;

    public string EntityName { get; set; } = string.Empty;

    public ColumnSet ColumnSet { get; set; } = new(false);

    public FilterExpression Criteria { get; set; } = new();

    public List<LinkEntity> LinkEntities { get; } = new();

    public List<OrderExpression> Orders { get; } = new();

    /// <summary>
    /// Like the SDK, never null by default, so <c>query.PageInfo.Count = 5000</c> works. A
    /// <see cref="PagingInfo.Count"/> of 0 means "no paging requested".
    /// </summary>
    public PagingInfo PageInfo { get; set; } = new();

    public bool Distinct { get; set; }

    public int TopCount { get; set; }

    /// <summary>Kept for source compatibility; the Web API has no NOLOCK concept.</summary>
    public bool NoLock { get; set; }

    public LinkEntity AddLink(
        string linkToEntityName,
        string linkFromAttributeName,
        string linkToAttributeName)
        => AddLink(linkToEntityName, linkFromAttributeName, linkToAttributeName, JoinOperator.Inner);

    public LinkEntity AddLink(
        string linkToEntityName,
        string linkFromAttributeName,
        string linkToAttributeName,
        JoinOperator joinOperator)
    {
        var link = new LinkEntity(EntityName, linkToEntityName, linkFromAttributeName, linkToAttributeName, joinOperator);
        LinkEntities.Add(link);
        return link;
    }

    public void AddOrder(string attributeName, OrderType orderType)
        => Orders.Add(new OrderExpression(attributeName, orderType));
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.QueryByAttribute.</summary>
public sealed class QueryByAttribute : QueryBase
{
    public QueryByAttribute()
    {
    }

    public QueryByAttribute(string entityName) => EntityName = entityName;

    public string EntityName { get; set; } = string.Empty;

    /// <summary>Server-side paging, same rules as <see cref="QueryExpression.PageInfo"/>.</summary>
    public PagingInfo PageInfo { get; set; } = new();

    public ColumnSet ColumnSet { get; set; } = new(false);

    public List<string> Attributes { get; } = new();

    public List<object?> Values { get; } = new();

    public List<OrderExpression> Orders { get; } = new();

    public int TopCount { get; set; }

    public void AddAttributeValue(string attributeName, object? value)
    {
        Attributes.Add(attributeName);
        Values.Add(value);
    }

    public void AddOrder(string attributeName, OrderType orderType)
        => Orders.Add(new OrderExpression(attributeName, orderType));
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.FetchExpression (raw FetchXML).</summary>
public sealed class FetchExpression : QueryBase
{
    public FetchExpression()
    {
    }

    public FetchExpression(string query) => Query = query;

    public string Query { get; set; } = string.Empty;
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.FilterExpression.</summary>
public sealed class FilterExpression
{
    public FilterExpression()
    {
    }

    public FilterExpression(LogicalOperator filterOperator) => FilterOperator = filterOperator;

    public LogicalOperator FilterOperator { get; set; } = LogicalOperator.And;

    public List<ConditionExpression> Conditions { get; } = new();

    public List<FilterExpression> Filters { get; } = new();

    public bool IsQuickFindFilter { get; set; }

    public void AddCondition(ConditionExpression condition) => Conditions.Add(condition);

    public void AddCondition(string attributeName, ConditionOperator conditionOperator, params object?[]? values)
        => Conditions.Add(new ConditionExpression(attributeName, conditionOperator, values ?? new object?[] { null }));

    public void AddFilter(FilterExpression filter) => Filters.Add(filter);

    /// <summary>Adds and returns a child filter, like the SDK.</summary>
    public FilterExpression AddFilter(LogicalOperator logicalOperator)
    {
        var filter = new FilterExpression(logicalOperator);
        Filters.Add(filter);
        return filter;
    }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.ConditionExpression.</summary>
public sealed class ConditionExpression
{
    public ConditionExpression()
    {
    }

    public ConditionExpression(string attributeName, ConditionOperator conditionOperator)
    {
        AttributeName = attributeName;
        Operator = conditionOperator;
    }

    public ConditionExpression(string attributeName, ConditionOperator conditionOperator, object? value)
        : this(attributeName, conditionOperator) => Values.Add(value);

    public ConditionExpression(string attributeName, ConditionOperator conditionOperator, params object?[]? values)
        : this(attributeName, conditionOperator) => Values.AddRange(values ?? new object?[] { null });

    /// <summary>Same as the SDK overload: every item of the collection becomes one condition value.</summary>
    public ConditionExpression(string attributeName, ConditionOperator conditionOperator, System.Collections.ICollection values)
        : this(attributeName, conditionOperator)
    {
        foreach (var value in values)
        {
            Values.Add(value);
        }
    }

    public string AttributeName { get; set; } = string.Empty;

    public ConditionOperator Operator { get; set; }

    public List<object?> Values { get; } = new();

    public object? Value
    {
        get => Values.Count > 0 ? Values[0] : null;
        set
        {
            Values.Clear();
            Values.Add(value);
        }
    }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.LinkEntity.</summary>
public sealed class LinkEntity
{
    public LinkEntity()
    {
    }

    public LinkEntity(
        string linkFromEntityName,
        string linkToEntityName,
        string linkFromAttributeName,
        string linkToAttributeName,
        JoinOperator joinOperator)
    {
        LinkFromEntityName = linkFromEntityName;
        LinkToEntityName = linkToEntityName;
        LinkFromAttributeName = linkFromAttributeName;
        LinkToAttributeName = linkToAttributeName;
        JoinOperator = joinOperator;
    }

    public string LinkFromEntityName { get; set; } = string.Empty;

    public string LinkToEntityName { get; set; } = string.Empty;

    public string LinkFromAttributeName { get; set; } = string.Empty;

    public string LinkToAttributeName { get; set; } = string.Empty;

    public string? EntityAlias { get; set; }

    public JoinOperator JoinOperator { get; set; } = JoinOperator.Inner;

    public ColumnSet Columns { get; set; } = new(false);

    public FilterExpression LinkCriteria { get; set; } = new();

    public List<LinkEntity> LinkEntities { get; } = new();

    /// <summary>Sort on this link's columns, like the SDK's LinkEntity.Orders.</summary>
    public List<OrderExpression> Orders { get; } = new();

    public LinkEntity AddLink(
        string linkToEntityName,
        string linkFromAttributeName,
        string linkToAttributeName,
        JoinOperator joinOperator = JoinOperator.Inner)
    {
        var link = new LinkEntity(LinkToEntityName, linkToEntityName, linkFromAttributeName, linkToAttributeName, joinOperator);
        LinkEntities.Add(link);
        return link;
    }
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.OrderExpression.</summary>
public sealed class OrderExpression
{
    public OrderExpression()
    {
    }

    public OrderExpression(string attributeName, OrderType orderType)
    {
        AttributeName = attributeName;
        OrderType = orderType;
    }

    public string AttributeName { get; set; } = string.Empty;

    public OrderType OrderType { get; set; } = OrderType.Ascending;
}

/// <summary>Mirror of Microsoft.Xrm.Sdk.Query.PagingInfo.</summary>
public sealed class PagingInfo
{
    public int Count { get; set; }

    public int PageNumber { get; set; } = 1;

    public string? PagingCookie { get; set; }

    public bool ReturnTotalRecordCount { get; set; }
}

public enum LogicalOperator
{
    And,
    Or
}

public enum JoinOperator
{
    Inner,
    LeftOuter,
    Natural
}

public enum OrderType
{
    Ascending,
    Descending
}

/// <summary>
/// The subset of Microsoft.Xrm.Sdk.Query.ConditionOperator that ISV pages use.
/// Unknown operators are rejected loudly by the FetchXML translator instead of being ignored.
/// </summary>
public enum ConditionOperator
{
    Equal,
    NotEqual,
    In,
    NotIn,
    Like,
    NotLike,
    BeginsWith,
    DoesNotBeginWith,
    EndsWith,
    DoesNotEndWith,
    Contains,
    DoesNotContain,
    Null,
    NotNull,
    GreaterThan,
    LessThan,
    GreaterEqual,
    LessEqual,
    Between,
    On,
    OnOrAfter,
    OnOrBefore,
    Yesterday,
    Today,
    Tomorrow,
    Last7Days,
    Next7Days,
    LastWeek,
    ThisWeek,
    NextWeek,
    LastMonth,
    ThisMonth,
    NextMonth,
    LastYear,
    ThisYear,
    NextYear,
    LastXHours,
    NextXHours,
    LastXDays,
    NextXDays,
    LastXWeeks,
    NextXWeeks,
    LastXYears,
    NextXYears,
    OlderThanXMinutes,
    OlderThanXHours,
    OlderThanXDays,
    OlderThanXWeeks,
    OlderThanXYears,
    EqualUserTeams,
    EqualUserOrUserTeams,

    // Appended after the original members so existing numeric values do not change.
    EqualUserId,
    NotEqualUserId,
    EqualBusinessId,
    NotEqualBusinessId,
    EqualUserLanguage,
    NotBetween,
    LastXMonths,
    NextXMonths,
    OlderThanXMonths
}
