using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Tests;

/// <summary>SDK-shaped members that migrated code calls directly, with no CRM involved.</summary>
public class SdkTypeTests
{
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    [Fact]
    public void Attribute_names_are_case_insensitive_and_contains_works_like_the_sdk()
    {
        var entity = new Entity("account", AccountId) { ["Name"] = "Contoso" };

        var hasName = entity.Attributes.Contains("name");
        var hasRevenue = entity.Attributes.Contains("revenue");

        Assert.True(hasName);
        Assert.False(hasRevenue);
        Assert.True(entity.Contains("NAME"));
        Assert.Equal("Contoso", entity.GetAttributeValue<string>("name"));
        Assert.Null(entity.GetAttributeValue<string>("revenue"));
        Assert.Equal(0, entity.GetAttributeValue<int>("numberofemployees"));
    }

    [Fact]
    public void ToEntityReference_carries_the_logical_name_and_id()
    {
        var reference = new Entity("account", AccountId).ToEntityReference();

        Assert.Equal("account", reference.LogicalName);
        Assert.Equal(AccountId, reference.Id);
        Assert.Null(reference.Name);
    }

    [Fact]
    public void Entity_collection_constructor_copies_the_list_and_the_indexer_reads_and_writes()
    {
        var source = new List<Entity> { new("account"), new("contact") };
        var collection = new EntityCollection(source);
        source.Clear();

        Assert.Equal(2, collection.Entities.Count);
        Assert.Equal("contact", collection[1].LogicalName);
        collection[0] = new Entity("lead");
        Assert.Equal("lead", collection.Entities[0].LogicalName);
        Assert.False(new EntityCollection().MoreRecords);
        Assert.Empty(new EntityCollection().Entities);
    }

    [Fact]
    public void Execute_multiple_is_faulted_only_when_an_item_failed()
    {
        var response = new ExecuteMultipleResponse();
        response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = 0, Response = new OrganizationResponse() });
        Assert.False(response.IsFaulted);

        response.Responses.Add(new ExecuteMultipleResponseItem { RequestIndex = 1, Fault = new InvalidOperationException("x") });
        Assert.True(response.IsFaulted);
    }

    [Fact]
    public void Workflow_and_rollup_responses_read_their_results_safely()
    {
        var jobId = Guid.NewGuid();
        var workflow = new ExecuteWorkflowResponse();
        Assert.Equal(Guid.Empty, workflow.Id);
        workflow.Results["Id"] = jobId;
        Assert.Equal(jobId, workflow.Id);

        var rollup = new CalculateRollupFieldResponse();
        Assert.Equal(0m, rollup.CalculateRollupField);
        rollup.Results["CalculateRollupField"] = 42;
        Assert.Equal(42m, rollup.CalculateRollupField);
    }

    [Fact]
    public void Query_page_info_is_never_null_and_defaults_to_no_paging()
    {
        var expression = new QueryExpression("account");
        var byAttribute = new QueryByAttribute("account");

        Assert.NotNull(expression.PageInfo);
        Assert.Equal(0, expression.PageInfo.Count);
        Assert.Equal(1, expression.PageInfo.PageNumber);
        Assert.Null(expression.PageInfo.PagingCookie);
        Assert.NotNull(byAttribute.PageInfo);
        Assert.Equal("account", byAttribute.EntityName);
    }

    /// <summary>
    /// Microsoft.Xrm.Sdk.Query.ConditionOperator members in value order (0..89), from
    /// https://learn.microsoft.com/dotnet/api/microsoft.xrm.sdk.query.conditionoperator.
    /// </summary>
    private const string MicrosoftConditionOperators =
        "Equal NotEqual GreaterThan LessThan GreaterEqual LessEqual Like NotLike In NotIn Between NotBetween Null " +
        "NotNull Yesterday Today Tomorrow Last7Days Next7Days LastWeek ThisWeek NextWeek LastMonth ThisMonth " +
        "NextMonth On OnOrBefore OnOrAfter LastYear ThisYear NextYear LastXHours NextXHours LastXDays NextXDays " +
        "LastXWeeks NextXWeeks LastXMonths NextXMonths LastXYears NextXYears EqualUserId NotEqualUserId " +
        "EqualBusinessId NotEqualBusinessId ChildOf Mask NotMask MasksSelect Contains DoesNotContain " +
        "EqualUserLanguage NotOn OlderThanXMonths BeginsWith DoesNotBeginWith EndsWith DoesNotEndWith ThisFiscalYear " +
        "ThisFiscalPeriod NextFiscalYear NextFiscalPeriod LastFiscalYear LastFiscalPeriod LastXFiscalYears " +
        "LastXFiscalPeriods NextXFiscalYears NextXFiscalPeriods InFiscalYear InFiscalPeriod InFiscalPeriodAndYear " +
        "InOrBeforeFiscalPeriodAndYear InOrAfterFiscalPeriodAndYear EqualUserTeams EqualUserOrUserTeams Under " +
        "NotUnder UnderOrEqual Above AboveOrEqual EqualUserOrUserHierarchy EqualUserOrUserHierarchyAndTeams " +
        "OlderThanXYears OlderThanXWeeks OlderThanXDays OlderThanXHours OlderThanXMinutes ContainValues " +
        "DoesNotContainValues EqualRoleBusinessId";

    [Fact]
    public void Condition_operator_names_and_values_match_microsoft_xrm_sdk()
    {
        var expected = MicrosoftConditionOperators
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select((name, value) => $"{name}={value}")
            .ToArray();
        var actual = Enum.GetValues<ConditionOperator>()
            .OrderBy(value => (int)value)
            .Select(value => $"{value}={(int)value}")
            .ToArray();

        Assert.Equal(expected, actual);
        Assert.Equal(8, (int)ConditionOperator.In);
        Assert.Equal(49, (int)ConditionOperator.Contains);
    }

    [Fact]
    public void Condition_value_reads_the_first_value_and_setting_it_replaces_all()
    {
        var condition = new ConditionExpression("statecode", ConditionOperator.In, 0, 1);
        Assert.Equal(0, condition.Value);

        condition.Value = 2;
        Assert.Equal(new object?[] { 2 }, condition.Values.ToArray());
        Assert.Null(new ConditionExpression("x", ConditionOperator.Null).Value);
    }

    [Fact]
    public void Relationship_equality_ignores_case()
    {
        Assert.Equal(new Relationship("new_A_B"), new Relationship("new_a_b"));
        Assert.Equal(new Relationship("new_A_B").GetHashCode(), new Relationship("new_a_b").GetHashCode());
    }
}
