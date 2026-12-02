using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;
using Orleans;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.Membership;
using UnitTests.Infrastructure;
using Xunit;
using System.Net;
using UnitTests.Grains;

namespace UnitTests
{
    public class BasicMembershipTests : IClassFixture<RavenDbMembershipFixture>
    {
        private readonly RavenDbMembershipFixture _fixture;

        public BasicMembershipTests(RavenDbMembershipFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task MembershipTable_ShouldInitialize()
        {
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("0");
            await grain.InitializeMembershipTable(true); // If no exception, initialization is successful
        }

        [Fact]
        public async Task MembershipTable_ShouldWriteAndReadEntry()
        {
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("1");

            var currentData = await grain.ReadAll();
            var nextVersion = currentData.Version.Next();

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12345), 0),
                SiloName = "TestSilo",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var inserted = await grain.InsertRow(entry, nextVersion);

            Assert.True(inserted);

            var result = await grain.ReadRow(entry.SiloAddress);

            Assert.NotNull(result);
            Assert.Single(result.Members);
            Assert.Equal(entry.SiloName, result.Members[0].Item1.SiloName);
        }

        [Fact]
        public async Task MembershipTable_ShouldCleanupDefunctEntries()
        {
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("2");

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12346), 0),
                SiloName = "DefunctSilo",
                HostName = "localhost",
                Status = SiloStatus.Dead,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow.AddDays(-2),
                IAmAliveTime = DateTime.UtcNow.AddDays(-1)
            };

            var tableVersion = (await grain.ReadAll()).Version.Next();
            Assert.True(await grain.InsertRow(entry, tableVersion));

            await grain.CleanupDefunctSiloEntries(DateTimeOffset.UtcNow.AddDays(-1));

            var result = await grain.ReadRow(entry.SiloAddress);
            Assert.Empty(result.Members); // Entry should be cleaned up
        }

        [Fact]
        public async Task MembershipTable_ShouldReadAllEntries()
        {
            var cancellationToken = TestContext.Current.CancellationToken;

            var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
            {
                DocumentStore = _fixture.DocumentStore,
                DatabaseName = _fixture.TestDatabaseName,
                ClusterId = "read-all-" + Guid.NewGuid().ToString("N"),
                WaitForIndexesAfterSaveChanges = true
            }, NullLogger<RavenDbMembershipTable>.Instance);
            await table.InitializeMembershipTableAsync(true, cancellationToken);

            // Insert multiple entries
            var entry1 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12347), 0),
                SiloName = "Silo1",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var entry2 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12348), 0),
                SiloName = "Silo2",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3001,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var data = await table.ReadAllAsync(cancellationToken);
            Assert.Empty(data.Members);
            var nextVersion = data.Version.Next();

            Assert.True(await table.InsertRowAsync(entry1, nextVersion, cancellationToken));
            Assert.True(await table.InsertRowAsync(entry2, (await table.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));

            // Read all entries
            var result = await table.ReadAllAsync(cancellationToken);

            Assert.NotNull(result);
            Assert.Equal(2, result.Members.Count);

            Assert.Contains(result.Members, m => m.Item1.SiloName == "Silo1");
            Assert.Contains(result.Members, m => m.Item1.SiloName == "Silo2");
        }

        [Fact]
        public async Task MembershipTable_ShouldUpdateEntry()
        {
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("4");

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 12349), 0),
                SiloName = "SiloToUpdate",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var currentData = await grain.ReadAll();
            var nextVersion = currentData.Version.Next();

            Assert.True(await grain.InsertRow(entry, nextVersion));

            // Update entry
            entry.Status = SiloStatus.ShuttingDown;
            entry.ProxyPort = 6000;
            var readRow = await grain.ReadRow(entry.SiloAddress);
            var etag = readRow.Members[0].Item2;

            var updated = await grain.UpdateRow(entry, etag, readRow.Version.Next());

            Assert.True(updated);

            // Read back updated entry
            var result = await grain.ReadRow(entry.SiloAddress);

            Assert.NotNull(result);
            Assert.Single(result.Members);
            Assert.Equal(SiloStatus.ShuttingDown, result.Members[0].Item1.Status);
            Assert.Equal(6000, result.Members[0].Item1.ProxyPort);

        }

        [Fact]
        public async Task MembershipTable_ShouldHandleConcurrency()
        {
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("5");

            var entry = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 22345), 0),
                SiloName = "SiloConcurrent",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var tableVersion = (await grain.ReadAll()).Version.Next();
            Assert.True(await grain.InsertRow(entry, tableVersion));

            // Try updating with an incorrect row ETag; the table version is the current one, so only the row ETag is wrong
            var currentTableVersion = (await grain.ReadRow(entry.SiloAddress)).Version;
            var updated = await grain.UpdateRow(entry, "wrong-etag", currentTableVersion.Next());

            Assert.False(updated); // Update should fail due to incorrect ETag
        }

        [Fact]
        public async Task MembershipTable_ShouldDeleteClusterEntries()
        {
            var cancellationToken = TestContext.Current.CancellationToken;

            // A membership table of its own (a new ClusterId): deleting its entries must not touch the test cluster's
            // own rows, which the running silos and the other tests use.
            var clusterId = "delete-" + Guid.NewGuid().ToString("N");
            var table = new RavenDbMembershipTable(new RavenDbMembershipOptions
            {
                DocumentStore = _fixture.DocumentStore,
                DatabaseName = _fixture.TestDatabaseName,
                ClusterId = clusterId,
                WaitForIndexesAfterSaveChanges = true
            }, NullLogger<RavenDbMembershipTable>.Instance);
            await table.InitializeMembershipTableAsync(true, cancellationToken);

            var entry1 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 22346), 0),
                SiloName = "ClusterSilo1",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3000,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var entry2 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 22347), 0),
                SiloName = "ClusterSilo2",
                HostName = "localhost",
                Status = SiloStatus.Active,
                ProxyPort = 3001,
                StartTime = DateTime.UtcNow,
                IAmAliveTime = DateTime.UtcNow
            };

            var tableVersion = (await table.ReadAllAsync(cancellationToken)).Version.Next();
            Assert.True(await table.InsertRowAsync(entry1, tableVersion, cancellationToken));
            Assert.True(await table.InsertRowAsync(entry2, (await table.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));
            Assert.Equal(2, (await table.ReadAllAsync(cancellationToken)).Members.Count);

            // Delete cluster entries
            await table.DeleteMembershipTableEntriesAsync(clusterId, cancellationToken);

            // Verify entries are deleted
            var result1 = await table.ReadRowAsync(entry1.SiloAddress, cancellationToken);
            var result2 = await table.ReadRowAsync(entry2.SiloAddress, cancellationToken);

            Assert.Empty(result1.Members);
            Assert.Empty(result2.Members);
            Assert.Empty((await table.ReadAllAsync(cancellationToken)).Members);
        }

        [Fact]
        public async Task MembershipTable_ContainsTheTestClusterSilosAsActive()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var siloAddresses = _fixture.HostedCluster.Silos.Select(silo => silo.SiloAddress).ToList();
            Assert.Equal(2, siloAddresses.Count);

            // The silos write their own rows while they start, so wait until both are there as Active. Look for their
            // addresses, so rows that other tests in this class insert don't matter.
            var grain = _fixture.Client.GetGrain<IMembershipTestGrain>("registration");
            var stopwatch = Stopwatch.StartNew();
            MembershipTableData data;
            do
            {
                data = await grain.ReadAll();
                if (siloAddresses.All(address => IsActive(data, address)))
                    break;

                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(30));

            foreach (var address in siloAddresses)
                Assert.True(IsActive(data, address), $"Silo {address} is not in the membership table as Active.");
        }

        private static bool IsActive(MembershipTableData data, SiloAddress address)
            => data.Members.Any(member => member.Item1.SiloAddress.Equals(address) && member.Item1.Status == SiloStatus.Active);
    }
}
