using Microsoft.Extensions.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.Providers.RavenDb.Hosting;

[assembly: RegisterProvider("RavenDbGrainDirectory", "GrainDirectory", "Silo", typeof(RavenDbGrainDirectoryProviderBuilder))]

namespace Orleans.Providers.RavenDb.Hosting
{
    internal sealed class RavenDbGrainDirectoryProviderBuilder : IProviderBuilder<ISiloBuilder>
    {
        public void Configure(ISiloBuilder builder, string? name, IConfigurationSection section)
        {
            builder.AddRavenDbGrainDirectory(name ?? GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY, section.Bind);
        }
    }
}
