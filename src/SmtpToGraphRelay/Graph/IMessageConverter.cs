using Microsoft.Graph.Models;
using MimeKit;

namespace SmtpToGraphRelay.Graph;

public interface IMessageConverter
{
    Message Convert(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients);
}
