using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.Graph.Models;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Graph;

/// <summary>
/// Strict-mode recipient rules. A blocklist match always wins; in Allowlist mode a recipient must
/// also match the allowlist (an empty allowlist blocks everyone).
/// </summary>
public sealed partial class RecipientPolicy
{
    private readonly HashSet<string> _allowedAddresses;
    private readonly HashSet<string> _allowedDomains;
    private readonly HashSet<string> _blockedAddresses;
    private readonly HashSet<string> _blockedDomains;

    public RecipientPolicy(IOptions<StrictModeOption> options)
    {
        Options = options.Value;
        (_allowedAddresses, _allowedDomains) = Split(Options.AllowedRecipients);
        (_blockedAddresses, _blockedDomains) = Split(Options.BlockedRecipients);
    }

    public StrictModeOption Options { get; }

    public bool Enabled => Options.Enabled;

    public bool IsAllowed(string address)
    {
        if (!Enabled)
            return true;

        if (Matches(address, _blockedAddresses, _blockedDomains))
            return false;

        return Options.ListMode == RecipientListMode.Blocklist
            || Matches(address, _allowedAddresses, _allowedDomains);
    }

    /// <summary>
    /// Applies the policy to the final Graph message: removes blocked recipients (Drop/Reject) or
    /// replaces them with RedirectTo (Redirect), and adds the subject prefix.
    /// </summary>
    public PolicyResult Apply(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!Enabled)
            return new PolicyResult([], CountRecipients(message));

        var blocked = new List<BlockedRecipient>();
        message.ToRecipients = Filter(message.ToRecipients, "To", blocked);
        message.CcRecipients = Filter(message.CcRecipients, "Cc", blocked);
        message.BccRecipients = Filter(message.BccRecipients, "Bcc", blocked);

        if (blocked.Count > 0 && Options.BlockedAction == BlockedRecipientAction.Redirect)
        {
            var redirectTo = Options.RedirectTo.Trim();
            var alreadyPresent = new[] { message.ToRecipients, message.CcRecipients, message.BccRecipients }
                .SelectMany(list => list!)
                .Any(r => string.Equals(r.EmailAddress?.Address, redirectTo, StringComparison.OrdinalIgnoreCase));
            if (!alreadyPresent)
                message.ToRecipients!.Add(new Recipient { EmailAddress = new EmailAddress { Address = redirectTo } });

            AddRedirectBanner(message, blocked);
        }

        var remaining = CountRecipients(message);
        if (remaining > 0 && !string.IsNullOrEmpty(Options.SubjectPrefix)
            && !(message.Subject ?? string.Empty).StartsWith(Options.SubjectPrefix, StringComparison.Ordinal))
        {
            message.Subject = Options.SubjectPrefix + message.Subject;
        }

        return new PolicyResult(blocked, remaining);
    }

    private List<Recipient> Filter(List<Recipient>? recipients, string role, List<BlockedRecipient> blocked)
    {
        var kept = new List<Recipient>();
        foreach (var recipient in recipients ?? [])
        {
            var address = recipient.EmailAddress?.Address ?? string.Empty;
            if (IsAllowed(address))
                kept.Add(recipient);
            else
                blocked.Add(new BlockedRecipient(role, address));
        }
        return kept;
    }

    private static void AddRedirectBanner(Message message, IReadOnlyList<BlockedRecipient> blocked)
    {
        var summary = string.Join("; ", blocked
            .GroupBy(b => b.Role)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(b => b.Address))}"));
        const string intro = "[SmtpToGraphRelay strict mode] This message was redirected. Original blocked recipients - ";

        message.Body ??= new ItemBody { ContentType = BodyType.Text, Content = string.Empty };
        var content = message.Body.Content ?? string.Empty;

        if (message.Body.ContentType == BodyType.Html)
        {
            var banner = "<div style=\"border:2px solid #c00;padding:8px;margin-bottom:12px;font-family:sans-serif\">"
                         + WebUtility.HtmlEncode(intro + summary) + "</div>";
            var bodyTag = BodyTagRegex().Match(content);
            message.Body.Content = bodyTag.Success
                ? content.Insert(bodyTag.Index + bodyTag.Length, banner)
                : banner + content;
        }
        else
        {
            message.Body.Content = new StringBuilder()
                .AppendLine(intro + summary)
                .AppendLine(new string('-', 60))
                .AppendLine()
                .Append(content)
                .ToString();
        }
    }

    private static bool Matches(string address, HashSet<string> addresses, HashSet<string> domains)
    {
        if (addresses.Contains(address))
            return true;

        var at = address.LastIndexOf('@');
        return at >= 0 && domains.Contains(address[(at + 1)..]);
    }

    private static (HashSet<string> Addresses, HashSet<string> Domains) Split(IEnumerable<string>? entries)
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in entries ?? [])
        {
            var entry = raw?.Trim();
            if (string.IsNullOrEmpty(entry))
                continue;
            if (entry.StartsWith('@'))
                domains.Add(entry[1..]);
            else
                addresses.Add(entry);
        }
        return (addresses, domains);
    }

    private static int CountRecipients(Message message) =>
        (message.ToRecipients?.Count ?? 0) + (message.CcRecipients?.Count ?? 0) + (message.BccRecipients?.Count ?? 0);

    [GeneratedRegex("<body[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BodyTagRegex();
}

public sealed record BlockedRecipient(string Role, string Address);

public sealed record PolicyResult(IReadOnlyList<BlockedRecipient> Blocked, int RemainingRecipients);
