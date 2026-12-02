using System.Globalization;

namespace Excp.Crm.WebApi;

/// <summary>
/// The Web API version of one org (v8.x or v9.x). Used for the URL segment and, as orgs on
/// older versions are migrated, for capability checks: a feature the configured version does
/// not have must throw a clear <see cref="NotSupportedException"/> via <see cref="Require"/>,
/// never degrade silently.
/// </summary>
public sealed record CrmApiVersion(int Major, int Minor)
{
    public static CrmApiVersion Default { get; } = new(9, 0);

    /// <summary>URL segment, e.g. "v9.0".</summary>
    public string Segment => $"v{Major}.{Minor}";

    /// <summary>Accepts "9.0", "v9.1", "8.2". Empty means 9.0.</summary>
    public static CrmApiVersion Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Default;
        }

        var text = value.Trim().TrimStart('v', 'V');
        var parts = text.Split('.');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            && major is 8 or 9)
        {
            return new CrmApiVersion(major, minor);
        }

        throw new InvalidOperationException(
            $"Crm:ApiVersion '{value}' is not supported. Use a CRM Web API version such as 8.2, 9.0 or 9.1.");
    }

    public bool IsAtLeast(int major, int minor) => Major > major || (Major == major && Minor >= minor);

    /// <summary>Throws when this org's Web API version is older than the one a feature needs.</summary>
    public void Require(int major, int minor, string feature)
    {
        if (!IsAtLeast(major, minor))
        {
            throw new NotSupportedException(
                $"{feature} needs CRM Web API v{major}.{minor} or later; this org is configured as {Segment}.");
        }
    }

    public override string ToString() => Segment;
}
