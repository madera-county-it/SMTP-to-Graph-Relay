using Microsoft.Extensions.Options;
using Microsoft.Graph.Models;
using MimeKit;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Graph;

public sealed class MimeMessageConverter : IMessageConverter
{
    private const string FileAttachmentODataType = "#microsoft.graph.fileAttachment";

    private readonly RelayOption _relayOption;

    public MimeMessageConverter(IOptions<RelayOption> relayOption)
    {
        _relayOption = relayOption.Value;
    }

    public Message Convert(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients)
    {
        ArgumentNullException.ThrowIfNull(mime);

        var htmlBody = mime.HtmlBody;
        var isHtml = !string.IsNullOrEmpty(htmlBody);
        var recipients = RecipientResolver.Resolve(mime, envelopeRecipients);

        var message = new Message
        {
            Subject = mime.Subject,
            Body = new ItemBody
            {
                ContentType = isHtml ? BodyType.Html : BodyType.Text,
                Content = isHtml ? htmlBody : mime.TextBody ?? string.Empty,
            },
            ToRecipients = recipients.To.Select(ToRecipient).ToList(),
            CcRecipients = recipients.Cc.Select(ToRecipient).ToList(),
            BccRecipients = recipients.Bcc.Select(ToRecipient).ToList(),
            ReplyTo = _relayOption.PreserveOriginalFromAsReplyTo
                ? mime.From.Mailboxes.Select(ToRecipient).ToList()
                : [],
            Importance = GetImportance(mime),
        };

        var attachments = BuildAttachments(mime, isHtml);
        if (attachments.Count > 0)
            message.Attachments = attachments;

        return message;
    }

    internal static Recipient ToRecipient(MailboxAddress mailbox) => new()
    {
        EmailAddress = new EmailAddress
        {
            Address = mailbox.Address,
            Name = string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name,
        },
    };

    internal static Importance GetImportance(MimeMessage mime)
    {
        if (mime.Headers.Contains(HeaderId.Importance))
        {
            return mime.Importance switch
            {
                MessageImportance.High => Importance.High,
                MessageImportance.Low => Importance.Low,
                _ => Importance.Normal,
            };
        }

        if (mime.Headers.Contains(HeaderId.XPriority))
        {
            return mime.XPriority switch
            {
                XMessagePriority.Highest or XMessagePriority.High => Importance.High,
                XMessagePriority.Low or XMessagePriority.Lowest => Importance.Low,
                _ => Importance.Normal,
            };
        }

        return Importance.Normal;
    }

    private static List<Attachment> BuildAttachments(MimeMessage mime, bool isHtml)
    {
        var attachments = new List<Attachment>();

        foreach (var entity in mime.BodyParts)
        {
            switch (entity)
            {
                case MessagePart rfc822 when rfc822.Message is not null:
                    attachments.Add(new FileAttachment
                    {
                        OdataType = FileAttachmentODataType,
                        Name = SanitizeFileName(rfc822.ContentDisposition?.FileName ?? rfc822.Message.Subject, "message") + ".eml",
                        ContentType = "message/rfc822",
                        ContentBytes = Serialize(rfc822.Message),
                    });
                    break;

                // Plain/HTML body alternatives are carried in Message.Body, not as attachments.
                case TextPart text when !text.IsAttachment && string.IsNullOrEmpty(text.ContentId):
                    break;

                case MimePart { Content: { } content } part:
                    var isInline = isHtml && !part.IsAttachment && !string.IsNullOrEmpty(part.ContentId);
                    attachments.Add(new FileAttachment
                    {
                        OdataType = FileAttachmentODataType,
                        Name = part.FileName ?? part.ContentId ?? "attachment",
                        ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                        ContentBytes = Decode(content),
                        IsInline = isInline,
                        ContentId = isInline ? part.ContentId : null,
                    });
                    break;
            }
        }

        return attachments;
    }

    private static byte[] Decode(IMimeContent content)
    {
        using var ms = new MemoryStream();
        content.DecodeTo(ms);
        return ms.ToArray();
    }

    private static byte[] Serialize(MimeMessage message)
    {
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        return ms.ToArray();
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim();
        if (cleaned.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];
        return cleaned.Length == 0 ? fallback : cleaned;
    }
}
