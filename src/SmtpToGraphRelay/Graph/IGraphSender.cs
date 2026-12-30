using MimeKit;

namespace SmtpToGraphRelay.Graph;

public interface IGraphSender
{
    Task SendAsync(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients, CancellationToken cancellationToken);
}
