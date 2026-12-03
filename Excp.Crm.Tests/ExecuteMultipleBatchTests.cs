using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.WebApi;

namespace Excp.Crm.Tests;

/// <summary>ExecuteMultiple sends its writes as $batch posts, with the SDK's result semantics.</summary>
public class ExecuteMultipleBatchTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid AccountId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    private static FakeCrmHandler AddContacts(FakeCrmHandler crm)
        => crm.WithBatch()
            .WithEntity("account", "accounts", "accountid")
            .WithEntity("contact", "contacts", "contactid",
                ("contactid", "Uniqueidentifier"), ("fullname", "String"), ("parentcustomerid", "Customer"), ("new_alias", "String"))
            .OnGet("EntityDefinitions(LogicalName='contact')/ManyToOneRelationships",
                """
                {"value":[
                  {"ReferencingAttribute":"parentcustomerid","ReferencedEntity":"account","ReferencingEntityNavigationPropertyName":"parentcustomerid_account"}]}
                """)
            .On("POST", "api/data/v9.0/contacts", (_, body) =>
            {
                if (body!.Contains("bad", StringComparison.Ordinal))
                {
                    return FakeCrmHandler.Json("""{"error":{"code":"0x80040237","message":"Duplicate name"}}""", HttpStatusCode.BadRequest);
                }

                var response = FakeCrmHandler.NoContent();
                response.Headers.Add("OData-EntityId", $"https://crm.test/x/api/data/v9.0/contacts({ContactId})");
                return response;
            })
            .On("PATCH", "api/data/v9.0/contacts(", (_, body) => body!.Contains("bad", StringComparison.Ordinal)
                ? FakeCrmHandler.Json("""{"error":{"code":"0x80040265","message":"Plug-in said no"}}""", HttpStatusCode.BadRequest)
                : FakeCrmHandler.NoContent())
            .On("DELETE", "api/data/v9.0/contacts(", (_, _) => FakeCrmHandler.NoContent());

    private static ExecuteMultipleRequest Multiple(bool continueOnError, bool returnResponses, params OrganizationRequest[] requests)
    {
        var multiple = new ExecuteMultipleRequest
        {
            Settings = new ExecuteMultipleSettings { ContinueOnError = continueOnError, ReturnResponses = returnResponses }
        };
        multiple.Requests.AddRange(requests);
        return multiple;
    }

    private static List<RecordedRequest> Batches(FakeCrmHandler crm)
        => crm.Requests.Where(request => request.Method == "POST" && request.Path.EndsWith("$batch", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Creates_updates_and_deletes_go_to_crm_in_one_batch()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: false, returnResponses: true,
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "Yara", ["parentcustomerid"] = new EntityReference("account", AccountId) } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "Yara Ali" } },
            new DeleteRequest { Target = new EntityReference("contact", ContactId) }));

        var batch = Assert.Single(Batches(crm));
        Assert.Null(batch.Prefer);
        Assert.Contains($"POST {crm.OrgUrl}api/data/v9.0/contacts HTTP/1.1", batch.Body);
        Assert.Contains($"PATCH {crm.OrgUrl}api/data/v9.0/contacts({ContactId}) HTTP/1.1", batch.Body);
        Assert.Contains($"DELETE {crm.OrgUrl}api/data/v9.0/contacts({ContactId}) HTTP/1.1", batch.Body);
        Assert.Contains("\"parentcustomerid_account@odata.bind\":\"/accounts(" + AccountId + ")\"", batch.Body);
        Assert.Contains("Content-ID: 3", batch.Body);
        Assert.Equal("*", Assert.Single(crm.Requests, request => request.Method == "PATCH").IfMatch);

        Assert.False(response.IsFaulted);
        Assert.Equal(new[] { 0, 1, 2 }, response.Responses.Select(item => item.RequestIndex).ToArray());
        Assert.Equal(ContactId, Assert.IsType<CreateResponse>(response.Responses[0].Response).id);
        Assert.IsType<OrganizationResponse>(response.Responses[1].Response);
    }

    [Fact]
    public void Continue_on_error_asks_crm_to_run_every_request_and_reports_each_fault()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: true, returnResponses: true,
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "ok" } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "bad" } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "ok again" } }));

        Assert.Equal("odata.continue-on-error", Assert.Single(Batches(crm)).Prefer);
        Assert.True(response.IsFaulted);
        Assert.Equal(new[] { 0, 1, 2 }, response.Responses.Select(item => item.RequestIndex).ToArray());
        var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(response.Responses[1].Fault);
        Assert.Equal(unchecked((int)0x80040265), fault.Detail.ErrorCode);
        Assert.Contains("Plug-in said no", response.Responses[1].Fault!.Message);
        Assert.NotNull(response.Responses[2].Response);
    }

    [Fact]
    public void Without_continue_on_error_nothing_runs_after_the_first_fault()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: false, returnResponses: false,
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "ok" } },
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "bad" } },
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "never" } },
            new WhoAmIRequest()));

        var fault = Assert.Single(response.Responses);
        Assert.Equal(1, fault.RequestIndex);
        Assert.DoesNotContain(crm.Requests, request => request.Body?.Contains("never", StringComparison.Ordinal) == true && request.Method == "POST" && !request.Path.EndsWith("$batch", StringComparison.Ordinal));
        Assert.DoesNotContain(crm.Requests, request => request.Path.Contains("WhoAmI", StringComparison.Ordinal));
    }

    [Fact]
    public void Stopped_batch_with_the_failures_status_on_the_whole_response_is_still_read()
    {
        // Seen on the real Mueen CRM 9.0 test org: without continue-on-error the $batch answer is
        // HTTP 404 (the failed request's status) with a normal multipart body (204, then 404).
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: false, returnResponses: true,
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "ok" } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "bad" } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "never" } }));

        Assert.Equal(new[] { 0, 1 }, response.Responses.Select(item => item.RequestIndex).ToArray());
        Assert.NotNull(response.Responses[0].Response);
        var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(response.Responses[1].Fault);
        Assert.Equal(unchecked((int)0x80040265), fault.Detail.ErrorCode);
        Assert.DoesNotContain(crm.Requests, request => request.Body == "{\"fullname\":\"never\"}");
    }

    [Fact]
    public void Multipart_error_body_with_a_json_content_type_is_still_read()
    {
        var (service, crm, _) = TestCrm.Create();
        // Registered before AddContacts so it answers instead of the simulated $batch.
        crm.On("POST", "$batch", (_, _) =>
        {
            const string body =
                "--batchresponse_x\r\n" +
                "Content-Type: application/http\r\n" +
                "Content-Transfer-Encoding: binary\r\n\r\n" +
                "HTTP/1.1 404 Not Found\r\n" +
                "Content-Type: application/json; odata.metadata=minimal\r\n\r\n" +
                "{\"error\":{\"code\":\"0x80040217\",\"message\":\"contact Does Not Exist\"}}\r\n" +
                "--batchresponse_x--\r\n";
            return FakeCrmHandler.Json(body, HttpStatusCode.NotFound);
        });
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: false, returnResponses: true,
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "x" } }));

        var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(Assert.Single(response.Responses).Fault);
        Assert.Equal(-2147220969, fault.Detail.ErrorCode);
    }

    [Fact]
    public void More_than_a_thousand_requests_are_split_into_batches_of_a_thousand()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);
        var updates = Enumerable.Range(0, 1500)
            .Select(index => (OrganizationRequest)new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = $"n{index}" } })
            .ToArray();

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: true, returnResponses: true, updates));

        var batches = Batches(crm);
        Assert.Equal(2, batches.Count);
        Assert.Contains("Content-ID: 1000\r\n", batches[0].Body);
        Assert.DoesNotContain("Content-ID: 1001\r\n", batches[0].Body);
        Assert.Contains("Content-ID: 500\r\n", batches[1].Body);
        Assert.Equal(1500, response.Responses.Count);
        Assert.Equal(1499, response.Responses[^1].RequestIndex);
    }

    [Fact]
    public void Requests_that_cannot_be_batched_run_on_their_own_in_order()
    {
        var (service, crm, _) = TestCrm.Create();
        var userId = Guid.NewGuid();
        AddContacts(crm)
            .OnGet("WhoAmI", $$"""{"UserId":"{{userId}}","BusinessUnitId":"{{Guid.NewGuid()}}","OrganizationId":"{{Guid.NewGuid()}}"}""")
            .OnGet($"contacts({ContactId})?$select=_parentcustomerid_value",
                $$"""{"_parentcustomerid_value":"{{AccountId}}","_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"account"}""")
            .On("DELETE", "/$ref", (_, _) => FakeCrmHandler.NoContent());

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: false, returnResponses: true,
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "a" } },
            new WhoAmIRequest(),
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "b", ["parentcustomerid"] = null } },
            new CreateRequest { Target = new Entity("contact") { ["fullname"] = "c" } }));

        Assert.Equal(new[] { 0, 1, 2, 3 }, response.Responses.Select(item => item.RequestIndex).ToArray());
        Assert.Equal(userId, Assert.IsType<WhoAmIResponse>(response.Responses[1].Response).UserId);
        Assert.Equal(2, Batches(crm).Count);
        // The update that clears a lookup ran directly: PATCH, then DELETE of the reference.
        Assert.Contains(crm.Requests, request => request.Method == "DELETE" && request.Path.EndsWith("parentcustomerid_account/$ref", StringComparison.Ordinal));
        var order = crm.Requests.Select(request => request.Path).ToList();
        Assert.True(order.FindIndex(path => path.Contains("WhoAmI", StringComparison.Ordinal))
                    < order.FindLastIndex(path => path.EndsWith("$batch", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_request_whose_payload_cannot_be_built_is_a_fault_and_the_rest_still_run()
    {
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);

        var response = (ExecuteMultipleResponse)service.Execute(Multiple(continueOnError: true, returnResponses: false,
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "a" } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["c.name"] = new AliasedValue("account", "name", "x") } },
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "b" } }));

        var fault = Assert.Single(response.Responses);
        Assert.Equal(1, fault.RequestIndex);
        Assert.IsType<InvalidOperationException>(fault.Fault);
        Assert.Equal(2, Batches(crm).Count);
    }

    [Fact]
    public void Mueen_bulk_update_shape_works_unchanged()
    {
        // Same shape as Mueen.API CRMService.UpdateBulkEntiteies: RequestId per request,
        // IsFaulted, Responses[0].Fault.Message, faulted indexes mapped back through RequestIndex.
        var (service, crm, _) = TestCrm.Create();
        AddContacts(crm);
        var multiple = new ExecuteMultipleRequest
        {
            Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = true },
            Requests = new OrganizationRequestCollection()
        };
        var requests = new[] { "a", "bad", "c" }
            .Select(name => new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = name }, RequestId = Guid.NewGuid() })
            .ToList();
        multiple.Requests.AddRange(requests);

        var response = (ExecuteMultipleResponse)service.Execute(multiple);

        Assert.True(response.IsFaulted);
        var faulted = response.Responses.First(item => item.Fault != null);
        Assert.Contains("Plug-in said no", faulted.Fault!.Message);
        Assert.Equal(requests[1].RequestId, ((UpdateRequest)multiple.Requests[faulted.RequestIndex]).RequestId);
    }

    [Fact]
    public void A_failed_batch_post_throws_like_an_sdk_request_level_fault()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.On("POST", "$batch", """{"error":{"code":"0x8004b500","message":"Batch rejected"}}""", HttpStatusCode.BadRequest);
        AddContacts(crm);

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(Multiple(continueOnError: true, returnResponses: true,
            new UpdateRequest { Target = new Entity("contact", ContactId) { ["fullname"] = "a" } })));

        Assert.Contains("Batch rejected", error.Message);
    }

    [Fact]
    public void Batch_response_parser_reads_headers_bodies_and_change_sets()
    {
        const string body =
            "--batchresponse_1\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n\r\n" +
            "HTTP/1.1 204 No Content\r\n" +
            "OData-EntityId: https://crm.test/x/api/data/v9.0/contacts(c0000000-0000-0000-0000-000000000001)\r\n\r\n\r\n" +
            "--batchresponse_1\r\n" +
            "Content-Type: multipart/mixed; boundary=changesetresponse_2\r\n\r\n" +
            "--changesetresponse_2\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n" +
            "Content-ID: 2\r\n\r\n" +
            "HTTP/1.1 400 Bad Request\r\n" +
            "Content-Type: application/json; odata.metadata=minimal\r\n\r\n" +
            "{\"error\":{\"code\":\"0x80040265\",\"message\":\"No\"}}\r\n" +
            "--changesetresponse_2--\r\n" +
            "--batchresponse_1\r\n" +
            "Content-Type: application/http\r\n\r\n" +
            "HTTP/1.1 204 No Content\r\n\r\n" +
            "--batchresponse_1--\r\n";

        var results = CrmWebApiClient.ParseBatchResponses(body, "batchresponse_1");

        Assert.Equal(new[] { 204, 400, 204 }, results.Select(result => result.StatusCode).ToArray());
        Assert.True(CrmWebApiClient.TryGetCreatedId(results[0], out var id));
        Assert.Equal(ContactId, id);
        Assert.Equal("No", Assert.IsType<FaultException<OrganizationServiceFault>>(results[1].ToException()).Detail.Message);
        Assert.Empty(results[2].Body);
    }
}
