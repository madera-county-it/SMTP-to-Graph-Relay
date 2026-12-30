using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using SmtpToGraphRelay.Options;
using SmtpToGraphRelay.Secrets;

namespace SmtpToGraphRelay.Graph;

public static class GraphServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="GraphServiceClient"/> authenticated with the app-registration
    /// credentials read from the DPAPI secrets file, plus the message converter and sender.
    /// </summary>
    public static IServiceCollection AddGraphRelay(this IServiceCollection services, bool allowPlaintextSecrets)
    {
        services.AddSingleton(sp =>
        {
            var secretsOption = sp.GetRequiredService<IOptions<SecretsOption>>().Value;
            var reader = new SecretsReader(SecretsReader.ParseScope(secretsOption.Scope), allowPlaintextSecrets);
            var secrets = reader.Load(secretsOption.Path);

            var credential = new ClientSecretCredential(secrets.TenantId, secrets.ClientId, secrets.ClientSecret);
            return new GraphServiceClient(credential);
        });

        services.AddSingleton<RecipientPolicy>();
        services.AddSingleton<IMessageConverter, MimeMessageConverter>();
        services.AddSingleton<IGraphSender, GraphSender>();
        return services;
    }
}
