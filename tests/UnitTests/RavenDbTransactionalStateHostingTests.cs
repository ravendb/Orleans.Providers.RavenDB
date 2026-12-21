using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Orleans.Hosting;
using Orleans;
using Orleans.Providers;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.Runtime;
using Orleans.Transactions.Abstractions;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

public class RavenDbTransactionalStateHostingTests
{
    [Fact]
    public void AddRavenDbTransactionalStateStorageAsDefault_RegistersTheDefaultFactory()
    {
        using var documentStore = new DocumentStore();
        using var host = new HostBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering().AddRavenDbTransactionalStateStorageAsDefault(options => options.DocumentStore = documentStore))
            .Build();

        // Orleans asks for the unnamed factory when a transactional state names no storage.
        var factory = host.Services.GetRequiredService<ITransactionalStateStorageFactory>();

        Assert.IsType<RavenDbTransactionalStateStorageFactory>(factory);
        Assert.Same(factory, host.Services.GetRequiredKeyedService<ITransactionalStateStorageFactory>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME));
        Assert.Contains(host.Services.GetServices<ILifecycleParticipant<ISiloLifecycle>>(), participant => ReferenceEquals(participant, factory));
    }

    [Fact]
    public void AddRavenDbTransactionalStateStorage_RegistersANamedFactoryWithItsOwnOptions()
    {
        using var documentStore = new DocumentStore();
        using var host = new HostBuilder()
            .UseOrleans(silo => silo.UseLocalhostClustering().AddRavenDbTransactionalStateStorage("ravendb", options => options.DocumentStore = documentStore))
            .Build();

        var options = host.Services.GetRequiredService<IOptionsMonitor<RavenDbTransactionalStateOptions>>().Get("ravendb");

        Assert.IsType<RavenDbTransactionalStateStorageFactory>(host.Services.GetRequiredKeyedService<ITransactionalStateStorageFactory>("ravendb"));
        Assert.Same(documentStore, options.DocumentStore);
        Assert.True(options.UseClusterWideTransactions);
        Assert.Null(host.Services.GetService<ITransactionalStateStorageFactory>());
    }

    [Fact]
    public async Task Initialize_CreatesTheDatabaseOfDatabaseName_AndKeepsTheGivenStoreOpen()
    {
        var databaseName = $"tx-hosting-{Guid.NewGuid():N}";
        using var documentStore = new DocumentStore { Urls = [RavenDbFixture.ServerUrl.AbsoluteUri] }.Initialize();
        try
        {
            using (var host = new HostBuilder()
                .UseOrleans(silo => silo.UseLocalhostClustering().AddRavenDbTransactionalStateStorageAsDefault(options =>
                {
                    options.DocumentStore = documentStore;
                    options.DatabaseName = databaseName;
                }))
                .Build())
            {
                var factory = (RavenDbTransactionalStateStorageFactory)host.Services.GetRequiredService<ITransactionalStateStorageFactory>();

                await factory.Initialize(TestContext.Current.CancellationToken);
            }

            // Disposing the host disposed the factory, which must not dispose a store it didn't create.
            var record = await documentStore.Maintenance.Server.SendAsync(
                new GetDatabaseRecordOperation(databaseName), TestContext.Current.CancellationToken);
            Assert.NotNull(record);
        }
        finally
        {
            await documentStore.Maintenance.Server.SendAsync(new DeleteDatabasesOperation(databaseName, hardDelete: true), TestContext.Current.CancellationToken);
        }
    }

    // The validator treats an empty DatabaseName as not set, so the factory must use the store's database too.
    [Fact]
    public async Task Initialize_WithAnEmptyDatabaseName_UsesTheDatabaseOfTheGivenStore()
    {
        var databaseName = $"tx-hosting-{Guid.NewGuid():N}";
        using var documentStore = new DocumentStore { Urls = [RavenDbFixture.ServerUrl.AbsoluteUri], Database = databaseName }.Initialize();
        try
        {
            using var host = new HostBuilder()
                .UseOrleans(silo => silo.UseLocalhostClustering().AddRavenDbTransactionalStateStorageAsDefault(options =>
                {
                    options.DocumentStore = documentStore;
                    options.DatabaseName = "";
                }))
                .Build();
            var factory = (RavenDbTransactionalStateStorageFactory)host.Services.GetRequiredService<ITransactionalStateStorageFactory>();

            await factory.Initialize(TestContext.Current.CancellationToken);

            var record = await documentStore.Maintenance.Server.SendAsync(
                new GetDatabaseRecordOperation(databaseName), TestContext.Current.CancellationToken);
            Assert.NotNull(record);
        }
        finally
        {
            await documentStore.Maintenance.Server.SendAsync(new DeleteDatabasesOperation(databaseName, hardDelete: true), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void StorageConstructor_RejectsNullArguments()
    {
        using var documentStore = new DocumentStore();
        var grainId = GrainId.Create("test", "null-arguments");
        var json = JsonSerializer.Create();
        var logger = NullLogger.Instance;

        Assert.Equal("documentStore", Assert.Throws<ArgumentNullException>(() =>
            new RavenDbTransactionalStateStorage<object>(null!, "db", "id", grainId, true, json, logger)).ParamName);
        Assert.Equal("databaseName", Assert.Throws<ArgumentNullException>(() =>
            new RavenDbTransactionalStateStorage<object>(documentStore, null!, "id", grainId, true, json, logger)).ParamName);
        Assert.Equal("documentId", Assert.Throws<ArgumentNullException>(() =>
            new RavenDbTransactionalStateStorage<object>(documentStore, "db", null!, grainId, true, json, logger)).ParamName);
        Assert.Equal("orleansJson", Assert.Throws<ArgumentNullException>(() =>
            new RavenDbTransactionalStateStorage<object>(documentStore, "db", "id", grainId, true, null!, logger)).ParamName);
        Assert.Equal("logger", Assert.Throws<ArgumentNullException>(() =>
            new RavenDbTransactionalStateStorage<object>(documentStore, "db", "id", grainId, true, json, null!)).ParamName);
    }

    [Fact]
    public void Validator_AcceptsADocumentStoreWithADefaultDatabase()
    {
        using var documentStore = new DocumentStore { Database = "Transactions" };
        var validator = new RavenDbOptionsValidator<RavenDbTransactionalStateOptions>(new RavenDbTransactionalStateOptions { DocumentStore = documentStore }, "ravendb");

        validator.ValidateConfiguration();
    }

    [Fact]
    public void Validator_RequiresADatabaseWithADocumentStore()
    {
        using var documentStore = new DocumentStore();
        var validator = new RavenDbOptionsValidator<RavenDbTransactionalStateOptions>(new RavenDbTransactionalStateOptions { DocumentStore = documentStore }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.DatabaseName), exception.Message);
    }

    [Fact]
    public void Validator_RequiresDatabaseNameWithoutADocumentStore()
    {
        var validator = new RavenDbOptionsValidator<RavenDbTransactionalStateOptions>(new RavenDbTransactionalStateOptions { Urls = ["http://127.0.0.1:1"] }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.DatabaseName), exception.Message);
    }

    [Fact]
    public void Validator_RequiresUrlsWithoutADocumentStore()
    {
        var validator = new RavenDbOptionsValidator<RavenDbTransactionalStateOptions>(new RavenDbTransactionalStateOptions { DatabaseName = "Transactions" }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.Urls), exception.Message);
    }
}
