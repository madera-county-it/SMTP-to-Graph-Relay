using Microsoft.Graph.Models;
using MimeKit;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;
using MsOptions = Microsoft.Extensions.Options.Options;
using ContentType = MimeKit.ContentType;

namespace SmtpToGraphRelay.Tests;

public class MimeMessageConverterTests
{
    private static MimeMessageConverter CreateConverter(bool preserveFrom = true) =>
        new(MsOptions.Create(new RelayOption { PreserveOriginalFromAsReplyTo = preserveFrom }));

    private static MimeMessage CreateMessage(Action<BodyBuilder>? configure = null)
    {
        var mime = new MimeMessage { Subject = "Hello" };
        mime.From.Add(new MailboxAddress("App", "app@example.org"));
        mime.To.Add(new MailboxAddress("Alice", "alice@example.org"));
        var builder = new BodyBuilder { TextBody = "plain text" };
        configure?.Invoke(builder);
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    private static readonly string[] Alice = ["alice@example.org"];

    [Fact]
    public void PlainTextMessage_UsesTextBody()
    {
        var message = CreateConverter().Convert(CreateMessage(), Alice);

        Assert.Equal("Hello", message.Subject);
        Assert.Equal(BodyType.Text, message.Body!.ContentType);
        Assert.Equal("plain text", message.Body.Content);
        Assert.Null(message.Attachments);
    }

    [Fact]
    public void HtmlAlternative_PrefersHtmlAndAddsNoAttachments()
    {
        var mime = CreateMessage(b => b.HtmlBody = "<p>html</p>");

        var message = CreateConverter().Convert(mime, Alice);

        Assert.Equal(BodyType.Html, message.Body!.ContentType);
        Assert.Equal("<p>html</p>", message.Body.Content);
        Assert.Null(message.Attachments);
    }

    [Fact]
    public void Recipients_KeepDisplayNames()
    {
        var message = CreateConverter().Convert(CreateMessage(), Alice);

        var to = Assert.Single(message.ToRecipients!);
        Assert.Equal("alice@example.org", to.EmailAddress!.Address);
        Assert.Equal("Alice", to.EmailAddress.Name);
    }

    [Fact]
    public void GroupAddresses_AreFlattened()
    {
        var mime = CreateMessage();
        mime.To.Clear();
        mime.To.Add(new GroupAddress("Team", [new MailboxAddress("A", "a@example.org"), new MailboxAddress("B", "b@example.org")]));

        var message = CreateConverter().Convert(mime, ["a@example.org", "b@example.org"]);

        Assert.Equal(["a@example.org", "b@example.org"], message.ToRecipients!.Select(r => r.EmailAddress!.Address));
    }

    [Fact]
    public void EnvelopeOnlyRecipient_BecomesBcc()
    {
        var message = CreateConverter().Convert(CreateMessage(), ["alice@example.org", "hidden@example.org"]);

        var bcc = Assert.Single(message.BccRecipients!);
        Assert.Equal("hidden@example.org", bcc.EmailAddress!.Address);
    }

    [Fact]
    public void ReplyTo_IsOriginalFrom_WhenEnabled()
    {
        var message = CreateConverter().Convert(CreateMessage(), Alice);

        var replyTo = Assert.Single(message.ReplyTo!);
        Assert.Equal("app@example.org", replyTo.EmailAddress!.Address);
    }

    [Fact]
    public void ReplyTo_IsEmpty_WhenDisabled()
    {
        var message = CreateConverter(preserveFrom: false).Convert(CreateMessage(), Alice);

        Assert.Empty(message.ReplyTo!);
    }

    [Theory]
    [InlineData("Importance", "high", Importance.High)]
    [InlineData("Importance", "low", Importance.Low)]
    [InlineData("X-Priority", "1 (Highest)", Importance.High)]
    [InlineData("X-Priority", "5 (Lowest)", Importance.Low)]
    [InlineData("X-Priority", "3 (Normal)", Importance.Normal)]
    public void Importance_IsReadFromHeaders(string header, string value, Importance expected)
    {
        var mime = CreateMessage();
        mime.Headers.Add(header, value);

        Assert.Equal(expected, CreateConverter().Convert(mime, Alice).Importance);
    }

    [Fact]
    public void Importance_DefaultsToNormal()
    {
        Assert.Equal(Importance.Normal, CreateConverter().Convert(CreateMessage(), Alice).Importance);
    }

    [Fact]
    public void RegularAttachment_IsAddedWithDecodedContent()
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        var mime = CreateMessage(b => b.Attachments.Add("report.pdf", bytes, new ContentType("application", "pdf")));

        var message = CreateConverter().Convert(mime, Alice);

        var attachment = Assert.IsType<FileAttachment>(Assert.Single(message.Attachments!));
        Assert.Equal("report.pdf", attachment.Name);
        Assert.Equal("application/pdf", attachment.ContentType);
        Assert.Equal(bytes, attachment.ContentBytes);
        Assert.False(attachment.IsInline);
        Assert.Null(attachment.ContentId);
    }

    [Fact]
    public void LinkedResource_IsInlineWithContentId()
    {
        var mime = CreateMessage(b =>
        {
            var image = b.LinkedResources.Add("logo.png", new byte[] { 9, 9, 9 }, new ContentType("image", "png"));
            image.ContentId = "logo@relay";
            b.HtmlBody = "<img src=\"cid:logo@relay\">";
        });

        var message = CreateConverter().Convert(mime, Alice);

        var attachment = Assert.IsType<FileAttachment>(Assert.Single(message.Attachments!));
        Assert.True(attachment.IsInline);
        Assert.Equal("logo@relay", attachment.ContentId);
        Assert.Equal("image/png", attachment.ContentType);
    }

    [Fact]
    public void AttachedMessage_IsAddedAsEml()
    {
        var inner = new MimeMessage { Subject = "Original: report", Body = new TextPart("plain") { Text = "inner" } };
        var mime = CreateMessage(b => b.Attachments.Add(new MessagePart { Message = inner }));

        var message = CreateConverter().Convert(mime, Alice);

        var attachment = Assert.IsType<FileAttachment>(Assert.Single(message.Attachments!));
        Assert.Equal("Original_ report.eml", attachment.Name);
        Assert.Equal("message/rfc822", attachment.ContentType);
        Assert.NotEmpty(attachment.ContentBytes!);
    }
}
