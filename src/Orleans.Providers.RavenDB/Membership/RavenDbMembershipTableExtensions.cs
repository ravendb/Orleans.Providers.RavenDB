using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Providers.RavenDb.Configuration;
using Raven.Client.Documents;

namespace Orleans.Providers.RavenDb.Membership;

/// <summary>
/// Extension methods for configuring RavenDB as the membership table storage in Orleans.
/// </summary>
public static class RavenDbMembershipTableExtensions
{
    /// <summary>
    /// Configures RavenDB as the membership table provider for the Orleans silo.
    /// </summary>
    /// <param name="builder">The Orleans silo builder.</param>
    /// <param name="configureOptions">An action to configure <see cref="RavenDbMembershipOptions"/>.</param>
    /// <returns>The updated <see cref="ISiloBuilder"/> instance.</returns>
    public static ISiloBuilder UseRavenDbMembershipTable(this ISiloBuilder builder, Action<RavenDbMembershipOptions> configureOptions)
    {
        return builder.ConfigureServices(services =>
        {
            services.AddOptions<RavenDbMembershipOptions>()
                .Configure(configureOptions)
                .PostConfigure<IOptions<ClusterOptions>>(UseClusterIdFromClusterOptions);

            services.AddSingleton(sp => sp.GetRequiredService<IOptions<RavenDbMembershipOptions>>().Value);

            services.AddSingleton<IMembershipTable, RavenDbMembershipTable>();
        });
    }

    /// <summary>
    /// Configures RavenDB as the membership table provider for the Orleans silo using an existing DocumentStore.
    /// </summary>
    /// <param name="builder">The Orleans silo builder.</param>
    /// <param name="documentStore">An existing initialized RavenDB <see cref="IDocumentStore"/> to be used by the membership provider.</param>
    /// <param name="configureOptions">An action to configure <see cref="RavenDbMembershipOptions"/>.</param>
    /// <returns>The updated <see cref="ISiloBuilder"/> instance.</returns>
    public static ISiloBuilder UseRavenDbMembershipTable(this ISiloBuilder builder, IDocumentStore documentStore, Action<RavenDbMembershipOptions>? configureOptions = null)
    {
        return builder.ConfigureServices(services =>
        {
            services.AddOptions<RavenDbMembershipOptions>()
                .Configure(o =>
                {
                    o.DocumentStore = documentStore;
                    configureOptions?.Invoke(o);
                })
                .PostConfigure<IOptions<ClusterOptions>>(UseClusterIdFromClusterOptions);

            services.AddSingleton(sp => sp.GetRequiredService<IOptions<RavenDbMembershipOptions>>().Value);

            services.AddSingleton<IMembershipTable, RavenDbMembershipTable>();
        });
    }

    // Without a ClusterId of its own, the membership table uses the cluster ID Orleans is configured with, like Orleans'
    // other membership providers do.
    private static void UseClusterIdFromClusterOptions(RavenDbMembershipOptions options, IOptions<ClusterOptions> clusterOptions)
    {
        if (string.IsNullOrWhiteSpace(options.ClusterId))
            options.ClusterId = clusterOptions.Value.ClusterId;
    }
}
