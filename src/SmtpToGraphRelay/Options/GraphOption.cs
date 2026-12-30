using System.ComponentModel.DataAnnotations;

namespace SmtpToGraphRelay.Options;

public sealed class GraphOption
{
    public const string SectionName = "Graph";

    [Required(AllowEmptyStrings = false)]
    public string SenderUserPrincipalName { get; set; } = string.Empty;

    public bool SaveToSentItems { get; set; } = true;

    /// <summary>
    /// When true, messages whose Graph payload exceeds the ~4 MB sendMail limit are sent by
    /// creating a draft, uploading attachments in chunks, then sending the draft.
    /// Requires the Mail.ReadWrite application permission in addition to Mail.Send.
    /// </summary>
    public bool EnableLargeMessageUpload { get; set; }
}
