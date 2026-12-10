using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Orleans.Hosting;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.TestingHost;
using UnitTests.Grains;

namespace UnitTests.Infrastructure;

/// <summary>
/// A two-silo test cluster whose <see cref="BankAccountGrain"/> keeps its balance in the RavenDB transactional state storage.
/// </summary>
public class RavenDbTransactionsClusterFixture : RavenDbFixture
{
    protected override void ConfigureTestCluster(TestClusterBuilder builder)
    {
        builder.Options.InitialSilosCount = 2;
        builder.Properties["Database"] = TestDatabaseName;
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        builder.AddClientBuilderConfigurator<ClientConfigurator>();
    }

    private class SiloConfigurator : IHostConfigurator
    {
        public void Configure(IHostBuilder hostBuilder)
        {
            var databaseName = hostBuilder.GetConfigurationValue("Database");

            hostBuilder.UseOrleans((_, siloBuilder) => siloBuilder
                .UseTransactions()
                .AddRavenDbTransactionalStateStorageAsDefault(options =>
                {
                    options.DatabaseName = databaseName;
                    options.Urls = [ServerUrl.AbsoluteUri];
                }));
        }
    }

    private class ClientConfigurator : IClientBuilderConfigurator
    {
        public void Configure(IConfiguration configuration, IClientBuilder clientBuilder) => clientBuilder.UseTransactions();
    }
}
