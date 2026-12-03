using Excp.Crm.Sdk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Excp.Crm.WebApi;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the CRM layer from the "Crm" configuration section:
    /// <list type="bullet">
    /// <item><see cref="CrmConnectionOptions"/> (validated: Crm:Url must be absolute, Crm:ApiVersion must parse)</item>
    /// <item><see cref="CrmWebApiClient"/> as a singleton (one HttpClient for the app)</item>
    /// <item><see cref="IOrganizationService"/>, <see cref="IOrganizationServiceAsync"/> and <see cref="WebApiOrganizationService"/> (scoped, one instance)</item>
    /// <item><see cref="ICrmServiceFactory"/> (scoped)</item>
    /// </list>
    /// </summary>
    public static IServiceCollection AddExcpCrm(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new CrmConnectionOptions();
        configuration.GetSection(CrmConnectionOptions.SectionName).Bind(options);
        return services.AddExcpCrm(options);
    }

    public static IServiceCollection AddExcpCrm(this IServiceCollection services, CrmConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        if (!Uri.TryCreate(options.Url, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException(
                "Crm:Url is missing or is not an absolute URL. Set Crm__Url in the server environment or appsettings.json.");
        }

        // Fails at startup, not on the first page hit, when the version is wrong.
        _ = CrmApiVersion.Parse(options.ApiVersion);

        services.AddSingleton(options);
        services.AddSingleton(_ => new CrmWebApiClient(options));
        services.AddScoped<WebApiOrganizationService>();
        services.AddScoped<IOrganizationService>(provider => provider.GetRequiredService<WebApiOrganizationService>());
        services.AddScoped<IOrganizationServiceAsync>(provider => provider.GetRequiredService<WebApiOrganizationService>());
        services.AddScoped<ICrmServiceFactory, CrmServiceFactory>();
        return services;
    }
}
