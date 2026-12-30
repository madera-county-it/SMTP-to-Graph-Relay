using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmtpToGraphRelay.Secrets;

namespace SmtpToGraphRelay.Tests;

public sealed class SecretsReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("smtprelay-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteFile(string scope, string tenant, string client, string secret)
    {
        var path = Path.Combine(_dir, "graph-secrets.dpapi.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            scope,
            createdUtc = DateTimeOffset.UtcNow,
            values = new { tenantId = tenant, clientId = client, clientSecret = secret },
        }));
        return path;
    }

    private static string Protect(string value) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));

    [Fact]
    public void Load_DecryptsDpapiValues()
    {
        var path = WriteFile("CurrentUser", Protect("tenant"), Protect("client"), Protect("s3cret"));

        var secrets = new SecretsReader(DataProtectionScope.CurrentUser).Load(path);

        Assert.Equal(new GraphSecrets("tenant", "client", "s3cret"), secrets);
        Assert.DoesNotContain("s3cret", secrets.ToString());
    }

    [Fact]
    public void Load_ExpandsEnvironmentVariables()
    {
        WriteFile("CurrentUser", Protect("t"), Protect("c"), Protect("s"));
        Environment.SetEnvironmentVariable("SMTPRELAY_TEST_DIR", _dir);

        var secrets = new SecretsReader(DataProtectionScope.CurrentUser)
            .Load(@"%SMTPRELAY_TEST_DIR%\graph-secrets.dpapi.json");

        Assert.Equal("t", secrets.TenantId);
    }

    [Fact]
    public void Load_RejectsScopeMismatch()
    {
        var path = WriteFile("LocalMachine", "x", "y", "z");

        var ex = Assert.Throws<InvalidOperationException>(() => new SecretsReader(DataProtectionScope.CurrentUser).Load(path));
        Assert.Contains("does not match", ex.Message);
    }

    [Fact]
    public void Load_ThrowsWhenFileMissing()
    {
        Assert.Throws<FileNotFoundException>(() =>
            new SecretsReader(DataProtectionScope.LocalMachine).Load(Path.Combine(_dir, "missing.json")));
    }

    [Fact]
    public void Load_RejectsMissingValue()
    {
        var path = WriteFile("CurrentUser", Protect("t"), "", Protect("s"));

        Assert.Throws<InvalidDataException>(() => new SecretsReader(DataProtectionScope.CurrentUser).Load(path));
    }

    [Fact]
    public void Load_AllowsPlaintextOnlyWhenRequested()
    {
        var path = WriteFile("CurrentUser", "tenant", "client", "secret");

        Assert.Equal("secret", new SecretsReader(DataProtectionScope.CurrentUser, allowPlaintext: true).Load(path).ClientSecret);
        var ex = Assert.Throws<InvalidDataException>(() => new SecretsReader(DataProtectionScope.CurrentUser).Load(path));
        Assert.Contains("New-GraphSecret.ps1", ex.Message);
    }

    [Theory]
    [InlineData("CurrentUser", DataProtectionScope.CurrentUser)]
    [InlineData("currentuser", DataProtectionScope.CurrentUser)]
    [InlineData("LocalMachine", DataProtectionScope.LocalMachine)]
    [InlineData(null, DataProtectionScope.LocalMachine)]
    public void ParseScope_MapsConfigValue(string? value, DataProtectionScope expected)
    {
        Assert.Equal(expected, SecretsReader.ParseScope(value));
    }
}
