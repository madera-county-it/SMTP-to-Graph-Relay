using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using SmtpToGraphRelay.Options;

namespace SmtpToGraphRelay.Tests;

public sealed class StrictModeConfigurationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("smtprelay-config-").FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SMTPRELAY_StrictMode__Enabled", null);
        Directory.Delete(_dir, recursive: true);
    }

    private static List<ValidationResult> Validate(StrictModeOption options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    private StrictModeOption Load(string json, params string[] args)
    {
        var path = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(path, json);
        var configuration = Program.ConfigureSources(new ConfigurationBuilder(), path, args).Build();
        return configuration.GetSection(StrictModeOption.SectionName).Get<StrictModeOption>() ?? new StrictModeOption();
    }

    [Theory]
    [InlineData("bob")]
    [InlineData("@")]
    [InlineData("a@@b.org")]
    [InlineData("@nodot")]
    [InlineData("has space@example.org")]
    public void InvalidEntries_FailValidation(string entry)
    {
        Assert.NotEmpty(Validate(new StrictModeOption { AllowedRecipients = [entry] }));
        Assert.NotEmpty(Validate(new StrictModeOption { BlockedRecipients = [entry] }));
    }

    [Fact]
    public void ValidEntries_PassValidation()
    {
        Assert.Empty(Validate(new StrictModeOption { AllowedRecipients = ["user@example.org", "@example.org"] }));
    }

    [Fact]
    public void Redirect_RequiresRedirectTo()
    {
        Assert.NotEmpty(Validate(new StrictModeOption { BlockedAction = BlockedRecipientAction.Redirect }));
        Assert.Empty(Validate(new StrictModeOption { BlockedAction = BlockedRecipientAction.Redirect, RedirectTo = "qa@example.org" }));
    }

    [Fact]
    public void Config_BindsAllSettings()
    {
        var options = Load("""
            { "StrictMode": { "Enabled": true, "ListMode": "blocklist", "BlockedRecipients": ["@example.net"],
              "BlockedAction": "Redirect", "RedirectTo": "qa@example.org", "SubjectPrefix": "[TEST] " } }
            """);

        Assert.True(options.Enabled);
        Assert.Equal(RecipientListMode.Blocklist, options.ListMode);
        Assert.Equal(["@example.net"], options.BlockedRecipients);
        Assert.Equal(BlockedRecipientAction.Redirect, options.BlockedAction);
        Assert.Equal("qa@example.org", options.RedirectTo);
        Assert.Equal("[TEST] ", options.SubjectPrefix);
    }

    [Fact]
    public void StrictModeArg_ForcesEnabled_OverConfigAndEnvironment()
    {
        Environment.SetEnvironmentVariable("SMTPRELAY_StrictMode__Enabled", "false");

        var options = Load("""{ "StrictMode": { "Enabled": false } }""", "--config=x", "--strict-mode");

        Assert.True(options.Enabled);
    }

    [Fact]
    public void StrictModeArg_WithProdConfig_FallsBackToBlockEverything()
    {
        var options = Load("""{ "Relay": { "Port": 2525 } }""", "--strict-mode");

        Assert.True(options.Enabled);
        Assert.Equal(RecipientListMode.Allowlist, options.ListMode);
        Assert.Empty(options.AllowedRecipients);
    }

    [Fact]
    public void WithoutArg_ConfigControlsEnabled()
    {
        Assert.False(Load("""{ "StrictMode": { "Enabled": false } }""").Enabled);
    }
}
