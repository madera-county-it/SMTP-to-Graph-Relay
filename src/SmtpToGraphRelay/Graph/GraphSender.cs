using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Users.Item.Messages.Item.Attachments.CreateUploadSession;
using Microsoft.Graph.Users.Item.SendMail;
using MimeKit;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Graph;

public sealed class GraphSender : IGraphSender
{
    /// <summary>
    /// Graph rejects sendMail / attachment requests above ~4 MB. Keep the estimated JSON payload
    /// (base64 attachments + body) under this to leave room for headers and recipients.
    /// </summary>
    internal const long SendMailPayloadLimitBytes = 3_500_000;

    /// <summary>Attachments at or above this raw size are uploaded with an upload session.</summary>
    private const int LargeAttachmentThresholdBytes = 2_500_000;

    private const int UploadSliceBytes = 320 * 1024 * 10; // must be a multiple of 320 KiB

    private readonly GraphOption _options;
    private readonly GraphServiceClient _client;
    private readonly IMessageConverter _converter;
    private readonly RecipientPolicy _policy;
    private readonly ILogger<GraphSender> _logger;

    public GraphSender(
        IOptions<GraphOption> options,
        GraphServiceClient client,
        IMessageConverter converter,
        RecipientPolicy policy,
        ILogger<GraphSender> logger)
    {
        _options = options.Value;
        _client = client;
        _converter = converter;
        _policy = policy;
        _logger = logger;
    }

    public async Task SendAsync(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients, CancellationToken cancellationToken)
    {
        var message = _converter.Convert(mime, envelopeRecipients);

        // Strict mode is applied last, to the exact recipient lists Graph will see.
        var policy = _policy.Apply(message);
        if (policy.Blocked.Count > 0)
        {
            _logger.LogWarning("Strict mode: {Action} {BlockedCount} blocked recipient(s): {BlockedRecipients}",
                _policy.Options.BlockedAction, policy.Blocked.Count,
                string.Join(", ", policy.Blocked.Select(b => $"{b.Role}:{b.Address}")));
        }

        var recipientCount = policy.RemainingRecipients;
        if (recipientCount == 0)
        {
            if (policy.Blocked.Count > 0)
            {
                _logger.LogWarning("Strict mode: no permitted recipients left; message accepted and discarded");
                return;
            }
            throw new InvalidOperationException("Message has no deliverable recipients.");
        }

        var payloadBytes = EstimatePayloadBytes(message);
        if (payloadBytes <= SendMailPayloadLimitBytes)
        {
            await _client.Users[_options.SenderUserPrincipalName].SendMail.PostAsync(
                new SendMailPostRequestBody { Message = message, SaveToSentItems = _options.SaveToSentItems },
                cancellationToken: cancellationToken);

            _logger.LogInformation("Sent via Graph as {SenderUpn} to {RecipientCount} recipient(s)", _options.SenderUserPrincipalName, recipientCount);
            return;
        }

        if (!_options.EnableLargeMessageUpload)
        {
            throw new MessageTooLargeException(
                $"Graph payload of ~{payloadBytes / 1024} KB exceeds the sendMail limit and Graph:EnableLargeMessageUpload is false.");
        }

        await SendViaDraftAsync(message, cancellationToken);
        _logger.LogInformation("Sent via Graph draft upload as {SenderUpn} to {RecipientCount} recipient(s), ~{PayloadKb} KB",
            _options.SenderUserPrincipalName, recipientCount, payloadBytes / 1024);
    }

    internal static long EstimatePayloadBytes(Message message)
    {
        static long Base64Length(long raw) => (raw + 2) / 3 * 4;

        long total = System.Text.Encoding.UTF8.GetByteCount(message.Body?.Content ?? string.Empty);
        foreach (var attachment in message.Attachments ?? [])
        {
            if (attachment is FileAttachment { ContentBytes: { } bytes })
                total += Base64Length(bytes.Length);
        }
        return total;
    }

    /// <summary>
    /// Large-message path: create a draft without attachments, add each attachment (chunked upload
    /// for big ones), then send the draft. Requires Mail.ReadWrite. The sent copy lands in Sent Items.
    /// </summary>
    private async Task SendViaDraftAsync(Message message, CancellationToken cancellationToken)
    {
        var user = _client.Users[_options.SenderUserPrincipalName];
        var attachments = message.Attachments ?? [];
        message.Attachments = null;

        var draft = await user.Messages.PostAsync(message, cancellationToken: cancellationToken)
                    ?? throw new InvalidOperationException("Graph did not return the created draft.");
        var draftId = draft.Id ?? throw new InvalidOperationException("Graph returned a draft without an id.");

        try
        {
            foreach (var attachment in attachments.OfType<FileAttachment>())
            {
                var bytes = attachment.ContentBytes ?? [];
                if (bytes.Length < LargeAttachmentThresholdBytes)
                {
                    await user.Messages[draftId].Attachments.PostAsync(attachment, cancellationToken: cancellationToken);
                    continue;
                }

                var session = await user.Messages[draftId].Attachments.CreateUploadSession.PostAsync(
                    new CreateUploadSessionPostRequestBody
                    {
                        AttachmentItem = new AttachmentItem
                        {
                            AttachmentType = AttachmentType.File,
                            Name = attachment.Name,
                            ContentType = attachment.ContentType,
                            Size = bytes.Length,
                            IsInline = attachment.IsInline,
                            ContentId = attachment.ContentId,
                        },
                    },
                    cancellationToken: cancellationToken)
                    ?? throw new InvalidOperationException("Graph did not return an upload session.");

                using var stream = new MemoryStream(bytes, writable: false);
                var upload = new LargeFileUploadTask<FileAttachment>(session, stream, UploadSliceBytes, _client.RequestAdapter);
                var result = await upload.UploadAsync(cancellationToken: cancellationToken);
                if (!result.UploadSucceeded)
                    throw new InvalidOperationException($"Upload of attachment '{attachment.Name}' did not complete.");
            }

            await user.Messages[draftId].Send.PostAsync(cancellationToken: cancellationToken);
        }
        catch
        {
            try
            {
                await user.Messages[draftId].DeleteAsync(cancellationToken: CancellationToken.None);
            }
            catch (Exception deleteEx)
            {
                _logger.LogWarning(deleteEx, "Could not delete orphaned draft {DraftId}", draftId);
            }
            throw;
        }
    }
}
