using MimeKit;

namespace SmtpToGraphRelay.Graph;

/// <summary>
/// Decides who a relayed message is delivered to. The SMTP envelope (RCPT TO) is authoritative:
/// header To/Cc entries that are also envelope recipients keep their visible role, envelope-only
/// recipients (e.g. Bcc, whose header clients strip) become Bcc, and header-only addresses are
/// dropped so a crafted header cannot add recipients the client never submitted.
/// </summary>
public static class RecipientResolver
{
    public static ResolvedRecipients Resolve(MimeMessage mime, IReadOnlyCollection<string> envelopeRecipients)
    {
        ArgumentNullException.ThrowIfNull(mime);
        ArgumentNullException.ThrowIfNull(envelopeRecipients);

        // No envelope information (should not happen over SMTP): fall back to the headers.
        if (envelopeRecipients.Count == 0)
        {
            return new ResolvedRecipients(
                Distinct(mime.To.Mailboxes),
                Distinct(mime.Cc.Mailboxes),
                Distinct(mime.Bcc.Mailboxes));
        }

        var remaining = new HashSet<string>(envelopeRecipients, StringComparer.OrdinalIgnoreCase);

        List<MailboxAddress> Take(IEnumerable<MailboxAddress> header)
        {
            var result = new List<MailboxAddress>();
            foreach (var mailbox in header)
            {
                if (remaining.Remove(mailbox.Address))
                    result.Add(mailbox);
            }
            return result;
        }

        var to = Take(mime.To.Mailboxes);
        var cc = Take(mime.Cc.Mailboxes);
        var bcc = Take(mime.Bcc.Mailboxes);

        // Preserve envelope order for addresses that appear in no header.
        foreach (var address in envelopeRecipients)
        {
            if (remaining.Remove(address))
                bcc.Add(new MailboxAddress(null, address));
        }

        return new ResolvedRecipients(to, cc, bcc);
    }

    private static List<MailboxAddress> Distinct(IEnumerable<MailboxAddress> mailboxes) =>
        mailboxes.DistinctBy(m => m.Address, StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed record ResolvedRecipients(
    IReadOnlyList<MailboxAddress> To,
    IReadOnlyList<MailboxAddress> Cc,
    IReadOnlyList<MailboxAddress> Bcc)
{
    public int Count => To.Count + Cc.Count + Bcc.Count;
}
