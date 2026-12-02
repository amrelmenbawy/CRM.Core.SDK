using Excp.Crm.Sdk;
using Excp.Crm.WebApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Excp.Crm.Tests;

public class CrmLayerSetupTests
{
    [Theory]
    [InlineData("9.0", "v9.0")]
    [InlineData("v9.1", "v9.1")]
    [InlineData("8.2", "v8.2")]
    [InlineData(null, "v9.0")]
    [InlineData("", "v9.0")]
    public void ApiVersion_parses_to_url_segment(string? configured, string expected)
        => Assert.Equal(expected, CrmApiVersion.Parse(configured).Segment);

    [Theory]
    [InlineData("10.0")]
    [InlineData("nine")]
    [InlineData("9")]
    public void ApiVersion_rejects_unknown_values(string configured)
        => Assert.Throws<InvalidOperationException>(() => CrmApiVersion.Parse(configured));

    [Fact]
    public void Require_throws_for_older_versions_only()
    {
        CrmApiVersion.Parse("9.1").Require(9, 0, "Feature");
        Assert.Throws<NotSupportedException>(() => CrmApiVersion.Parse("8.2").Require(9, 0, "Feature"));
    }

    [Fact]
    public void AddExcpCrm_registers_the_layer_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Crm:Url"] = "https://crm.test/setup-org",
                ["Crm:ApiVersion"] = "9.1",
                ["Crm:UseWindowsAuthentication"] = "false"
            })
            .Build();
        using var provider = new ServiceCollection().AddExcpCrm(configuration).BuildServiceProvider();
        using var scope = provider.CreateScope();

        var client = scope.ServiceProvider.GetRequiredService<CrmWebApiClient>();
        var service = scope.ServiceProvider.GetRequiredService<IOrganizationService>();
        var factory = scope.ServiceProvider.GetRequiredService<ICrmServiceFactory>();

        Assert.Equal("api/data/v9.1", client.ApiPath);
        Assert.IsType<WebApiOrganizationService>(service);
        Assert.Same(service, factory.Service);
        Assert.Same(service, factory.GetService(false));
        Assert.Same(service, factory.GetService(null));
        Assert.Throws<NotSupportedException>(() => factory.GetService(true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a url")]
    public void AddExcpCrm_fails_fast_without_a_valid_url(string? url)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Crm:Url"] = url })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddExcpCrm(configuration));
    }

    [Fact]
    public void Service_account_options_build_a_network_credential()
    {
        var options = new CrmConnectionOptions
        {
            ServiceAccount = new CrmServiceAccountOptions { Domain = "MUEEN", UserName = "svc-isv", Password = "secret" }
        };

        var credential = options.GetServiceAccountCredential();

        Assert.NotNull(credential);
        Assert.Equal("MUEEN", credential!.Domain);
        Assert.Equal("svc-isv", credential.UserName);
        Assert.Null(new CrmConnectionOptions().GetServiceAccountCredential());
    }
}
