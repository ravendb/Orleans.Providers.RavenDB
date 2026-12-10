using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.Runtime;
using Orleans.TestingHost;
using Orleans.Transactions;
using Orleans.Transactions.Abstractions;
using Orleans.Transactions.TestKit.xUnit;
using UnitTests.Grains;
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
        _fixture = fixture;
        _useClusterWideTransactions = useClusterWideTransactions;
    }

    private readonly Fixture _fixture;
    private readonly bool _useClusterWideTransactions;

    // The TestKit's participants have no grain reference; real ones do, and Orleans' JSON must bring them back.
    [Fact]
    public async Task ParticipantsWithGrainReferences_RoundTrip()
    {
        var manager = new ParticipantId(
            "tm", (GrainReference)_fixture.GrainFactory.GetGrain<ICounterGrain>(1), ParticipantId.Role.Resource | ParticipantId.Role.Manager);
        var resource = new ParticipantId(
            "balance", (GrainReference)_fixture.GrainFactory.GetGrain<IInventoryGrain>("store-1"), ParticipantId.Role.Resource);
        var metadata = new TransactionalStateMetaData
        {
            TimeStamp = DateTime.UtcNow,
            CommitRecords = { [Guid.NewGuid()] = new CommitRecord { Timestamp = DateTime.UtcNow, WriteParticipants = [manager, resource] } }
        };
        var pending = new PendingTransactionState<TestState>
        {
            SequenceId = 1, TransactionId = "t1", TimeStamp = DateTime.UtcNow, TransactionManager = manager, State = new TestState { State = 7 }
        };
        var (storage, documentId) = CreateStorageWithId(_fixture, _useClusterWideTransactions);

        await storage.Store(null, metadata, [pending], null, null);
        var loaded = await storage.Load();

        var loadedManager = loaded.PendingStates.Single().TransactionManager;
        Assert.Equal(manager.Name, loadedManager.Name);
        Assert.Equal(manager.Reference.GrainId, loadedManager.Reference.GrainId);
        Assert.Equal(manager.SupportedRoles, loadedManager.SupportedRoles);
        Assert.Equal(
            [manager.Reference.GrainId, resource.Reference.GrainId],
            loaded.Metadata.CommitRecords.Values.Single().WriteParticipants.Select(p => p.Reference.GrainId));

        // Orleans' parts are stored as JSON objects, not as strings, so they stay readable in the database.
        using var http = new HttpClient();
        var json = await http.GetStringAsync(
            $"{RavenDbFixture.ServerUrl}databases/{_fixture.TestDatabaseName}/docs?id={Uri.EscapeDataString(documentId)}",
            TestContext.Current.CancellationToken);
        Assert.Contains("\"Metadata\":{", json);
        Assert.Contains("\"TransactionManager\":{", json);
    }

    public class Fixture : RavenDbFixture
    {
        /// <summary>
        /// Orleans' JSON serializer for transactions, which the storage uses for Orleans' own parts (metadata, participants).
        /// </summary>
        public JsonSerializer OrleansJson { get; private set; } = null!;

        protected override void ConfigureTestCluster(TestClusterBuilder builder)
        {
            // The runner needs a grain factory only to create grain references for transaction participants.
            builder.Options.InitialSilosCount = 1;
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            OrleansJson = JsonSerializer.Create(TransactionalStateFactory.GetJsonSerializerSettings(HostedCluster.ServiceProvider));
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
    private static Task<ITransactionalStateStorage<TestState>> CreateStorage(Fixture fixture, bool useClusterWideTransactions) =>
        Task.FromResult(CreateStorageWithId(fixture, useClusterWideTransactions).Storage);

    private static (ITransactionalStateStorage<TestState> Storage, string DocumentId) CreateStorageWithId(Fixture fixture, bool useClusterWideTransactions)
    {
        var grainId = GrainId.Create("test", Guid.NewGuid().ToString("N"));
        var documentId = $"TransactionalStates/test/state/{grainId.Key}";
        var storage = new RavenDbTransactionalStateStorage<TestState>(
            // A plain store with default conventions: the storage must not depend on the store's serialization settings.
            fixture.DocumentStore,
            fixture.TestDatabaseName,
            documentId,
            grainId,
            useClusterWideTransactions,
            fixture.OrleansJson,
            NullLogger.Instance);
        return (storage, documentId);
    }
}

/// <summary>
/// The same conformance tests in single-node mode (the opt-in).
/// </summary>
public class RavenDbTransactionalStateStorageSingleNodeTests(RavenDbTransactionalStateStorageTests.Fixture fixture, ITestOutputHelper testOutput)
    : RavenDbTransactionalStateStorageTests(fixture, testOutput, useClusterWideTransactions: false);
