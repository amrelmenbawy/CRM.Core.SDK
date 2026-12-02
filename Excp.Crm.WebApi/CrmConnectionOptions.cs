using System.Net;

namespace Excp.Crm.WebApi;

/// <summary>
/// CRM connection settings, bound from the "Crm" configuration section. One org per app.
/// Secrets (the service account password) come from environment variables or the server's
/// secret store, e.g. <c>Crm__ServiceAccount__Password</c>, never from appsettings.json.
/// </summary>
public sealed class CrmConnectionOptions
{
    public const string SectionName = "Crm";

    /// <summary>Organization URL, e.g. https://crm.example.com:5555/Mueen.</summary>
    public string? Url { get; set; }

    /// <summary>Web API version of this org, e.g. "9.0", "9.1", "8.2". Default "9.0".</summary>
    public string? ApiVersion { get; set; } = "9.0";

    /// <summary>
    /// Use the Windows identity of the process (the IIS app-pool account) when no
    /// <see cref="ServiceAccount"/> is configured.
    /// </summary>
    public bool UseWindowsAuthentication { get; set; } = true;

    /// <summary>Optional explicit service account, like the legacy username/password/domain appSettings.</summary>
    public CrmServiceAccountOptions? ServiceAccount { get; set; }

    /// <summary>HTTP timeout for one CRM call. Default 120 seconds.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    public NetworkCredential? GetServiceAccountCredential()
    {
        if (ServiceAccount is null || string.IsNullOrWhiteSpace(ServiceAccount.UserName))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(ServiceAccount.Domain)
            ? new NetworkCredential(ServiceAccount.UserName, ServiceAccount.Password)
            : new NetworkCredential(ServiceAccount.UserName, ServiceAccount.Password, ServiceAccount.Domain);
    }
}

public sealed class CrmServiceAccountOptions
{
    public string? Domain { get; set; }

    public string? UserName { get; set; }

    public string? Password { get; set; }
}
