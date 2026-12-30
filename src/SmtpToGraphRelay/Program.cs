using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using SmtpToGraphRelay.Graph;
using SmtpToGraphRelay.Options;
using SmtpToGraphRelay.Smtp;

namespace SmtpToGraphRelay;

public static class Program
{
    private const string ConfigArgPrefix = "--config=";

    public static async Task<int> Main(string[] args)
    {
        var configPath = Path.GetFullPath(
            args.FirstOrDefault(a => a.StartsWith(ConfigArgPrefix, StringComparison.OrdinalIgnoreCase))
                ?[ConfigArgPrefix.Length..].Trim('"')
            ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json"));

        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"Configuration file not found: {configPath}");
            return 2;
        }

        Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();

        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
#if DEBUG
        var allowPlaintextSecrets = isDev;
#else
        const bool allowPlaintextSecrets = false;
        if (isDev)
            Log.Warning("--dev is ignored in Release builds; secrets are always read with DPAPI");
#endif

        try
        {
            // A Windows service starts in C:\Windows\System32. Make relative paths in the config
            // (e.g. the Serilog file path) resolve next to the config file instead.
            // Needs Traverse on that folder (the installer grants Read & Execute).
            Directory.SetCurrentDirectory(Path.GetDirectoryName(configPath)!);

            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = Path.GetDirectoryName(configPath),
            });

            builder.Configuration.Sources.Clear();
            ConfigureSources(builder.Configuration, configPath, args);

            builder.Services.AddWindowsService(o => o.ServiceName = "SmtpToGraphRelay");
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
            builder.Services.AddSerilog((_, lc) => lc
                .ReadFrom.Configuration(builder.Configuration)
                .Enrich.FromLogContext());

            AddValidatedOptions<RelayOption>(builder, RelayOption.SectionName);
            AddValidatedOptions<GraphOption>(builder, GraphOption.SectionName);
            AddValidatedOptions<SecretsOption>(builder, SecretsOption.SectionName);
            AddValidatedOptions<StrictModeOption>(builder, StrictModeOption.SectionName);

            builder.Services.AddGraphRelay(allowPlaintextSecrets);
            builder.Services.AddSingleton<GraphMessageStore>();
            builder.Services.AddSingleton<StrictModeMailboxFilter>();
            builder.Services.AddHostedService<SmtpListenerService>();

            Log.Information("Starting SmtpToGraphRelay {Version} with config {ConfigPath}", AppVersion, configPath);
            await builder.Build().RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "SmtpToGraphRelay terminated unexpectedly");
            WriteFatalToEventLog(ex, configPath);
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    /// <summary>Event Log source registered by Install-SmtpToGraphRelay.ps1.</summary>
    public const string EventLogSource = "SmtpToGraphRelay";

    /// <summary>
    /// Records a fatal error in the Application event log, so it is visible even when the file log
    /// could not be opened (bad path, missing permissions). Does nothing if the source is not registered.
    /// </summary>
    private static void WriteFatalToEventLog(Exception ex, string configPath)
    {
        try
        {
            if (!System.Diagnostics.EventLog.SourceExists(EventLogSource))
                return;
            var message = $"SmtpToGraphRelay {AppVersion} stopped: {ex.GetBaseException().Message}\n\nConfig: {configPath}\nAccount: {Environment.UserDomainName}\\{Environment.UserName}\n\n{ex}";
            if (message.Length > 30000)
                message = message[..30000];
            System.Diagnostics.EventLog.WriteEntry(EventLogSource, message, System.Diagnostics.EventLogEntryType.Error, 1000);
        }
        catch
        {
            // The event log is a best-effort extra; the console and file logs already have the error.
        }
    }

    public const string StrictModeArg = "--strict-mode";

    public static string AppVersion { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>
    /// Configuration sources, lowest to highest precedence: the config file, SMTPRELAY_* environment
    /// variables, then <c>--strict-mode</c>, which forces StrictMode:Enabled so a replaced config file or
    /// an environment variable cannot turn strict mode off.
    /// </summary>
    public static IConfigurationBuilder ConfigureSources(IConfigurationBuilder configuration, string configPath, string[] args)
    {
        configuration
            .AddJsonFile(configPath, optional: false, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "SMTPRELAY_");

        if (args.Any(a => string.Equals(a, StrictModeArg, StringComparison.OrdinalIgnoreCase)))
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{StrictModeOption.SectionName}:{nameof(StrictModeOption.Enabled)}"] = "true",
            });
        }

        return configuration;
    }

    private static void AddValidatedOptions<T>(HostApplicationBuilder builder, string section) where T : class =>
        builder.Services.AddOptions<T>()
            .Bind(builder.Configuration.GetSection(section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
}
