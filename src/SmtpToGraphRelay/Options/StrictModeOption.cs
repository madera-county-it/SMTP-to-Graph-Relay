using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace SmtpToGraphRelay.Options;

public enum RecipientListMode
{
    /// <summary>Only recipients matching AllowedRecipients are delivered (minus BlockedRecipients). Empty list = nobody.</summary>
    Allowlist,

    /// <summary>Everyone is delivered except recipients matching BlockedRecipients.</summary>
    Blocklist,
}

public enum BlockedRecipientAction
{
    /// <summary>Accept with 250, remove the blocked recipients, and log them.</summary>
    Drop,

    /// <summary>Refuse each blocked recipient at RCPT TO with a 550.</summary>
    Reject,

    /// <summary>Replace blocked recipients with RedirectTo and note the originals in the body.</summary>
    Redirect,
}

/// <summary>
/// Restricts who the relay may deliver to, e.g. on a test server. Enabled by this section or by the
/// <c>--strict-mode</c> command-line flag (which config cannot override).
/// </summary>
public sealed partial class StrictModeOption : IValidatableObject
{
    public const string SectionName = "StrictMode";

    public bool Enabled { get; set; }

    public RecipientListMode ListMode { get; set; } = RecipientListMode.Allowlist;

    /// <summary>Exact addresses ("user@example.org") or whole domains ("@example.org").</summary>
    public string[] AllowedRecipients { get; set; } = [];

    /// <summary>Exact addresses or "@domain" entries that are always blocked, in either list mode.</summary>
    public string[] BlockedRecipients { get; set; } = [];

    public BlockedRecipientAction BlockedAction { get; set; } = BlockedRecipientAction.Drop;

    /// <summary>Mailbox that receives blocked recipients' copies when BlockedAction is Redirect.</summary>
    public string RedirectTo { get; set; } = string.Empty;

    /// <summary>Optional text prepended to the subject of every message sent while strict mode is on.</summary>
    public string SubjectPrefix { get; set; } = string.Empty;

    public static bool IsValidAddress(string? value) => value is not null && AddressRegex().IsMatch(value);

    public static bool IsValidEntry(string? value) =>
        value is not null && (AddressRegex().IsMatch(value) || DomainEntryRegex().IsMatch(value));

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var (name, entries) in new[] { (nameof(AllowedRecipients), AllowedRecipients), (nameof(BlockedRecipients), BlockedRecipients) })
        {
            foreach (var entry in entries ?? [])
            {
                if (!IsValidEntry(entry?.Trim()))
                {
                    yield return new ValidationResult(
                        $"StrictMode:{name} entry '{entry}' must be an address (user@example.org) or a domain (@example.org).",
                        [name]);
                }
            }
        }

        if (BlockedAction == BlockedRecipientAction.Redirect && !IsValidAddress(RedirectTo?.Trim()))
        {
            yield return new ValidationResult(
                "StrictMode:RedirectTo must be a valid address when BlockedAction is Redirect.",
                [nameof(RedirectTo)]);
        }
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex AddressRegex();

    [GeneratedRegex(@"^@[^@\s]+\.[^@\s]+$")]
    private static partial Regex DomainEntryRegex();
}
