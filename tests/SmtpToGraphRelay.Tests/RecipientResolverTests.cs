using MimeKit;
using SmtpToGraphRelay.Graph;

namespace SmtpToGraphRelay.Tests;

public class RecipientResolverTests
{
    private static MimeMessage Message()
    {
        var mime = new MimeMessage();
        mime.To.Add(new MailboxAddress("To", "to@example.org"));
        mime.Cc.Add(new MailboxAddress("Cc", "cc@example.org"));
        return mime;
    }

    private static IEnumerable<string> Addresses(IEnumerable<MailboxAddress> list) => list.Select(m => m.Address);

    [Fact]
    public void HeaderRecipientsInEnvelope_KeepTheirRole()
    {
        var result = RecipientResolver.Resolve(Message(), ["to@example.org", "cc@example.org"]);

        Assert.Equal(["to@example.org"], Addresses(result.To));
        Assert.Equal(["cc@example.org"], Addresses(result.Cc));
        Assert.Empty(result.Bcc);
    }

    [Fact]
    public void EnvelopeOnlyRecipients_BecomeBcc_InEnvelopeOrder()
    {
        var result = RecipientResolver.Resolve(Message(), ["z@example.org", "to@example.org", "a@example.org"]);

        Assert.Equal(["z@example.org", "a@example.org"], Addresses(result.Bcc));
    }

    [Fact]
    public void HeaderOnlyRecipients_AreDropped()
    {
        var result = RecipientResolver.Resolve(Message(), ["to@example.org"]);

        Assert.Equal(["to@example.org"], Addresses(result.To));
        Assert.Empty(result.Cc);
        Assert.Equal(1, result.Count);
    }

    [Fact]
    public void Matching_IsCaseInsensitive_AndDeduplicated()
    {
        var mime = Message();
        mime.Cc.Add(new MailboxAddress("Dup", "TO@example.org"));

        var result = RecipientResolver.Resolve(mime, ["To@Example.org"]);

        Assert.Equal(["to@example.org"], Addresses(result.To));
        Assert.Empty(result.Cc);
        Assert.Empty(result.Bcc);
    }

    [Fact]
    public void EmptyEnvelope_FallsBackToHeaders()
    {
        var mime = Message();
        mime.Bcc.Add(new MailboxAddress("Bcc", "bcc@example.org"));

        var result = RecipientResolver.Resolve(mime, []);

        Assert.Equal(3, result.Count);
        Assert.Equal(["bcc@example.org"], Addresses(result.Bcc));
    }
}
