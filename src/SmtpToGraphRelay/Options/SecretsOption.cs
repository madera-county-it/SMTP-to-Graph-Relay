using System.ComponentModel.DataAnnotations;

namespace SmtpToGraphRelay.Options;

public sealed class SecretsOption
{
    public const string SectionName = "Secrets";

    /// <summary>Path to the DPAPI-protected secrets file. Environment variables (%VAR%) are expanded.</summary>
    [Required(AllowEmptyStrings = false)]
    public string Path { get; set; } = @"%ProgramData%\SmtpToGraphRelay\secrets\graph-secrets.dpapi.json";

    /// <summary>"LocalMachine" or "CurrentUser".</summary>
    [Required]
    [RegularExpression("^(?i)(LocalMachine|CurrentUser)$", ErrorMessage = "Secrets:Scope must be LocalMachine or CurrentUser.")]
    public string Scope { get; set; } = "LocalMachine";
}
