using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Storage;
using SmtpToGraphRelay.Graph;

namespace SmtpToGraphRelay.Smtp;

/// <summary>Strict mode with BlockedAction=Reject: refuses blocked recipients at RCPT TO (SMTP 550).</summary>
public sealed class StrictModeMailboxFilter : MailboxFilter
{
    private readonly RecipientPolicy _policy;
    private readonly ILogger<StrictModeMailboxFilter> _logger;

    public StrictModeMailboxFilter(RecipientPolicy policy, ILogger<StrictModeMailboxFilter> logger)
    {
        _policy = policy;
        _logger = logger;
    }

    public override Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
    {
        var address = to.AsAddress();
        if (_policy.IsAllowed(address))
            return Task.FromResult(true);

        using (_logger.BeginScope(new Dictionary<string, object> { ["SessionId"] = context.SessionId.ToString("N")[..8] }))
        {
            _logger.LogWarning("Strict mode: rejected recipient {Recipient} at RCPT TO", address);
        }
        return Task.FromResult(false);
    }
}
