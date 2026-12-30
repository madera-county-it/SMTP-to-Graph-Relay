using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;
using SmtpToGraphRelay.Smtp;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace SmtpToGraphRelay.Tests;

/// <summary>Runs the real SMTP listener on a loopback port with a fake Graph sender.</summary>
public class SmtpListenerServiceTests
{
    private sealed class FakeSender : IGraphSender
    {
        public TaskCompletionSource<(MimeMessage Mime, IReadOnlyCollection<string> Envelope)> Received { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients, CancellationToken cancellationToken)
        {
            Received.TrySetResult((mime, envelopeRecipients));
            return Task.CompletedTask;
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static SmtpListenerService CreateService(IGraphSender sender, RelayOption relayOption, StrictModeOption? strict = null)
    {
        var relay = MsOptions.Create(relayOption);
        var policy = new RecipientPolicy(MsOptions.Create(strict ?? new StrictModeOption()));
        return new SmtpListenerService(
            new GraphMessageStore(sender, relay, NullLogger<GraphMessageStore>.Instance),
            new StrictModeMailboxFilter(policy, NullLogger<StrictModeMailboxFilter>.Instance),
            policy,
            relay,
            MsOptions.Create(new GraphOption { SenderUserPrincipalName = "relay@example.org" }),
            NullLogger<SmtpListenerService>.Instance);
    }

    private static async Task<List<string>> SmtpConversationAsync(int port, params string[] lines)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };

        var replies = new List<string> { (await reader.ReadLineAsync())! };
        foreach (var line in lines)
        {
            await writer.WriteLineAsync(line);
            var expectsReply = line is "DATA" or "." || line.StartsWith("EHLO") || line.StartsWith("MAIL") || line.StartsWith("RCPT") || line == "QUIT";
            if (!expectsReply)
                continue;

            string reply;
            do { reply = (await reader.ReadLineAsync())!; } while (reply.Length > 3 && reply[3] == '-');
            replies.Add(reply);
        }
        return replies;
    }

    [Fact]
    public async Task RelaysMessage_AndStopsPromptly()
    {
        var port = GetFreePort();
        var sender = new FakeSender();
        var service = CreateService(sender, new RelayOption { Port = port });

        await service.StartAsync(TestContext.Current.CancellationToken);

        var replies = await SmtpConversationAsync(port,
            "EHLO test",
            "MAIL FROM:<app@example.org>",
            "RCPT TO:<alice@example.org>",
            "RCPT TO:<hidden@example.org>",
            "DATA",
            "From: app@example.org", "To: alice@example.org", "Subject: hi", "", "body",
            ".",
            "QUIT");

        Assert.StartsWith("250", replies[^2]);
        var (mime, envelope) = await sender.Received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("hi", mime.Subject);
        Assert.Equal(["alice@example.org", "hidden@example.org"], envelope);

        var stopwatch = Stopwatch.StartNew();
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Stop took {stopwatch.Elapsed}");

        await Assert.ThrowsAnyAsync<SocketException>(() => SmtpConversationAsync(port, "QUIT"));
    }

    [Fact]
    public async Task OversizeDeclaredSize_IsRejectedWith552()
    {
        var port = GetFreePort();
        var service = CreateService(new FakeSender(), new RelayOption { Port = port, MaxMessageSizeMb = 1 });

        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var replies = await SmtpConversationAsync(port, "EHLO test", "MAIL FROM:<app@example.org> SIZE=5000000", "QUIT");
            Assert.StartsWith("552", replies[2]);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StrictModeReject_RefusesBlockedRecipientAtRcpt()
    {
        var port = GetFreePort();
        var sender = new FakeSender();
        var strict = new StrictModeOption
        {
            Enabled = true,
            ListMode = RecipientListMode.Allowlist,
            AllowedRecipients = ["@example.org"],
            BlockedAction = BlockedRecipientAction.Reject,
        };
        var service = CreateService(sender, new RelayOption { Port = port }, strict);

        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var replies = await SmtpConversationAsync(port,
                "EHLO test",
                "MAIL FROM:<app@example.org>",
                "RCPT TO:<alice@example.org>",
                "RCPT TO:<bob@other.com>",
                "DATA",
                "From: app@example.org", "To: alice@example.org, bob@other.com", "Subject: hi", "", "body",
                ".",
                "QUIT");

            Assert.StartsWith("250", replies[3]); // alice
            Assert.StartsWith("550", replies[4]); // bob
            Assert.StartsWith("250", replies[^2]); // message accepted for alice

            var (_, envelope) = await sender.Received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(["alice@example.org"], envelope);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }
    [Theory]
    [InlineData(SocketError.ConnectionAborted)]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.Shutdown)]
    public void Client_disconnects_are_recognised_through_wrapping_exceptions(SocketError error)
    {
        var ex = new IOException("Unable to read data from the transport connection.", new SocketException((int)error));
        Assert.True(SmtpListenerService.IsClientDisconnect(ex));
    }

    [Fact]
    public void Other_faults_are_not_treated_as_disconnects()
    {
        Assert.False(SmtpListenerService.IsClientDisconnect(new InvalidOperationException("boom")));
        Assert.False(SmtpListenerService.IsClientDisconnect(new IOException("x", new SocketException((int)SocketError.AccessDenied))));
        Assert.False(SmtpListenerService.IsClientDisconnect(null));
    }
}