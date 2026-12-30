namespace SmtpToGraphRelay.Secrets;

/// <summary>Decrypted Graph app-registration credentials.</summary>
public sealed record GraphSecrets(string TenantId, string ClientId, string ClientSecret)
{
    // Keep the secret out of logs/debugger output if the record is ever formatted.
    public override string ToString() => $"GraphSecrets {{ TenantId = {TenantId}, ClientId = {ClientId}, ClientSecret = *** }}";
}
