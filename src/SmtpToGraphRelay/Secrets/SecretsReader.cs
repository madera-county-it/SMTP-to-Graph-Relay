using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmtpToGraphRelay.Secrets;

/// <summary>
/// Reads the DPAPI-protected JSON file (written by scripts/New-GraphSecret.ps1) containing
/// tenantId, clientId and clientSecret.
/// </summary>
public sealed class SecretsReader
{
    private readonly DataProtectionScope _scope;
    private readonly bool _allowPlaintext;

    /// <param name="scope">DPAPI scope the file must have been written with.</param>
    /// <param name="allowPlaintext">Development only: treat values as cleartext instead of DPAPI blobs.</param>
    public SecretsReader(DataProtectionScope scope, bool allowPlaintext = false)
    {
        _scope = scope;
        _allowPlaintext = allowPlaintext;
    }

    public static DataProtectionScope ParseScope(string? scope) =>
        string.Equals(scope, nameof(DataProtectionScope.CurrentUser), StringComparison.OrdinalIgnoreCase)
            ? DataProtectionScope.CurrentUser
            : DataProtectionScope.LocalMachine;

    public GraphSecrets Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var resolvedPath = Environment.ExpandEnvironmentVariables(path);
        if (!File.Exists(resolvedPath))
            throw new FileNotFoundException("DPAPI secrets file not found.", resolvedPath);

        var dto = JsonSerializer.Deserialize<SecretsFile>(File.ReadAllText(resolvedPath))
                  ?? throw new InvalidDataException("Secrets file is empty or not valid JSON.");

        if (!string.Equals(dto.Scope, _scope.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Secrets file scope '{dto.Scope}' does not match configured scope '{_scope}'. " +
                "Update Secrets:Scope in appsettings.json or recreate the secrets file with New-GraphSecret.ps1.");
        }

        var values = dto.Values ?? throw new InvalidDataException("Secrets file has no 'values' section.");

        return new GraphSecrets(
            Decode(values.TenantId, "tenantId"),
            Decode(values.ClientId, "clientId"),
            Decode(values.ClientSecret, "clientSecret"));
    }

    private string Decode(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"Secrets file value '{name}' is missing.");

        if (_allowPlaintext)
            return value;

        byte[] clear;
        try
        {
            clear = ProtectedData.Unprotect(Convert.FromBase64String(value), optionalEntropy: null, _scope);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new InvalidDataException(
                $"Secrets value '{name}' could not be decrypted with DPAPI ({_scope}). " +
                "Re-create the file on this machine with scripts/New-GraphSecret.ps1.", ex);
        }

        try
        {
            return Encoding.UTF8.GetString(clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private sealed class SecretsFile
    {
        [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; }
        [JsonPropertyName("scope")] public string Scope { get; set; } = "LocalMachine";
        [JsonPropertyName("createdUtc")] public DateTimeOffset CreatedUtc { get; set; }
        [JsonPropertyName("values")] public SecretValues? Values { get; set; }
    }

    private sealed class SecretValues
    {
        [JsonPropertyName("tenantId")] public string? TenantId { get; set; }
        [JsonPropertyName("clientId")] public string? ClientId { get; set; }
        [JsonPropertyName("clientSecret")] public string? ClientSecret { get; set; }
    }
}
