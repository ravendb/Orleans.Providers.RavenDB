using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.GrainReferences;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using Orleans.Transactions.Abstractions;
using Orleans.Transactions.TestKit.xUnit;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Json.Serialization.NewtonsoftJson;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Orleans' transactional state storage conformance tests (Orleans.Transactions.TestKit), run against
/// <see cref="RavenDbTransactionalStateStorage{TState}"/> on the embedded RavenDB server, in cluster-wide mode (the default).
/// </summary>
public class RavenDbTransactionalStateStorageTests
    : TransactionalStateStorageTestRunnerxUnit<RavenDbTransactionalStateStorageTests.TestState>,
      IClassFixture<RavenDbTransactionalStateStorageTests.Fixture>
{
    public RavenDbTransactionalStateStorageTests(Fixture fixture, ITestOutputHelper testOutput)
        : this(fixture, testOutput, useClusterWideTransactions: true)
    {
    }

    protected RavenDbTransactionalStateStorageTests(Fixture fixture, ITestOutputHelper testOutput, bool useClusterWideTransactions)
        : base(
            () => CreateStorage(fixture, useClusterWideTransactions),
            seed => new TestState { State = seed },
            fixture.GrainFactory,
            testOutput)
    {
    }

    public class Fixture : RavenDbFixture
    {
        /// <summary>
        /// A store on the test database that serializes like the provider: transaction participants hold grain
        /// references, which need Orleans' JSON converters.
        /// </summary>
        public IDocumentStore TransactionsStore { get; private set; } = null!;

        protected override void ConfigureTestCluster(TestClusterBuilder builder)
        {
            // The runner needs a grain factory only to create grain references for transaction participants.
            builder.Options.InitialSilosCount = 1;
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            var services = HostedCluster.ServiceProvider;
            var settings = OrleansJsonSerializerSettings.GetDefaultSerializerSettings(services);
            var serialization = new NewtonsoftJsonSerializationConventions();
            serialization.CustomizeJsonSerializer += serializer =>
            {
                foreach (var converter in settings.Converters)
                {
                    serializer.Converters.Add(converter is GrainReferenceJsonConverter
                        ? new NullSafeGrainReferenceJsonConverter(services.GetRequiredService<GrainReferenceActivator>())
                        : converter);
                }
            };
            TransactionsStore = new DocumentStore
            {
                Urls = [ServerUrl.AbsoluteUri],
                Database = TestDatabaseName,
                Conventions = new DocumentConventions { Serialization = serialization }
            }.Initialize();
        }

        public override ValueTask DisposeAsync()
        {
            TransactionsStore?.Dispose();
            return base.DisposeAsync();
        }
    }

    public class TestState : IEquatable<TestState>
    {
        public int State { get; set; }

        public string? Payload { get; set; }

        public bool Equals(TestState? other) => other is not null && State == other.State && Payload == other.Payload;

        public override bool Equals(object? obj) => Equals(obj as TestState);

        public override int GetHashCode() => HashCode.Combine(State, Payload);
    }

    // Every call gets its own document, so the runner's tests never see each other's state.
    private static Task<ITransactionalStateStorage<TestState>> CreateStorage(Fixture fixture, bool useClusterWideTransactions)
    {
        var grainId = GrainId.Create("test", Guid.NewGuid().ToString("N"));
        ITransactionalStateStorage<TestState> storage = new RavenDbTransactionalStateStorage<TestState>(
            fixture.TransactionsStore,
            $"TransactionalStates/test/state/{grainId.Key}",
            grainId,
            useClusterWideTransactions,
            NullLogger.Instance);
        return Task.FromResult(storage);
    }
}

/// <summary>
/// The same conformance tests in single-node mode (the opt-in).
/// </summary>
public class RavenDbTransactionalStateStorageSingleNodeTests(RavenDbTransactionalStateStorageTests.Fixture fixture, ITestOutputHelper testOutput)
    : RavenDbTransactionalStateStorageTests(fixture, testOutput, useClusterWideTransactions: false);
