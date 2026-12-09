using Microsoft.Extensions.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.Providers.RavenDb.Hosting;

[assembly: RegisterProvider("RavenDBDatabase", "GrainDirectory", "Silo", typeof(RavenDbDatabaseResourceGrainDirectoryProviderBuilder))]

namespace Orleans.Providers.RavenDb.Hosting
{
    internal sealed class RavenDbDatabaseResourceGrainDirectoryProviderBuilder : IProviderBuilder<ISiloBuilder>
    {
        public void Configure(ISiloBuilder builder, string? name, IConfigurationSection section)
        {
            RavenDbDatabaseResourceClusteringProviderBuilder.ConfigureSectionFromServiceKey(builder.Configuration, section);
            builder.AddRavenDbGrainDirectory(name ?? GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY, section.Bind);
        }
    }
}
