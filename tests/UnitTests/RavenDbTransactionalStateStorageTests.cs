using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.TestingHost;
using Orleans.Transactions;
using Orleans.Transactions.Abstractions;
using Orleans.Transactions.TestKit.xUnit;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Exceptions.Database;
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
        var (storage, documentId) = CreateStorageWithId<TestState>(_fixture, _useClusterWideTransactions);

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

    // A grain's state can hold Orleans types too; the store's plain JSON loses a GrainId and can't write a GrainReference.
    [Fact]
    public async Task OrleansTypesInsideTheState_RoundTrip()
    {
        var owner = GrainId.Create("owner", "alice");
        var friend = (GrainReference)_fixture.GrainFactory.GetGrain<ICounterGrain>(7);
        var (storage, _) = CreateStorageWithId<StateWithOrleansTypes>(_fixture, _useClusterWideTransactions);

        var committed = new StateWithOrleansTypes { Owner = owner, Friend = friend };
        var pending = new StateWithOrleansTypes { Owner = owner, Friend = friend, Count = 2 };
        await storage.Store(null, new TransactionalStateMetaData(), [Pending(1, committed), Pending(2, pending)], commitUpTo: 1, abortAfter: null);
        var loaded = await storage.Load();

        Assert.Equal(owner, loaded.CommittedState.Owner);
        Assert.Equal(friend.GrainId, loaded.CommittedState.Friend?.GrainId);
        var loadedPending = loaded.PendingStates.Single().State;
        Assert.Equal(owner, loadedPending.Owner);
        Assert.Equal(friend.GrainId, loadedPending.Friend?.GrainId);
        Assert.Equal(2, loadedPending.Count);

        static PendingTransactionState<StateWithOrleansTypes> Pending(long sequenceId, StateWithOrleansTypes state) => new()
        {
            SequenceId = sequenceId, TransactionId = $"t{sequenceId}", TimeStamp = DateTime.UtcNow, State = state
        };
    }

    // A list is written as a JSON array, not as a JSON object.
    [Fact]
    public async Task ListState_RoundTrips()
    {
        var (storage, _) = CreateStorageWithId<List<TestState>>(_fixture, _useClusterWideTransactions);
        List<TestState> committed = [new() { State = 1 }];
        List<TestState> pending = [new() { State = 1 }, new() { State = 2 }];

        await storage.Store(null, new TransactionalStateMetaData(), [Pending(1, committed), Pending(2, pending)], commitUpTo: 1, abortAfter: null);
        var loaded = await storage.Load();

        Assert.Equal(committed, loaded.CommittedState);
        Assert.Equal(pending, loaded.PendingStates.Single().State);

        static PendingTransactionState<List<TestState>> Pending(long sequenceId, List<TestState> state) => new()
        {
            SequenceId = sequenceId, TransactionId = $"t{sequenceId}", TimeStamp = DateTime.UtcNow, State = state
        };
    }

    // Another silo has its own document store, which doesn't know the index of the last committed store. The server delays
    // a read that carries an index until it has applied it, so that index must cover the committed store.
    [Fact]
    public async Task LoadFromAnotherSilo_SendsAnIndexNewerThanTheCommittedStore()
    {
        Assert.SkipUnless(_useClusterWideTransactions, "Only a cluster-wide load sends an index.");

        var (storage, documentId) = CreateStorageWithId<TestState>(_fixture, _useClusterWideTransactions);
        await storage.Store(null, new TransactionalStateMetaData(), null, null, null);
        using var session = _fixture.DocumentStore.OpenAsyncSession(_fixture.TestDatabaseName);
        var committedIndex = session.Advanced.SessionInfo.LastClusterTransactionIndex;
        long? readIndex = null;
        using var otherStore = new DocumentStore { Urls = _fixture.DocumentStore.Urls };
        otherStore.OnSucceedRequest += (_, args) =>
        {
            if (args.Request.Method == HttpMethod.Get && args.Url.Contains("/docs?", StringComparison.Ordinal)
                && args.Request.Headers.TryGetValues(Constants.Headers.LastKnownClusterTransactionIndex, out var values))
                readIndex = long.Parse(values.Single());
        };
        otherStore.Initialize();
        var otherStorage = new RavenDbTransactionalStateStorage<TestState>(
            otherStore, _fixture.TestDatabaseName, documentId, GrainId.Create("test", "other-silo"),
            _useClusterWideTransactions, _fixture.OrleansJson, NullLogger.Instance);

        var loaded = await otherStorage.Load();

        Assert.NotNull(loaded.ETag);
        Assert.True(readIndex > committedIndex, $"read index {readIndex}, committed index {committedIndex}");
    }

    [Fact]
    public async Task StoreWithAStaleETag_ReportsTheStoredAndTheCallersETag()
    {
        var (storage, _) = CreateStorageWithId<TestState>(_fixture, _useClusterWideTransactions);
        var staleETag = await storage.Store(null, new TransactionalStateMetaData(), null, null, null);
        var storedETag = await storage.Store(staleETag, new TransactionalStateMetaData { TimeStamp = DateTime.UtcNow }, null, null, null);

        var error = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.Store(staleETag, new TransactionalStateMetaData(), null, null, null));

        Assert.Equal(storedETag, error.StoredEtag);
        Assert.Equal(staleETag, error.CurrentEtag);
    }

    // RavenDB errors arrive as OrleansException, with RavenDB's exception type and message in the inner exception.
    [Theory]
    [InlineData(false, nameof(DatabaseDoesNotExistException))]
    [InlineData(true, nameof(AggregateException))]
    public async Task RavenDbErrors_AreWrappedInOrleansException(bool serverIsDown, string expectedError)
    {
        using var unreachableStore = new DocumentStore { Urls = ["http://127.0.0.1:1"] }.Initialize();
        var grainId = GrainId.Create("test", Guid.NewGuid().ToString("N"));
        var storage = new RavenDbTransactionalStateStorage<TestState>(
            serverIsDown ? unreachableStore : _fixture.DocumentStore,
            $"missing-{Guid.NewGuid():N}",
            $"TransactionalStates/test/state/{grainId.Key}",
            grainId,
            _useClusterWideTransactions,
            _fixture.OrleansJson,
            NullLogger.Instance);

        var load = await Assert.ThrowsAsync<OrleansException>(storage.Load);
        var store = await Assert.ThrowsAsync<OrleansException>(() => storage.Store(null, new TransactionalStateMetaData(), null, null, null));

        Assert.Contains(expectedError, load.InnerException?.Message);
        Assert.Contains(expectedError, store.InnerException?.Message);
    }

    [Fact]
    public async Task LoadOfAStateOfAnotherType_IsWrappedInOrleansException()
    {
        var (listStorage, documentId) = CreateStorageWithId<List<TestState>>(_fixture, _useClusterWideTransactions);
        var prepared = new PendingTransactionState<List<TestState>> { SequenceId = 1, TransactionId = "t1", State = [new() { State = 1 }] };
        await listStorage.Store(null, new TransactionalStateMetaData(), [prepared], commitUpTo: 1, abortAfter: null);
        var storage = new RavenDbTransactionalStateStorage<TestState>(
            _fixture.DocumentStore,
            _fixture.TestDatabaseName,
            documentId,
            GrainId.Create("test", "another-type"),
            _useClusterWideTransactions,
            _fixture.OrleansJson,
            NullLogger.Instance);

        var error = await Assert.ThrowsAsync<OrleansException>(storage.Load);

        Assert.Contains(nameof(JsonSerializationException), error.InnerException?.Message);
    }

    public class StateWithOrleansTypes
    {
        public GrainId Owner { get; set; }

        public GrainReference? Friend { get; set; }

        public int Count { get; set; }
    }

    public class Fixture : RavenDbFixture
    {
        /// <summary>
        /// Orleans' JSON serializer with the factory's settings: the storage writes the states, the metadata and the
        /// participants with it.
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
            // The same settings as RavenDbTransactionalStateStorageFactory uses.
            var settings = TransactionalStateFactory.GetJsonSerializerSettings(HostedCluster.ServiceProvider);
            settings.TypeNameHandling = TypeNameHandling.Auto;
            OrleansJson = JsonSerializer.Create(settings);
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
        Task.FromResult(CreateStorageWithId<TestState>(fixture, useClusterWideTransactions).Storage);

    private static (ITransactionalStateStorage<TState> Storage, string DocumentId) CreateStorageWithId<TState>(Fixture fixture, bool useClusterWideTransactions)
        where TState : class, new()
    {
        var grainId = GrainId.Create("test", Guid.NewGuid().ToString("N"));
        var documentId = $"TransactionalStates/test/state/{grainId.Key}";
        var storage = new RavenDbTransactionalStateStorage<TState>(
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
