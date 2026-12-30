using Azure.Identity;
using Microsoft.Kiota.Abstractions;
using Microsoft.Graph.Models.ODataErrors;
using MimeKit;
using SmtpServer.Protocol;

namespace SmtpToGraphRelay.Graph;

/// <summary>
/// Maps relay failures to SMTP replies. Transient problems (throttling, Graph outages, network,
/// credential issues an admin can fix) return 4xx so the submitting application queues and retries;
/// problems that retrying cannot fix return 5xx.
/// </summary>
public static class SmtpErrorMapper
{
    public static readonly SmtpResponse TemporaryFailure =
        new(SmtpReplyCode.Aborted, "4.3.0 Temporary relay failure, try again later");

    public static readonly SmtpResponse PermanentFailure =
        new(SmtpReplyCode.TransactionFailed, "5.0.0 Message rejected by mail service");

    public static readonly SmtpResponse TooLarge =
        new(SmtpReplyCode.SizeLimitExceeded, "5.3.4 Message too large for relay");

    public static readonly SmtpResponse Malformed =
        new(SmtpReplyCode.TransactionFailed, "5.6.0 Message could not be parsed");

    public static readonly SmtpResponse ShuttingDown =
        new(SmtpReplyCode.ServiceUnavailable, "4.3.2 Relay is shutting down, try again later");

    public static SmtpResponse Map(Exception exception) => exception switch
    {
        MessageTooLargeException => TooLarge,
        ApiException api => IsTransientStatus(api.ResponseStatusCode) ? TemporaryFailure : PermanentFailure,
        ParseException or FormatException => Malformed,
        AuthenticationFailedException or CredentialUnavailableException => TemporaryFailure,
        HttpRequestException or TimeoutException or OperationCanceledException => TemporaryFailure,
        _ => TemporaryFailure,
    };

    /// <summary>A short description of a Graph error for logging (code + status), if available.</summary>
    public static string? Describe(Exception exception) => exception switch
    {
        ODataError odata => $"HTTP {odata.ResponseStatusCode} {odata.Error?.Code}: {odata.Error?.Message}",
        ApiException api => $"HTTP {api.ResponseStatusCode}: {api.Message}",
        _ => null,
    };

    internal static bool IsTransientStatus(int statusCode) =>
        statusCode is 0 or 408 or 429 || statusCode >= 500;
}
