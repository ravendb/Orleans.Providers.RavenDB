using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Runtime;
using Orleans.Transactions.Abstractions;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// Extension methods for configuring the RavenDB transactional state storage in Orleans.
    /// </summary>
    public static class RavenDbTransactionalStateExtensions
    {
        /// <summary>
        /// Uses RavenDB for every transactional state that does not name another storage.
        /// </summary>
        /// <param name="builder">The silo builder.</param>
        /// <param name="configureOptions">A delegate to configure <see cref="RavenDbTransactionalStateOptions"/>.</param>
        /// <returns>The silo builder.</returns>
        public static ISiloBuilder AddRavenDbTransactionalStateStorageAsDefault(
            this ISiloBuilder builder,
            Action<RavenDbTransactionalStateOptions> configureOptions)
        {
            return builder.AddRavenDbTransactionalStateStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME, configureOptions);
        }

        /// <summary>
        /// Adds a named RavenDB transactional state storage, used by states marked with
        /// <c>[TransactionalState("state", "name")]</c>.
        /// </summary>
        /// <param name="builder">The silo builder.</param>
        /// <param name="name">The transactional state storage name.</param>
        /// <param name="configureOptions">A delegate to configure <see cref="RavenDbTransactionalStateOptions"/>.</param>
        /// <returns>The silo builder.</returns>
        public static ISiloBuilder AddRavenDbTransactionalStateStorage(
            this ISiloBuilder builder,
            string name,
            Action<RavenDbTransactionalStateOptions> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(configureOptions);

            return builder.ConfigureServices(services =>
            {
                services.AddOptions<RavenDbTransactionalStateOptions>(name).Configure(configureOptions);
                services.AddTransient<IConfigurationValidator>(sp => new RavenDbOptionsValidator<RavenDbTransactionalStateOptions>(
                    sp.GetRequiredService<IOptionsMonitor<RavenDbTransactionalStateOptions>>().Get(name),
                    name));
                services.ConfigureNamedOptionForLogging<RavenDbTransactionalStateOptions>(name);

                // Orleans asks for the unnamed factory when a state names no storage: that is the default one.
                services.TryAddSingleton<ITransactionalStateStorageFactory>(sp =>
                    sp.GetKeyedService<ITransactionalStateStorageFactory>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME)!);
                services.AddKeyedSingleton<ITransactionalStateStorageFactory>(name, (sp, key) =>
                    RavenDbTransactionalStateStorageFactory.Create(sp, (string)key!));
                services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp =>
                    (ILifecycleParticipant<ISiloLifecycle>)sp.GetRequiredKeyedService<ITransactionalStateStorageFactory>(name));
            });
        }
    }
}
