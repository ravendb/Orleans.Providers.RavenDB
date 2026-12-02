using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Orleans;
using Orleans.Clustering.TestKit;
using Orleans.Configuration;
using Orleans.Messaging;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.Membership;
using Orleans.Runtime;
using Raven.Client.Documents;
using TestExtensions;
using UnitTests;
using UnitTests.Infrastructure;
using UnitTests.MembershipTests;
using Xunit;

[TestCategory("Membership")]
public class RavenDbMembershipTableTests : MembershipTableTestsBase, IClassFixture<RavenDbFixture>
{
    private static string MembershipTableTestsDatabase = "OrleansMembershipTableTests-" + Guid.NewGuid();
    private RavenDbMembershipTable _membershipTable;
    private readonly RavenDbFixture _ravenDbFixture;
    private readonly ConcurrentDictionary<string, string> _conformanceServiceIds = new();

    public RavenDbMembershipTableTests(ConnectionStringFixture fixture, RavenDbFixture ravenDbFixture, TestEnvironmentFixture clusterFixture)
        : base(fixture, clusterFixture, new LoggerFilterOptions())
    {
        _ravenDbFixture = ravenDbFixture;
    }

    protected override IGatewayListProvider CreateGatewayListProvider(ILogger logger)
    {
        return new RavenDbGatewayListProvider(Options.Create(MembershipOptions), NullLogger<RavenDbGatewayListProvider>.Instance);
    }

    protected override IMembershipTable CreateMembershipTable(ILogger logger)
    {
        MembershipOptions = new RavenDbMembershipOptions
        {
            Urls = new[] { RavenDbFixture.ServerUrl.AbsoluteUri },
            DatabaseName = MembershipTableTestsDatabase,
            ClusterId = clusterId,
            WaitForIndexesAfterSaveChanges = true
        };

        _membershipTable = new RavenDbMembershipTable(MembershipOptions, NullLogger<RavenDbMembershipTable>.Instance);
        return _membershipTable;
    }

    // The conformance suite creates many tables, one per scenario cluster, so they share the fixture's document store.
    protected override IMembershipTable CreateMembershipTable(ILogger logger, IOptions<ClusterOptions> clusterOptions)
    {
        _conformanceServiceIds[clusterOptions.Value.ClusterId] = clusterOptions.Value.ServiceId;

        var options = new RavenDbMembershipOptions
        {
            DocumentStore = _ravenDbFixture.DocumentStore,
            DatabaseName = _ravenDbFixture.TestDatabaseName,
            ServiceId = clusterOptions.Value.ServiceId,
            ClusterId = clusterOptions.Value.ClusterId,
            WaitForIndexesAfterSaveChanges = true
        };

        return new RavenDbMembershipTable(options, NullLogger<RavenDbMembershipTable>.Instance);
    }

    protected override MembershipTableTestFixture CreateConformanceFixture()
        => CreateConformanceFixture(IsConformanceClusterDeletedAsync);

    // Reads RavenDB directly, not through the provider: the cluster is deleted when neither its table version
    // document nor any of its membership entries exist.
    private async ValueTask<bool> IsConformanceClusterDeletedAsync(string clusterId, CancellationToken cancellationToken)
    {
        var serviceId = _conformanceServiceIds[clusterId];
        using var session = _ravenDbFixture.DocumentStore.OpenAsyncSession();

        if (await session.Advanced.ExistsAsync($"TableVersion/{serviceId}/{clusterId}", cancellationToken))
            return false;

        var hasEntries = await session.Query<MembershipEntryDocument>()
            .Customize(x => x.WaitForNonStaleResults())
            .Where(e => e.ServiceId == serviceId && e.ClusterId == clusterId)
            .AnyAsync(cancellationToken);

        return hasEntries == false;
    }

    public RavenDbMembershipOptions MembershipOptions { get; set; }

    protected override Task<string> GetConnectionString()
    {
        return Task.FromResult(RavenDbFixture.ServerUrl.AbsoluteUri);
    }


    [Fact]
    public async Task Test_CleanupDefunctSiloEntries()
    {
        await MembershipTable_CleanupDefunctSiloEntries();
    }

    [Fact]
    public async Task Test_GetGateways()
    {
        await MembershipTable_GetGateways();
    }

    [Fact]
    public async Task Test_ReadAll_EmptyTable()
    {
        await MembershipTable_ReadAll_EmptyTable();
    }

    [Fact]
    public async Task Test_InsertRow()
    {
        await MembershipTable_InsertRow();
    }

    [Fact]
    public async Task Test_ReadRow_Insert_Read()
    {
        await MembershipTable_ReadRow_Insert_Read();
    }

    [Fact]
    public async Task Test_ReadAll_Insert_ReadAll()
    {
        await MembershipTable_ReadAll_Insert_ReadAll();
    }

    [Fact]
    public async Task Test_UpdateRow()
    {
        await MembershipTable_UpdateRow();
    }

    [Fact]
    public async Task Test_UpdateRowInParallel()
    {
        await MembershipTable_UpdateRowInParallel();
    }

    [Fact]
    public async Task Test_UpdateIAmAlive()
    {
        await MembershipTable_UpdateIAmAlive();
    }

    [Fact]
    public void Test_DeleteMembershipTableEntries_AwaitsQueryInsteadOfBlocking()
    {
        // The tokenless DeleteMembershipTableEntries only forwards here, so the query lives in the Async version.
        var method = typeof(RavenDbMembershipTable).GetMethod(nameof(RavenDbMembershipTable.DeleteMembershipTableEntriesAsync));
        Assert.NotNull(method);

        var stateMachine = method!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.NotNull(stateMachine);

        // Blocking on Task.Result leaves no awaiter for the query in the generated state machine,
        // so its presence is a direct, deterministic signal that the query is awaited. Asserting
        // this by reflection rather than by timing avoids a test that depends on a deadlock
        // actually occurring, which is scheduler-dependent and would be flaky.
        var awaitsQuery = stateMachine!
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(field => field.FieldType == typeof(TaskAwaiter<List<MembershipEntryDocument>>));

        Assert.True(awaitsQuery,
            "DeleteMembershipTableEntries must await the membership query. Blocking on Task.Result "
            + "occupies an Orleans scheduler thread for the duration of a network round trip and can deadlock the silo.");
    }

    [Fact]
    public async Task CleanupDefunctSiloEntries_KeepsDeadRowWithRecentHeartbeat()
    {
        // Heartbeats are stored outside the silo document, so cleanup must count them: a Dead silo whose document was
        // written long ago but whose latest heartbeat is recent is not old enough to remove.
        var cancellationToken = TestContext.Current.CancellationToken;
        var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
        {
            DocumentStore = _ravenDbFixture.DocumentStore,
            DatabaseName = _ravenDbFixture.TestDatabaseName,
            ClusterId = "cleanup-heartbeat-" + Guid.NewGuid().ToString("N"),
            WaitForIndexesAfterSaveChanges = true
        }, NullLogger<RavenDbMembershipTable>.Instance);
        await table.InitializeMembershipTableAsync(true, cancellationToken);

        var now = DateTime.UtcNow;
        var dead = new MembershipEntry
        {
            SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 30500), 1),
            SiloName = "dead-silo",
            HostName = "localhost",
            Status = SiloStatus.Dead,
            StartTime = now.AddHours(-3),
            IAmAliveTime = now.AddHours(-3)
        };
        Assert.True(await table.InsertRowAsync(dead, (await table.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));
        await table.UpdateIAmAliveAsync(new MembershipEntry { SiloAddress = dead.SiloAddress, IAmAliveTime = now.AddMinutes(-5) }, cancellationToken);

        // The document's times are before this cutoff, but the latest heartbeat isn't.
        await table.CleanupDefunctSiloEntriesAsync(now.AddHours(-1), cancellationToken);
        Assert.Single((await table.ReadAllAsync(cancellationToken)).Members);

        // Everything is before this cutoff.
        await table.CleanupDefunctSiloEntriesAsync(now, cancellationToken);
        Assert.Empty((await table.ReadAllAsync(cancellationToken)).Members);
    }

    [Fact]
    public async Task DeleteMembershipTableEntries_KeepsOtherServiceWithSameClusterId()
    {
        // Two services share one database and one ClusterId. Deleting the cluster in one service must not touch the other.
        var cancellationToken = TestContext.Current.CancellationToken;
        var clusterId = "shared-cluster-" + Guid.NewGuid().ToString("N");

        async Task<RavenDbMembershipTable> CreateTableWithOneSilo(string serviceId, int port)
        {
            var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
            {
                DocumentStore = _ravenDbFixture.DocumentStore,
                DatabaseName = _ravenDbFixture.TestDatabaseName,
                ClusterId = clusterId,
                ServiceId = serviceId,
                WaitForIndexesAfterSaveChanges = true
            }, NullLogger<RavenDbMembershipTable>.Instance);
            await table.InitializeMembershipTableAsync(true, cancellationToken);

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, port), 1),
                SiloName = serviceId,
                HostName = "localhost",
                Status = SiloStatus.Active,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };
            Assert.True(await table.InsertRowAsync(entry, (await table.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));
            return table;
        }

        var serviceA = await CreateTableWithOneSilo("service-a", 30601);
        var serviceB = await CreateTableWithOneSilo("service-b", 30602);

        await serviceA.DeleteMembershipTableEntriesAsync(clusterId, cancellationToken);

        Assert.Empty((await serviceA.ReadAllAsync(cancellationToken)).Members);
        Assert.Single((await serviceB.ReadAllAsync(cancellationToken)).Members);
    }

    [Fact]
    public async Task GetGateways_WithServiceId_ReturnsOnlyThatServicesGateways()
    {
        // Two services share one database and one ClusterId. A client that sets a ServiceId gets only that service's
        // gateways; a client without one keeps the ClusterId-only behavior.
        var cancellationToken = TestContext.Current.CancellationToken;
        var clusterId = "shared-gateways-" + Guid.NewGuid().ToString("N");

        async Task InsertGateway(string serviceId, int port)
        {
            var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
            {
                DocumentStore = _ravenDbFixture.DocumentStore,
                DatabaseName = _ravenDbFixture.TestDatabaseName,
                ClusterId = clusterId,
                ServiceId = serviceId,
                WaitForIndexesAfterSaveChanges = true
            }, NullLogger<RavenDbMembershipTable>.Instance);
            await table.InitializeMembershipTableAsync(true, cancellationToken);

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, port), 1),
                SiloName = serviceId,
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = port + 1000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };
            Assert.True(await table.InsertRowAsync(entry, (await table.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));
        }

        async Task<IList<Uri>> GetGateways(string? serviceId)
        {
            var provider = new RavenDbGatewayListProvider(Options.Create(new RavenDbMembershipOptions
            {
                DocumentStore = _ravenDbFixture.DocumentStore,
                DatabaseName = _ravenDbFixture.TestDatabaseName,
                ClusterId = clusterId,
                ServiceId = serviceId
            }), NullLogger<RavenDbGatewayListProvider>.Instance);
            await provider.InitializeGatewayListProviderAsync(cancellationToken);
            return await provider.GetGatewaysAsync(cancellationToken);
        }

        await InsertGateway("service-a", 30701);
        await InsertGateway("service-b", 30702);

        var serviceAGateways = await GetGateways("service-a");
        Assert.Equal(31701, Assert.Single(serviceAGateways).Port);

        // Without a ServiceId the client sees both services, as before.
        Assert.Equal(2, (await GetGateways(null)).Count);
    }

    [Fact]
    public async Task InsertRowAndUpdateRow_WithWrongTableEtag_ReturnFalse()
    {
        // Orleans requires InsertRow and UpdateRow to fail when TableVersion.VersionEtag isn't the table's current ETag,
        // even if the version number is the right next one.
        var cancellationToken = TestContext.Current.CancellationToken;
        var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
        {
            DocumentStore = _ravenDbFixture.DocumentStore,
            DatabaseName = _ravenDbFixture.TestDatabaseName,
            ClusterId = "table-etag-" + Guid.NewGuid().ToString("N"),
            WaitForIndexesAfterSaveChanges = true
        }, NullLogger<RavenDbMembershipTable>.Instance);
        await table.InitializeMembershipTableAsync(true, cancellationToken);

        MembershipEntry CreateEntry(int port) => new()
        {
            SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, port), 1),
            SiloName = "silo-" + port,
            HostName = "localhost",
            Status = SiloStatus.Joining,
            StartTime = DateTime.UtcNow,
            IAmAliveTime = DateTime.UtcNow
        };

        var empty = await table.ReadAllAsync(cancellationToken);
        Assert.False(await table.InsertRowAsync(CreateEntry(30801), new TableVersion(empty.Version.Version + 1, "wrong-etag"), cancellationToken));
        Assert.Empty((await table.ReadAllAsync(cancellationToken)).Members);

        Assert.True(await table.InsertRowAsync(CreateEntry(30801), empty.Version.Next(), cancellationToken));
        var afterInsert = await table.ReadAllAsync(cancellationToken);
        var (row, rowEtag) = Assert.Single(afterInsert.Members);

        Assert.False(await table.InsertRowAsync(CreateEntry(30802), new TableVersion(afterInsert.Version.Version + 1, "wrong-etag"), cancellationToken));

        row.Status = SiloStatus.Active;
        Assert.False(await table.UpdateRowAsync(row, rowEtag, new TableVersion(afterInsert.Version.Version + 1, "wrong-etag"), cancellationToken));

        var unchanged = await table.ReadAllAsync(cancellationToken);
        Assert.Equal(afterInsert.Version, unchanged.Version);
        Assert.Equal(SiloStatus.Joining, Assert.Single(unchanged.Members).Item1.Status);
    }
}