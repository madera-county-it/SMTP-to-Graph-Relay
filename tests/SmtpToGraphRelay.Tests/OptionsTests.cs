using System.ComponentModel.DataAnnotations;
using Microsoft.Graph.Models;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;
using SmtpToGraphRelay.Smtp;

namespace SmtpToGraphRelay.Tests;

public class OptionsTests
{
    private static List<ValidationResult> Validate(object options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void RelayOption_DefaultsAreValidAndLoopback()
    {
        var relay = new RelayOption();

        Assert.Empty(Validate(relay));
        Assert.True(System.Net.IPAddress.IsLoopback(relay.GetListenIPAddress()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void RelayOption_RejectsBadPort(int port)
    {
        Assert.NotEmpty(Validate(new RelayOption { Port = port }));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("300.1.1.1")]
    public void RelayOption_RejectsBadListenAddress(string address)
    {
        Assert.Contains(Validate(new RelayOption { ListenAddress = address }), r => r.MemberNames.Contains(nameof(RelayOption.ListenAddress)));
    }

    [Fact]
    public void GraphOption_RequiresSenderUpn()
    {
        Assert.NotEmpty(Validate(new GraphOption()));
        Assert.Empty(Validate(new GraphOption { SenderUserPrincipalName = "relay@example.org" }));
    }

    [Theory]
    [InlineData("LocalMachine", true)]
    [InlineData("currentuser", true)]
    [InlineData("Machine", false)]
    public void SecretsOption_ValidatesScope(string scope, bool valid)
    {
        Assert.Equal(valid, Validate(new SecretsOption { Scope = scope }).Count == 0);
    }

    [Fact]
    public void EffectiveMaxSize_IsCappedWithoutLargeUpload()
    {
        var relay = new RelayOption { MaxMessageSizeMb = 25 };

        Assert.Equal((int)GraphSender.SendMailPayloadLimitBytes,
            SmtpListenerService.GetEffectiveMaxMessageSizeBytes(relay, new GraphOption()));
        Assert.Equal(25 * 1024 * 1024,
            SmtpListenerService.GetEffectiveMaxMessageSizeBytes(relay, new GraphOption { EnableLargeMessageUpload = true }));
    }

    [Fact]
    public void PayloadEstimate_CountsBase64Attachments()
    {
        var message = new Message
        {
            Body = new ItemBody { Content = "abc" },
            Attachments = [new FileAttachment { ContentBytes = new byte[300] }],
        };

        Assert.Equal(3 + 400, GraphSender.EstimatePayloadBytes(message));
    }
}
