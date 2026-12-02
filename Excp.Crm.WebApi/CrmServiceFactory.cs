using Excp.Crm.Sdk;

namespace Excp.Crm.WebApi;

/// <summary>
/// Default <see cref="ICrmServiceFactory"/>: <see cref="Service"/> is the configured service
/// account (legacy <c>GlobalCode.Service</c>).
/// </summary>
public sealed class CrmServiceFactory : ICrmServiceFactory
{
    public CrmServiceFactory(IOrganizationService service)
    {
        Service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public IOrganizationService Service { get; }

    public IOrganizationService GetService(bool? byClient)
    {
        if (byClient == true)
        {
            // Legacy GetService(true) connected with the logged-in user's own credentials.
            // That mode arrives with the legacy login port; fail loudly until then instead of
            // silently running the call as the service account.
            throw new NotSupportedException(
                "CRM calls with the logged-in user's credentials (GetService(true)) are not available yet. " +
                "Use ICrmServiceFactory.Service (the service account).");
        }

        return Service;
    }
}
