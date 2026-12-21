using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Runtime.Hosting;

namespace Orleans.Providers.RavenDb.GrainDirectory
{
    /// <summary>
    /// Extension methods for configuring the RavenDB grain directory in Orleans.
    /// </summary>
    public static class RavenDbGrainDirectoryExtensions
    {
        /// <summary>
        /// Uses the RavenDB grain directory for every grain type that does not name another directory.
        /// </summary>
        /// <param name="builder">The silo builder.</param>
        /// <param name="configureOptions">A delegate to configure <see cref="RavenDbGrainDirectoryOptions"/>.</param>
        /// <returns>The silo builder.</returns>
        public static ISiloBuilder UseRavenDbGrainDirectoryAsDefault(this ISiloBuilder builder, Action<RavenDbGrainDirectoryOptions> configureOptions)
        {
            return builder.AddRavenDbGrainDirectory(GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY, configureOptions);
        }

        /// <summary>
        /// Adds a named RavenDB grain directory, used by grain types marked with <c>[GrainDirectory("name")]</c>.
        /// </summary>
        /// <param name="builder">The silo builder.</param>
        /// <param name="name">The grain directory name.</param>
        /// <param name="configureOptions">A delegate to configure <see cref="RavenDbGrainDirectoryOptions"/>.</param>
        /// <returns>The silo builder.</returns>
        public static ISiloBuilder AddRavenDbGrainDirectory(this ISiloBuilder builder, string name, Action<RavenDbGrainDirectoryOptions> configureOptions)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(configureOptions);

            return builder.ConfigureServices(services =>
            {
                services.AddOptions<RavenDbGrainDirectoryOptions>(name).Configure(configureOptions);
                services.AddTransient<IConfigurationValidator>(sp => new RavenDbOptionsValidator<RavenDbGrainDirectoryOptions>(
                    sp.GetRequiredService<IOptionsMonitor<RavenDbGrainDirectoryOptions>>().Get(name),
                    name));
                services.ConfigureNamedOptionForLogging<RavenDbGrainDirectoryOptions>(name);
                services.AddGrainDirectory(name, (sp, key) => ActivatorUtilities.CreateInstance<RavenDbGrainDirectory>(
                    sp,
                    sp.GetOptionsByName<RavenDbGrainDirectoryOptions>(key)));
            });
        }
    }
}
