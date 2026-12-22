using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.Runtime;
using Orleans.Serialization;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.CompareExchange;
using Raven.Client.Exceptions.Database;
using Tester.Directories;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Runs Orleans' grain directory contract tests against <see cref="RavenDbGrainDirectory"/>, plus RavenDB-specific cases.
/// </summary>
public class RavenDbGrainDirectoryTests(ITestOutputHelper testOutput, RavenDbGrainDirectoryFixture fixture)
    : GrainDirectoryTests<RavenDbGrainDirectory>(testOutput), IClassFixture<RavenDbGrainDirectoryFixture>
{
    private const int ConcurrentCallers = 50;

    private readonly string _clusterId = Guid.NewGuid().ToString("N");

    protected override RavenDbGrainDirectory CreateGrainDirectory() => CreateGrainDirectory(_clusterId);

    private RavenDbGrainDirectory CreateGrainDirectory(string clusterId)
    {
        var directory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions
            {
                DocumentStore = fixture.DocumentStore,
                DatabaseName = fixture.DocumentStore.Database
            },
            Options.Create(new ClusterOptions { ClusterId = clusterId, ServiceId = "test-service" }),
            loggerFactory.CreateLogger<RavenDbGrainDirectory>());
        directory.Initialize(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return directory;
    }

    private static GrainAddress NewAddress(GrainId grainId) => new()
    {
        ActivationId = ActivationId.NewId(),
        GrainId = grainId,
        SiloAddress = SiloAddress.FromParsableString("10.0.23.12:1000@5678"),
        MembershipVersion = new MembershipVersion(51)
    };

    private static GrainId NewGrainId(string prefix) => GrainId.Parse($"user/{prefix}_{Guid.NewGuid():N}");

    [Fact]
    public async Task ConcurrentRegister_ExactlyOneActivationWins()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grainId = NewGrainId("concurrent");
        var candidates = Enumerable.Range(0, ConcurrentCallers).Select(_ => NewAddress(grainId)).ToArray();

        var results = await Task.WhenAll(candidates.Select(candidate => GrainDirectory.Register(candidate, null, cancellationToken)));

        var winner = await GrainDirectory.Lookup(grainId, cancellationToken);
        Assert.NotNull(winner);
        Assert.Contains(winner, candidates);
        Assert.All(results, result => Assert.Equal(winner, result));
    }

    [Fact]
    public async Task ConcurrentReplace_ExactlyOneActivationWins()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grainId = NewGrainId("replace");
        var initial = NewAddress(grainId);
        Assert.Equal(initial, await GrainDirectory.Register(initial, null, cancellationToken));
        var candidates = Enumerable.Range(0, ConcurrentCallers).Select(_ => NewAddress(grainId)).ToArray();

        var results = await Task.WhenAll(candidates.Select(candidate => GrainDirectory.Register(candidate, initial, cancellationToken)));

        var winner = await GrainDirectory.Lookup(grainId, cancellationToken);
        Assert.NotNull(winner);
        Assert.Contains(winner, candidates);
        Assert.All(results, result => Assert.Equal(winner, result));
    }

    [Fact]
    public async Task GrainIdsDifferingOnlyInCase_AreSeparateEntries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");
        var lower = NewAddress(GrainId.Parse($"user/case_{suffix}"));
        var upper = NewAddress(GrainId.Parse($"user/CASE_{suffix.ToUpperInvariant()}"));

        Assert.Equal(lower, await GrainDirectory.Register(lower, null, cancellationToken));
        Assert.Equal(upper, await GrainDirectory.Register(upper, null, cancellationToken));

        Assert.Equal(lower, await GrainDirectory.Lookup(lower.GrainId, cancellationToken));
        Assert.Equal(upper, await GrainDirectory.Lookup(upper.GrainId, cancellationToken));
    }

    [Fact]
    public async Task LongGrainId_CanBeRegistered()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var address = NewAddress(NewGrainId(new string('x', 1000)));

        Assert.Equal(address, await GrainDirectory.Register(address, null, cancellationToken));
        Assert.Equal(address, await GrainDirectory.Lookup(address.GrainId, cancellationToken));
    }

    [Fact]
    public async Task SameGrainIdInAnotherCluster_IsSeparateEntry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        IGrainDirectory otherClusterDirectory = CreateGrainDirectory(Guid.NewGuid().ToString("N"));
        var grainId = NewGrainId("cluster");
        var address = NewAddress(grainId);
        var otherClusterAddress = NewAddress(grainId);

        Assert.Equal(address, await GrainDirectory.Register(address, null, cancellationToken));
        Assert.Equal(otherClusterAddress, await otherClusterDirectory.Register(otherClusterAddress, null, cancellationToken));

        Assert.Equal(address, await GrainDirectory.Lookup(grainId, cancellationToken));
        Assert.Equal(otherClusterAddress, await otherClusterDirectory.Lookup(grainId, cancellationToken));
    }

    [Fact]
    public async Task DocumentStoreWithAnotherDefaultDatabase_UsesDatabaseName()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var sharedStore = new DocumentStore
        {
            Urls = fixture.DocumentStore.Urls,
            Database = $"other-{Guid.NewGuid():N}"
        }.Initialize();
        using var sharedStoreDirectory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions
            {
                DocumentStore = sharedStore,
                DatabaseName = fixture.DocumentStore.Database,
                EnsureDatabaseExists = false
            },
            Options.Create(new ClusterOptions { ClusterId = _clusterId, ServiceId = "test-service" }),
            loggerFactory.CreateLogger<RavenDbGrainDirectory>());
        await sharedStoreDirectory.Initialize(cancellationToken);
        var address = NewAddress(NewGrainId("database"));

        Assert.Equal(address, await sharedStoreDirectory.Register(address, null, cancellationToken));

        Assert.Equal(address, await GrainDirectory.Lookup(address.GrainId, cancellationToken));
    }

    // The validator treats an empty DatabaseName as not set, so the directory must use the store's database too.
    [Fact]
    public async Task EmptyDatabaseName_UsesTheDatabaseOfTheGivenStore()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var storeDirectory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions
            {
                DocumentStore = fixture.DocumentStore,
                DatabaseName = "",
                EnsureDatabaseExists = false
            },
            Options.Create(new ClusterOptions { ClusterId = _clusterId, ServiceId = "test-service" }),
            loggerFactory.CreateLogger<RavenDbGrainDirectory>());
        await storeDirectory.Initialize(cancellationToken);
        var address = NewAddress(NewGrainId("empty-database-name"));

        Assert.Equal(address, await storeDirectory.Register(address, null, cancellationToken));

        Assert.Equal(address, await GrainDirectory.Lookup(address.GrainId, cancellationToken));
    }

    [Fact]
    public async Task PreviousEntryChangedDuringRegister_IsReplaced()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grainId = NewGrainId("changed");
        var previous = NewAddress(grainId);
        var address = NewAddress(grainId);
        Assert.Equal(previous, await GrainDirectory.Register(previous, null, cancellationToken));
        // Registering the same activation again gives its entry a new index, so an index taken before that is stale.
        using var store = CreateStoreWithHook(() =>
        {
            GrainDirectory.Unregister(previous, cancellationToken).GetAwaiter().GetResult();
            GrainDirectory.Register(previous, null, cancellationToken).GetAwaiter().GetResult();
        });
        using var directory = await CreateGrainDirectoryAsync(store, cancellationToken);

        Assert.Equal(address, await directory.Register(address, previous, cancellationToken));

        Assert.Equal(address, await GrainDirectory.Lookup(grainId, cancellationToken));
    }

    [Fact]
    public async Task PreviousEntryRemovedDuringRegister_RegistersTheNewActivation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grainId = NewGrainId("removed");
        var previous = NewAddress(grainId);
        var address = NewAddress(grainId);
        Assert.Equal(previous, await GrainDirectory.Register(previous, null, cancellationToken));
        using var store = CreateStoreWithHook(
            () => GrainDirectory.Unregister(previous, cancellationToken).GetAwaiter().GetResult());
        using var directory = await CreateGrainDirectoryAsync(store, cancellationToken);

        Assert.Equal(address, await directory.Register(address, previous, cancellationToken));

        Assert.Equal(address, await GrainDirectory.Lookup(grainId, cancellationToken));
    }

    // Runs the action once, right after the store's first compare-exchange request.
    private IDocumentStore CreateStoreWithHook(Action afterFirstRequest)
    {
        var store = new DocumentStore
        {
            Urls = fixture.DocumentStore.Urls,
            Database = fixture.DocumentStore.Database
        };
        var called = false;
        store.OnSucceedRequest += (_, args) =>
        {
            if (called || args.Url.Contains("/cmpxchg", StringComparison.Ordinal) == false)
                return;

            called = true;
            afterFirstRequest();
        };
        return store.Initialize();
    }

    private async Task<RavenDbGrainDirectory> CreateGrainDirectoryAsync(IDocumentStore store, CancellationToken cancellationToken)
    {
        var directory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions { DocumentStore = store, EnsureDatabaseExists = false },
            Options.Create(new ClusterOptions { ClusterId = _clusterId, ServiceId = "test-service" }),
            loggerFactory.CreateLogger<RavenDbGrainDirectory>());
        await directory.Initialize(cancellationToken);
        return directory;
    }

    [Fact]
    public async Task Lookup_ReturnsEveryFieldOfTheRegisteredAddress()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var address = NewAddress(NewGrainId("fields"));
        await GrainDirectory.Register(address, null, cancellationToken);

        var found = await GrainDirectory.Lookup(address.GrainId, cancellationToken);

        // GrainAddress.Equals ignores the membership version, so compare it on its own.
        Assert.NotNull(found);
        Assert.Equal(address.GrainId, found.GrainId);
        Assert.Equal(address.SiloAddress, found.SiloAddress);
        Assert.Equal(address.ActivationId, found.ActivationId);
        Assert.Equal(address.MembershipVersion, found.MembershipVersion);
    }

    [Fact]
    public async Task RegisterAfterUnregister_RegistersTheNewActivation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grainId = NewGrainId("again");
        var first = NewAddress(grainId);
        var second = NewAddress(grainId);
        await GrainDirectory.Register(first, null, cancellationToken);
        await GrainDirectory.Unregister(first, cancellationToken);

        Assert.Equal(second, await GrainDirectory.Register(second, null, cancellationToken));

        Assert.Equal(second, await GrainDirectory.Lookup(grainId, cancellationToken));
    }

    [Fact]
    public async Task Register_StoresTheEntryUnderTheHashedKey()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var address = NewAddress(GrainId.Parse("user/pinned"));
        await GrainDirectory.Register(address, null, cancellationToken);

        // The key format is stored data: changing it would orphan the entries of running clusters.
        // SHA-256 of "user/pinned", in lower-case hex.
        var key = $"{_clusterId}/directory/b2a0ad159391b97c512cc8f9400aa8c9241c296e7ae3ca833d2aae2f0b7e60b7";
        var stored = await fixture.DocumentStore.Operations.SendAsync(
            new GetCompareExchangeValueOperation<object>(key),
            token: cancellationToken);

        Assert.NotNull(stored);
    }

    [Fact]
    public async Task RavenDbErrors_AreWrappedInOrleansException()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var missingDatabaseDirectory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions
            {
                DocumentStore = fixture.DocumentStore,
                DatabaseName = $"missing-{Guid.NewGuid():N}",
                EnsureDatabaseExists = false
            },
            Options.Create(new ClusterOptions { ClusterId = _clusterId, ServiceId = "test-service" }),
            loggerFactory.CreateLogger<RavenDbGrainDirectory>());
        await missingDatabaseDirectory.Initialize(cancellationToken);
        IGrainDirectory directory = missingDatabaseDirectory;
        var address = NewAddress(NewGrainId("error"));

        var register = await Assert.ThrowsAsync<OrleansException>(() => directory.Register(address, null, cancellationToken));
        var unregister = await Assert.ThrowsAsync<OrleansException>(() => directory.Unregister(address, cancellationToken));
        var lookup = await Assert.ThrowsAsync<OrleansException>(() => directory.Lookup(address.GrainId, cancellationToken));

        // A directory error can be sent back to a remote caller, so Orleans' serializer must be able to copy it.
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        foreach (var error in new[] { register, unregister, lookup })
        {
            var copy = serializer.Deserialize<Exception>(serializer.SerializeToArray<Exception>(error));
            Assert.IsType<OrleansException>(copy);
            Assert.Contains(nameof(DatabaseDoesNotExistException), copy.InnerException?.Message);
        }
    }

    [Fact]
    public async Task CallsAfterDispose_ThrowObjectDisposedException()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateGrainDirectory(_clusterId);
        directory.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => directory.Lookup(NewGrainId("disposed"), cancellationToken));
    }
}
