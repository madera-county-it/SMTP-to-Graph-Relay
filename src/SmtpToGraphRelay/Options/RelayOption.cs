using System.ComponentModel.DataAnnotations;
using System.Net;

namespace SmtpToGraphRelay.Options;

public sealed class RelayOption : IValidatableObject
{
    public const string SectionName = "Relay";

    /// <summary>IP address the SMTP listener binds to. Defaults to loopback (same-machine clients only).</summary>
    [Required]
    public string ListenAddress { get; set; } = "127.0.0.1";

    [Range(1, 65535)]
    public int Port { get; set; } = 2525;

    [Range(1, 150)]
    public int MaxMessageSizeMb { get; set; } = 25;

    public bool PreserveOriginalFromAsReplyTo { get; set; } = true;

    internal IPAddress GetListenIPAddress() => IPAddress.Parse(ListenAddress);

    internal int MaxMessageSizeBytes => MaxMessageSizeMb * 1024 * 1024;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IPAddress.TryParse(ListenAddress, out _))
        {
            yield return new ValidationResult(
                $"Relay:ListenAddress '{ListenAddress}' is not a valid IP address.",
                [nameof(ListenAddress)]);
        }
    }
}
