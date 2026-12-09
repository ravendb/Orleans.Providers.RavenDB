using Microsoft.Extensions.Hosting;
using Orleans.Hosting;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.TestingHost;
using UnitTests.Grains;

namespace UnitTests.Infrastructure;

/// <summary>
/// A two-silo test cluster whose <see cref="DirectoryTestGrain"/> uses the RavenDB grain directory.
/// </summary>
public class RavenDbGrainDirectoryClusterFixture : RavenDbFixture
{
    protected override void ConfigureTestCluster(TestClusterBuilder builder)
    {
        builder.Options.InitialSilosCount = 2;
        builder.Properties["Database"] = TestDatabaseName;
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
    }

    private class SiloConfigurator : IHostConfigurator
    {
        public void Configure(IHostBuilder hostBuilder)
        {
            var databaseName = hostBuilder.GetConfigurationValue("Database");

            hostBuilder.UseOrleans((_, siloBuilder) =>
                siloBuilder.AddRavenDbGrainDirectory(DirectoryTestGrain.DirectoryName, options =>
                {
                    options.DatabaseName = databaseName;
                    options.Urls = [ServerUrl.AbsoluteUri];
                }));
        }
    }
}
