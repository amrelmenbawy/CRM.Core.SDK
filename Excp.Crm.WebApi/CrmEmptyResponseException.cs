using System.Net;

namespace Excp.Crm.WebApi;

/// <summary>
/// Thrown when CRM answers a read with a successful HTTP status but no body.
/// Some on-premises deployments (or the gateways in front of them) do this when
/// the NTLM challenge was not completed on the first attempt, so the client
/// retries once before reporting this error.
/// </summary>
public sealed class CrmEmptyResponseException : InvalidOperationException
{
    public CrmEmptyResponseException(
        Uri? requestUri,
        HttpStatusCode statusCode,
        string? contentType,
        long? contentLength,
        string message)
        : base(message)
    {
        RequestUri = requestUri;
        StatusCode = statusCode;
        ContentType = contentType;
        ContentLength = contentLength;
    }

    public Uri? RequestUri { get; }

    public HttpStatusCode StatusCode { get; }

    public string? ContentType { get; }

    public long? ContentLength { get; }
}
