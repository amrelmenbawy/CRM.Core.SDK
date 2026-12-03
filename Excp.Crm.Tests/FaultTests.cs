using System.Net;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Tests;

/// <summary>
/// CRM errors surface as FaultException&lt;OrganizationServiceFault&gt; (so ported SDK catch blocks
/// keep working) that is also an HttpRequestException (so existing ISV catch blocks do too).
/// </summary>
public class FaultTests
{
    private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");

    [Fact]
    public void Crm_error_becomes_a_fault_with_code_inner_error_and_trace()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid")
            .On("DELETE", $"contacts({ContactId})", """
                {"error":{"code":"0x80040217","message":"contact With Id = 1 Does Not Exist",
                  "innererror":{"message":"contact With Id = 1 Does Not Exist","type":"System.ServiceModel.FaultException`1","stacktrace":"at Crm.Delete()"}}}
                """, HttpStatusCode.NotFound);

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Delete("contact", ContactId));

        Assert.Equal(-2147220969, error.Detail.ErrorCode);
        Assert.Equal("contact With Id = 1 Does Not Exist", error.Detail.Message);
        Assert.Equal("at Crm.Delete()", error.Detail.TraceText);
        Assert.Equal("contact With Id = 1 Does Not Exist", error.Detail.InnerFault!.Message);
        Assert.Equal("System.ServiceModel.FaultException`1", error.Detail.ErrorDetails["type"]);
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public void Ported_sdk_catch_blocks_and_existing_http_catch_blocks_both_catch_it()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.WithEntity("contact", "contacts", "contactid")
            .On("DELETE", $"contacts({ContactId})", """{"error":{"code":"0x80040217","message":"gone"}}""", HttpStatusCode.NotFound);

        var caughtAsFault = false;
        try
        {
            service.Delete("contact", ContactId);
        }
        catch (FaultException<OrganizationServiceFault>)
        {
            caughtAsFault = true;
        }

        var caughtAsHttp = false;
        try
        {
            service.Delete("contact", ContactId);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            caughtAsHttp = true;
        }

        Assert.True(caughtAsFault);
        Assert.True(caughtAsHttp);
    }

    [Fact]
    public void Non_crm_error_page_stays_a_plain_http_exception()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.On("GET", "EntityDefinitions(LogicalName='account')", "Service Unavailable", HttpStatusCode.ServiceUnavailable);

        var error = Assert.Throws<HttpRequestException>(() => service.RetrieveMultiple(new QueryExpression("account")));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Theory]
    [InlineData("0x80040217", -2147220969)]
    [InlineData("0X80040265", -2147220891)]
    [InlineData("-2147220969", -2147220969)]
    [InlineData("0x0", 0)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    public void Error_codes_parse_from_hex_or_decimal(string code, int? expected)
    {
        Assert.Equal(expected, OrganizationServiceFault.ParseErrorCode(code));
    }

    [Fact]
    public void Update_never_creates_a_missing_record()
    {
        var (service, crm, _) = TestCrm.Create();
        // CRM answers a PATCH with If-Match: * on a missing id with 404 instead of creating it.
        crm.WithEntity("contact", "contacts", "contactid", ("fullname", "String"))
            .On("PATCH", $"contacts({ContactId})", (request, _) => FakeCrmHandler.IfMatchOf(request) == "*"
                ? FakeCrmHandler.Json("""{"error":{"code":"0x80040217","message":"contact Does Not Exist"}}""", HttpStatusCode.NotFound)
                : FakeCrmHandler.NoContent());

        var error = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
            service.Update(new Entity("contact", ContactId) { ["fullname"] = "Yara" }));

        Assert.Equal(-2147220969, error.Detail.ErrorCode);
        Assert.Equal("*", Assert.Single(crm.Requests, request => request.Method == "PATCH").IfMatch);
    }
}
