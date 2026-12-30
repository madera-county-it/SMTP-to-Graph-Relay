using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmtpServer;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Smtp;

/// <summary>Hosts the SMTP listener for the lifetime of the service and drains sessions on stop.</summary>
public sealed class SmtpListenerService : BackgroundService
{
    private readonly GraphMessageStore _messageStore;
    private readonly StrictModeMailboxFilter _mailboxFilter;
    private readonly RecipientPolicy _policy;
    private readonly RelayOption _relayOption;
    private readonly GraphOption _graphOption;
    private readonly ILogger<SmtpListenerService> _logger;

    public SmtpListenerService(
        GraphMessageStore messageStore,
        StrictModeMailboxFilter mailboxFilter,
        RecipientPolicy policy,
        IOptions<RelayOption> relayOption,
        IOptions<GraphOption> graphOption,
        ILogger<SmtpListenerService> logger)
    {
        _messageStore = messageStore;
        _mailboxFilter = mailboxFilter;
        _policy = policy;
        _relayOption = relayOption.Value;
        _graphOption = graphOption.Value;
        _logger = logger;
    }

    /// <summary>
    /// Largest message accepted at the SMTP layer. Without the large-upload path Graph cannot take
    /// more than roughly 3 MB of MIME, so the configured value is capped to avoid accepting mail
    /// that is certain to fail.
    /// </summary>
    internal static int GetEffectiveMaxMessageSizeBytes(RelayOption relay, GraphOption graph) =>
        graph.EnableLargeMessageUpload
            ? relay.MaxMessageSizeBytes
            : (int)Math.Min(relay.MaxMessageSizeBytes, GraphSender.SendMailPayloadLimitBytes);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var endpoint = new IPEndPoint(_relayOption.GetListenIPAddress(), _relayOption.Port);
        if (!IPAddress.IsLoopback(endpoint.Address))
        {
            _logger.LogWarning(
                "Relay:ListenAddress {ListenAddress} is not loopback. The relay has no SMTP authentication or client allowlist; " +
                "restrict access with the Windows Firewall.", endpoint.Address);
        }

        var maxSize = GetEffectiveMaxMessageSizeBytes(_relayOption, _graphOption);
        if (maxSize < _relayOption.MaxMessageSizeBytes)
        {
            _logger.LogWarning(
                "Relay:MaxMessageSizeMb is {ConfiguredMb} MB but Graph:EnableLargeMessageUpload is false; accepting at most {EffectiveKb} KB.",
                _relayOption.MaxMessageSizeMb, maxSize / 1024);
        }

        var options = new SmtpServerOptionsBuilder()
            .ServerName("SmtpToGraphRelay")
            .Endpoint(builder => builder.Endpoint(endpoint))
            .MaxMessageSize(maxSize, MaxMessageSizeHandling.Strict)
            .CommandWaitTimeout(TimeSpan.FromMinutes(1))
            .Build();

        var serviceProvider = new SmtpServer.ComponentModel.ServiceProvider();
        serviceProvider.Add(_messageStore);

        if (_policy.Enabled)
        {
            var strict = _policy.Options;
            _logger.LogWarning(
                "STRICT MODE ({ListMode}, action={BlockedAction}): {AllowedCount} allowed entr(ies), {BlockedCount} blocked entr(ies){Redirect}",
                strict.ListMode, strict.BlockedAction, strict.AllowedRecipients.Length, strict.BlockedRecipients.Length,
                strict.BlockedAction == BlockedRecipientAction.Redirect ? $", redirecting to {strict.RedirectTo}" : string.Empty);

            if (strict.ListMode == RecipientListMode.Allowlist && strict.AllowedRecipients.Length == 0)
                _logger.LogWarning("STRICT MODE: the allowlist is empty, so every recipient is blocked");

            if (strict.BlockedAction == BlockedRecipientAction.Reject)
                serviceProvider.Add(_mailboxFilter);
        }

        var server = new SmtpServer.SmtpServer(options, serviceProvider);
        server.SessionFaulted += (_, e) =>
        {
            // A client that closes the socket without QUIT (port checks, monitoring probes, crashed
            // clients) is routine: one Debug line, no stack trace. Anything else stays a warning.
            if (IsClientDisconnect(e.Exception))
                _logger.LogDebug("SMTP client disconnected without QUIT: {Reason}", e.Exception.GetBaseException().Message);
            else
                _logger.LogWarning(e.Exception, "SMTP session faulted");
        };

        // Stop accepting connections on shutdown, but let in-flight sessions finish (bounded by HostOptions.ShutdownTimeout).
        await using var registration = stoppingToken.Register(server.Shutdown);

        _logger.LogInformation("SMTP relay listening on {Endpoint} (max message {MaxKb} KB)", endpoint, maxSize / 1024);
        await server.StartAsync(CancellationToken.None);
        await server.ShutdownTask;
        _logger.LogInformation("SMTP relay stopped");
    }

    /// <summary>True when the session ended because the client dropped the connection.</summary>
    internal static bool IsClientDisconnect(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException se &&
                se.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionAborted
                    or System.Net.Sockets.SocketError.ConnectionReset
                    or System.Net.Sockets.SocketError.Shutdown)
                return true;
            if (e is EndOfStreamException)
                return true;
        }
        return false;
    }
}
