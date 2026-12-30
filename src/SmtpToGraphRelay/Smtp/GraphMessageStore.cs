using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Net;
using SmtpServer.Protocol;
using SmtpServer.Storage;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Smtp;

/// <summary>SmtpServer message store that parses each accepted message and relays it through Graph.</summary>
public sealed class GraphMessageStore : MessageStore
{
    private readonly IGraphSender _sender;
    private readonly RelayOption _relayOption;
    private readonly ILogger<GraphMessageStore> _logger;

    public GraphMessageStore(IGraphSender sender, IOptions<RelayOption> relayOption, ILogger<GraphMessageStore> logger)
    {
        _sender = sender;
        _relayOption = relayOption.Value;
        _logger = logger;
    }

    public override async Task<SmtpResponse> SaveAsync(
        ISessionContext context,
        IMessageTransaction transaction,
        ReadOnlySequence<byte> buffer,
        CancellationToken cancellationToken)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["SessionId"] = context.SessionId.ToString("N")[..8],
        });

        var stopwatch = Stopwatch.StartNew();
        context.Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var remoteEndPoint);
        var sizeKb = buffer.Length / 1024;

        if (buffer.Length > _relayOption.MaxMessageSizeBytes)
        {
            _logger.LogWarning("Rejected message from {RemoteEndPoint}: {SizeKb} KB exceeds Relay:MaxMessageSizeMb ({MaxMb} MB)",
                remoteEndPoint, sizeKb, _relayOption.MaxMessageSizeMb);
            return SmtpErrorMapper.TooLarge;
        }

        try
        {
            using var stream = ToStream(buffer);
            var mime = await MimeMessage.LoadAsync(stream, cancellationToken);
            var envelopeRecipients = transaction.To.Select(m => m.AsAddress()).ToList();

            _logger.LogInformation("Received message from {RemoteEndPoint}: {EnvelopeRecipientCount} envelope recipient(s), {SizeKb} KB",
                remoteEndPoint, envelopeRecipients.Count, sizeKb);

            await _sender.SendAsync(mime, envelopeRecipients, cancellationToken);

            _logger.LogInformation("Relayed in {ElapsedMs} ms", stopwatch.ElapsedMilliseconds);
            return SmtpResponse.Ok;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Relay cancelled by shutdown after {ElapsedMs} ms", stopwatch.ElapsedMilliseconds);
            return SmtpErrorMapper.ShuttingDown;
        }
        catch (MessageTooLargeException ex)
        {
            _logger.LogWarning("Rejected message from {RemoteEndPoint}: {Reason}", remoteEndPoint, ex.Message);
            return SmtpErrorMapper.TooLarge;
        }
        catch (Exception ex)
        {
            var response = SmtpErrorMapper.Map(ex);
            if (SmtpErrorMapper.Describe(ex) is { } graphError)
            {
                _logger.LogError(ex, "Relay failed after {ElapsedMs} ms; replying {ReplyCode}. Graph: {GraphError}",
                    stopwatch.ElapsedMilliseconds, (int)response.ReplyCode, graphError);
            }
            else
            {
                _logger.LogError(ex, "Relay failed after {ElapsedMs} ms; replying {ReplyCode}",
                    stopwatch.ElapsedMilliseconds, (int)response.ReplyCode);
            }
            return response;
        }
    }

    /// <summary>Wraps the buffer without copying when it is a single array-backed segment.</summary>
    internal static MemoryStream ToStream(ReadOnlySequence<byte> buffer)
    {
        if (buffer.IsSingleSegment && MemoryMarshal.TryGetArray(buffer.First, out var segment) && segment.Array is not null)
            return new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);

        var stream = new MemoryStream(checked((int)buffer.Length));
        foreach (var memory in buffer)
            stream.Write(memory.Span);
        stream.Position = 0;
        return stream;
    }
}
