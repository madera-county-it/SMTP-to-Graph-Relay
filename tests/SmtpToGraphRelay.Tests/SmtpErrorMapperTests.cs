using Microsoft.Graph.Models.ODataErrors;
using Microsoft.Kiota.Abstractions;
using MimeKit;
using SmtpServer.Protocol;
using SmtpToGraphRelay.Graph;

namespace SmtpToGraphRelay.Tests;

public class SmtpErrorMapperTests
{
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(504)]
    public void TransientGraphStatus_Returns451(int status)
    {
        var response = SmtpErrorMapper.Map(new ODataError { ResponseStatusCode = status });

        Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
        Assert.Equal(451, (int)response.ReplyCode);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(404)]
    public void PermanentGraphStatus_Returns554(int status)
    {
        var response = SmtpErrorMapper.Map(new ApiException("bad") { ResponseStatusCode = status });

        Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
    }

    [Fact]
    public void NetworkFailures_AreTransient()
    {
        Assert.Equal(SmtpReplyCode.Aborted, SmtpErrorMapper.Map(new HttpRequestException("down")).ReplyCode);
        Assert.Equal(SmtpReplyCode.Aborted, SmtpErrorMapper.Map(new TaskCanceledException()).ReplyCode);
        Assert.Equal(SmtpReplyCode.Aborted, SmtpErrorMapper.Map(new TimeoutException()).ReplyCode);
    }

    [Fact]
    public void TooLarge_Returns552()
    {
        Assert.Equal(SmtpReplyCode.SizeLimitExceeded, SmtpErrorMapper.Map(new MessageTooLargeException("big")).ReplyCode);
    }

    [Fact]
    public void MalformedMime_Returns554()
    {
        Assert.Equal(SmtpReplyCode.TransactionFailed, SmtpErrorMapper.Map(new FormatException()).ReplyCode);
    }

    [Fact]
    public void Describe_IncludesGraphCode()
    {
        var error = new ODataError { ResponseStatusCode = 403, Error = new MainError { Code = "ErrorAccessDenied", Message = "Denied" } };

        Assert.Equal("HTTP 403 ErrorAccessDenied: Denied", SmtpErrorMapper.Describe(error));
        Assert.Null(SmtpErrorMapper.Describe(new InvalidOperationException()));
    }
}
