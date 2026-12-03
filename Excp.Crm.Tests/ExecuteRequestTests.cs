using System.Net;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Metadata;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Tests;

/// <summary>Execute(...) message shapes against the Web API, request by request.</summary>
public class ExecuteRequestTests
{
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("e0000000-0000-0000-0000-000000000001");
    private static readonly Guid BusinessUnitId = Guid.Parse("b0000000-0000-0000-0000-000000000001");
    private static readonly Guid TeamId = Guid.Parse("f0000000-0000-0000-0000-000000000001");

    [Fact]
    public void CalculateRollupField_is_called_as_a_get_function_and_returns_the_entity()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("accountid", "Uniqueidentifier"), ("new_total", "Money"))
            .OnGet("CalculateRollupField(",
                $$"""{"accountid":"{{AccountId}}","new_total":250.5,"new_total@OData.Community.Display.V1.FormattedValue":"$250.50"}""");

        var response = Assert.IsType<CalculateRollupFieldResponse>(service.Execute(new CalculateRollupFieldRequest
        {
            Target = new EntityReference("account", AccountId),
            FieldName = "new_total"
        }));

        var call = Assert.Single(crm.Requests, request => request.Path.Contains("CalculateRollupField", StringComparison.Ordinal));
        Assert.Equal("GET", call.Method);
        Assert.Equal(
            $"api/data/v9.0/CalculateRollupField(Target=@target,FieldName=@field)?@target={{'@odata.id':'accounts({AccountId})'}}&@field='new_total'",
            call.Path);
        Assert.Equal(250.5m, Assert.IsType<Money>(response.Entity["new_total"]).Value);
        Assert.Equal(AccountId, response.Entity.Id);
        Assert.Equal(250.5m, response.CalculateRollupField);
    }

    [Fact]
    public void SetBusinessSystemUser_calls_the_action_bound_to_the_user_with_entity_parameters()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("systemuser", "systemusers", "systemuserid")
            .On("POST", "Microsoft.Dynamics.CRM.SetBusinessSystemUser", (_, _) => FakeCrmHandler.NoContent());

        service.Execute(new SetBusinessSystemUserRequest
        {
            UserId = UserId,
            BusinessId = BusinessUnitId,
            ReassignPrincipal = new EntityReference("systemuser", UserId)
        });

        var post = Assert.Single(crm.Requests, request => request.Method == "POST");
        Assert.Equal($"api/data/v9.0/systemusers({UserId})/Microsoft.Dynamics.CRM.SetBusinessSystemUser", post.Path);
        Assert.Equal(
            $"{{\"BusinessUnit\":{{\"@odata.type\":\"Microsoft.Dynamics.CRM.businessunit\",\"businessunitid\":\"{BusinessUnitId}\"}}," +
            $"\"ReassignPrincipal\":{{\"@odata.type\":\"Microsoft.Dynamics.CRM.systemuser\",\"systemuserid\":\"{UserId}\"}}}}",
            post.Body);
    }

    [Fact]
    public void SetBusinessSystemUser_without_a_principal_is_rejected_before_calling_crm()
    {
        var (service, crm, _) = TestCrm.Create();

        Assert.Throws<ArgumentException>(() => service.Execute(new SetBusinessSystemUserRequest { UserId = UserId, BusinessId = BusinessUnitId }));
        Assert.Empty(crm.Requests);
    }

    [Fact]
    public void ExecuteWorkflow_posts_the_entity_id_and_returns_the_system_job_id()
    {
        var (service, crm, _) = TestCrm.Create();
        var workflowId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        crm.WithEntity("workflow", "workflows", "workflowid")
            .On("POST", "Microsoft.Dynamics.CRM.ExecuteWorkflow", $$"""{"Id":"{{jobId}}"}""");

        var response = Assert.IsType<ExecuteWorkflowResponse>(service.Execute(
            new ExecuteWorkflowRequest { WorkflowId = workflowId, EntityId = AccountId }));

        var post = Assert.Single(crm.Requests, request => request.Method == "POST");
        Assert.Equal($"api/data/v9.0/workflows({workflowId})/Microsoft.Dynamics.CRM.ExecuteWorkflow", post.Path);
        Assert.Equal($"{{\"EntityId\":\"{AccountId}\"}}", post.Body);
        Assert.Equal(jobId, response.Id);
    }

    [Theory]
    [InlineData(2, "{\"statecode\":1,\"statuscode\":2}")]
    [InlineData(-1, "{\"statecode\":1}")]
    public void SetState_updates_state_and_status_and_leaves_status_minus_one_to_crm(int status, string expectedBody)
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid")
            .On("PATCH", $"accounts({AccountId})", (_, _) => FakeCrmHandler.NoContent());

        service.Execute(new SetStateRequest
        {
            Entity = new EntityReference("account", AccountId),
            State = new OptionSetValue(1),
            Status = new OptionSetValue(status)
        });

        Assert.Equal(expectedBody, Assert.Single(crm.Requests, request => request.Method == "PATCH").Body);
    }

    [Fact]
    public void AddMembersTeam_posts_users_to_the_action_bound_to_the_team()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("team", "teams", "teamid")
            .On("POST", "Microsoft.Dynamics.CRM.AddMembersTeam", (_, _) => FakeCrmHandler.NoContent());

        service.Execute(new AddMembersTeamRequest { TeamId = TeamId, MemberIds = new[] { UserId } });

        var post = Assert.Single(crm.Requests, request => request.Method == "POST");
        Assert.Equal($"api/data/v9.0/teams({TeamId})/Microsoft.Dynamics.CRM.AddMembersTeam", post.Path);
        Assert.Equal($"{{\"Members\":[{{\"@odata.type\":\"Microsoft.Dynamics.CRM.systemuser\",\"systemuserid\":\"{UserId}\"}}]}}", post.Body);
    }

    [Fact]
    public void RetrieveAttribute_maps_picklist_labels_and_options()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid", ("industrycode", "Picklist"))
            .OnGet("Attributes(LogicalName='industrycode')/Microsoft.Dynamics.CRM.PicklistAttributeMetadata",
                """
                {"LogicalName":"industrycode","AttributeType":"Picklist",
                 "DisplayName":{"LocalizedLabels":[{"Label":"Industry","LanguageCode":1033},{"Label":"الصناعة","LanguageCode":1025}],
                                "UserLocalizedLabel":{"Label":"Industry","LanguageCode":1033}},
                 "Description":{"LocalizedLabels":[]},
                 "OptionSet":{"Options":[
                   {"Value":1,"Label":{"LocalizedLabels":[{"Label":"Accounting","LanguageCode":1033}]}},
                   {"Value":2,"Label":{"LocalizedLabels":[{"Label":"Agriculture","LanguageCode":1033}]}}]}}
                """);

        var response = Assert.IsType<RetrieveAttributeResponse>(service.Execute(
            new RetrieveAttributeRequest { EntityLogicalName = "account", LogicalName = "industrycode" }));

        var metadata = Assert.IsType<PicklistAttributeMetadata>(response.AttributeMetadata);
        Assert.Equal("industrycode", metadata.LogicalName);
        Assert.Equal("Industry", metadata.DisplayName.UserLocalizedLabel!.Label);
        Assert.Equal(2, metadata.DisplayName.LocalizedLabels.Count);
        Assert.Equal(new int?[] { 1, 2 }, metadata.OptionSet!.Options.Select(option => option.Value).ToArray());
        Assert.Equal("Agriculture", metadata.OptionSet.Options[1].Label.LocalizedLabels[0].Label);
    }

    private static ExecuteMultipleRequest ThreeCreates(bool continueOnError, bool returnResponses)
    {
        var request = new ExecuteMultipleRequest
        {
            Settings = new ExecuteMultipleSettings { ContinueOnError = continueOnError, ReturnResponses = returnResponses }
        };
        request.Requests.Add(new CreateRequest { Target = new Entity("account") { ["name"] = "ok 1" } });
        request.Requests.Add(new CreateRequest { Target = new Entity("account") { ["name"] = "bad" } });
        request.Requests.Add(new CreateRequest { Target = new Entity("account") { ["name"] = "ok 2" } });
        return request;
    }

    private static FakeCrmHandler AddAccountCreate(FakeCrmHandler crm)
        => crm.WithBatch()
            .WithEntity("account", "accounts", "accountid", ("name", "String"))
            .On("POST", "api/data/v9.0/accounts", (_, body) =>
            {
                if (body!.Contains("bad", StringComparison.Ordinal))
                {
                    return FakeCrmHandler.Json("""{"error":{"code":"0x80040237","message":"Duplicate name"}}""", HttpStatusCode.BadRequest);
                }

                var response = FakeCrmHandler.NoContent();
                response.Headers.Add("OData-EntityId", $"https://crm.test/x/api/data/v9.0/accounts({Guid.NewGuid()})");
                return response;
            });

    [Fact]
    public void ExecuteMultiple_stops_at_the_first_fault_unless_continue_on_error()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccountCreate(crm);

        var stopped = Assert.IsType<ExecuteMultipleResponse>(service.Execute(ThreeCreates(continueOnError: false, returnResponses: true)));
        var continued = Assert.IsType<ExecuteMultipleResponse>(service.Execute(ThreeCreates(continueOnError: true, returnResponses: true)));

        Assert.Equal(new[] { 0, 1 }, stopped.Responses.Select(item => item.RequestIndex).ToArray());
        Assert.NotNull(stopped.Responses[0].Response);
        Assert.Contains("Duplicate name", stopped.Responses[1].Fault!.Message);
        Assert.True(stopped.IsFaulted);
        Assert.Equal(new[] { 0, 1, 2 }, continued.Responses.Select(item => item.RequestIndex).ToArray());
        Assert.IsType<CreateResponse>(continued.Responses[2].Response);
    }

    [Fact]
    public void ExecuteMultiple_without_return_responses_reports_faults_only()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccountCreate(crm);

        var response = Assert.IsType<ExecuteMultipleResponse>(service.Execute(ThreeCreates(continueOnError: true, returnResponses: false)));

        var fault = Assert.Single(response.Responses);
        Assert.Equal(1, fault.RequestIndex);
        Assert.NotNull(fault.Fault);
    }

    [Fact]
    public async Task ExecuteMultiple_propagates_the_callers_cancellation()
    {
        var (service, crm, _) = TestCrm.Create();
        AddAccountCreate(crm);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExecuteAsync(ThreeCreates(continueOnError: true, returnResponses: true), cancellation.Token));
        Assert.Empty(crm.Requests);
    }

    [Fact]
    public void Bare_OrganizationRequest_is_normalized_to_the_typed_request()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("account", "accounts", "accountid")
            .On("DELETE", $"accounts({AccountId})", (_, _) => FakeCrmHandler.NoContent());
        var request = new OrganizationRequest("Delete") { ["Target"] = new EntityReference("account", AccountId) };

        service.Execute(request);

        Assert.Equal($"api/data/v9.0/accounts({AccountId})", Assert.Single(crm.Requests, r => r.Method == "DELETE").Path);
    }

    [Fact]
    public void Unsupported_request_throws_instead_of_doing_nothing()
    {
        var (service, _, _) = TestCrm.Create();

        Assert.Throws<NotSupportedException>(() => service.Execute(new OrganizationRequest("QualifyLead")));
    }

    private static (Excp.Crm.WebApi.WebApiOrganizationService Service, FakeCrmHandler Crm) ServiceWithTimeSlots()
    {
        var serviceId = AccountId;
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("new_service", "new_services", "new_serviceid", ("new_serviceid", "Uniqueidentifier"), ("new_name", "String"))
            .WithEntity("new_timeslot", "new_timeslots", "new_timeslotid",
                ("new_timeslotid", "Uniqueidentifier"), ("new_name", "String"), ("new_hours", "Integer"))
            .OnGet("EntityDefinitions(LogicalName='new_service')/ManyToManyRelationships",
                """
                {"value":[{"SchemaName":"new_new_timeslot_new_service",
                  "Entity1LogicalName":"new_timeslot","Entity2LogicalName":"new_service",
                  "Entity1NavigationPropertyName":"new_new_timeslot_new_service",
                  "Entity2NavigationPropertyName":"new_new_timeslot_new_service"}]}
                """)
            .OnGet("new_new_timeslot_new_service?$skiptoken=2",
                $$"""{"value":[{"new_timeslotid":"{{Guid.NewGuid()}}","new_name":"C","new_hours":8}]}""")
            .OnGet($"new_services({serviceId})/new_new_timeslot_new_service",
                $$"""
                {"value":[
                  {"new_timeslotid":"{{Guid.NewGuid()}}","new_name":"A","new_hours":4},
                  {"new_timeslotid":"{{Guid.NewGuid()}}","new_name":"B","new_hours":3},
                  {"new_timeslotid":"{{Guid.NewGuid()}}","new_name":"D","new_hours":1}],
                 "@odata.nextLink":"{{crm.OrgUrl}}api/data/v9.0/new_services({{serviceId}})/new_new_timeslot_new_service?$skiptoken=2"}
                """)
            .OnGet($"new_services({serviceId})", $$"""{"new_serviceid":"{{serviceId}}","new_name":"Cleaning"}""");
        return (service, crm);
    }

    [Fact]
    public void Retrieve_with_related_entities_follows_next_links_then_filters_orders_and_limits()
    {
        var (service, _) = ServiceWithTimeSlots();
        // Filter and sort on a column the caller did not select: both must still apply.
        var slots = new QueryExpression("new_timeslot") { ColumnSet = new ColumnSet("new_name"), TopCount = 2 };
        slots.Criteria.AddCondition("new_hours", ConditionOperator.GreaterThan, 2);
        slots.AddOrder("new_hours", OrderType.Ascending);
        var request = new RetrieveRequest
        {
            Target = new EntityReference("new_service", AccountId),
            ColumnSet = new ColumnSet("new_name"),
            RelatedEntitiesQuery = { [new Relationship("new_new_timeslot_new_service")] = slots }
        };

        var response = Assert.IsType<RetrieveResponse>(service.Execute(request));

        Assert.Equal("Cleaning", response.Entity["new_name"]);
        var related = response.Entity.RelatedEntities[new Relationship("new_new_timeslot_new_service")];
        Assert.Equal(new[] { "B", "A" }, related.Entities.Select(entity => (string)entity["new_name"]!).ToArray());
        Assert.All(related.Entities, entity => Assert.False(entity.Contains("new_hours")));
    }

    [Fact]
    public void Related_query_with_an_operator_the_memory_filter_cannot_evaluate_throws()
    {
        var (service, _) = ServiceWithTimeSlots();
        var slots = new QueryExpression("new_timeslot") { ColumnSet = new ColumnSet("new_name") };
        slots.Criteria.AddCondition("createdon", ConditionOperator.LastXDays, 3);
        var request = new RetrieveRequest
        {
            Target = new EntityReference("new_service", AccountId),
            ColumnSet = new ColumnSet("new_name"),
            RelatedEntitiesQuery = { [new Relationship("new_new_timeslot_new_service")] = slots }
        };

        Assert.Throws<NotSupportedException>(() => service.Execute(request));
    }
}
