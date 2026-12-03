using System.Globalization;
using System.Net;

namespace Excp.Crm.Sdk
{
    /// <summary>
    /// Mirror of Microsoft.Xrm.Sdk.OrganizationServiceFault: the error CRM reported.
    /// <see cref="ErrorCode"/> carries the same numbers as the SOAP endpoint
    /// (e.g. -2147220969 / 0x80040217 "record does not exist").
    /// </summary>
    public sealed class OrganizationServiceFault
    {
        public int ErrorCode { get; set; }

        public string Message { get; set; } = string.Empty;

        public string? TraceText { get; set; }

        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        public OrganizationServiceFault? InnerFault { get; set; }

        /// <summary>Extra values CRM returned with the error (Web API "innererror" type, stack trace...).</summary>
        public Dictionary<string, object?> ErrorDetails { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Parses CRM's error code as the Web API returns it ("0x80040217") or as a decimal string;
        /// null when it is missing or not a number.
        /// </summary>
        public static int? ParseErrorCode(string? code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return null;
            }

            code = code.Trim();
            if (code.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(code[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            {
                return unchecked((int)hex);
            }

            return int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
        }

        public override string ToString() => $"{Message} (0x{ErrorCode:X8})";
    }

    /// <summary>
    /// Thrown when CRM rejects a call, carrying the fault in <see cref="Detail"/>. Same name and
    /// shape as System.ServiceModel.FaultException&lt;TDetail&gt;, so ported
    /// <c>catch (FaultException&lt;OrganizationServiceFault&gt; ex)</c> blocks keep working after
    /// the using change. It derives from <see cref="HttpRequestException"/>, so code that catches
    /// that keeps working too.
    /// </summary>
    public class FaultException<TDetail> : HttpRequestException
    {
        public FaultException(TDetail detail, string message, Exception? innerException = null, HttpStatusCode? statusCode = null)
            : base(message, innerException, statusCode)
        {
            Detail = detail;
        }

        public TDetail Detail { get; }
    }
}
