namespace Excp.Crm.Sdk;

/// <summary>
/// Replaces the static legacy <c>GlobalCode.Service</c> / <c>GlobalCode.GetService(bool?)</c>.
/// Inject this instead of reaching for a static service.
/// </summary>
public interface ICrmServiceFactory
{
    /// <summary>The configured service account. Legacy: <c>GlobalCode.Service</c>.</summary>
    IOrganizationService Service { get; }

    /// <summary>
    /// Legacy: <c>GlobalCode.GetService(byClient)</c>. <c>true</c> means "the logged-in user's
    /// credentials"; anything else returns <see cref="Service"/>.
    /// </summary>
    IOrganizationService GetService(bool? byClient);
}
