using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.Membership;
using Orleans.Runtime;
using Raven.Client.Documents;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests
{
    public class RavenDbMembershipTableOptionsTests
    {
        [Fact]
        public async Task Should_Not_Create_Database_When_EnsureDatabaseExists_Is_False()
        {
            var membershipOptions = new RavenDbMembershipOptions
            {
                Urls = new[] { RavenDbFixture.ServerUrl.AbsoluteUri },
                DatabaseName = "ShouldNotExist",
                EnsureDatabaseExists = false
            };

            var membershipTable = new RavenDbMembershipTable(membershipOptions, NullLogger<RavenDbMembershipTable>.Instance);

            var exception = await Assert.ThrowsAsync<OrleansException> (async () =>
            {
                await membershipTable.InitializeMembershipTableAsync(true);
            });
            Assert.Contains("Database 'ShouldNotExist' does not exist", exception.Message);
        }

        [Fact]
        public async Task CanStoreMembershipEntriesForMultipleServiceIdsInSameDatabase()
        {
            using var documentStore = new DocumentStore
            {
                Urls = new[] { RavenDbFixture.ServerUrl.AbsoluteUri },
                Database = Guid.NewGuid().ToString()
            };
            documentStore.Initialize();

            var options1 = new RavenDbMembershipOptions
            {
                Urls = new[] { RavenDbFixture.ServerUrl.AbsoluteUri },
                ServiceId = "Service-A",
                DatabaseName = documentStore.Database,
                ClusterId = "19804f4c-9af4-493e-b40a-d441bd10eacd"
            };

            var options2 = new RavenDbMembershipOptions
            {
                Urls = new[] { RavenDbFixture.ServerUrl.AbsoluteUri },
                ServiceId = "Service-B",
                DatabaseName = documentStore.Database,
                ClusterId = "19804f4c-9af4-493e-b40a-d441bd10eacd",
                EnsureDatabaseExists = false // use the same database without creating a new one
            };

            var membership1 = new RavenDbMembershipTable(options1, NullLogger<RavenDbMembershipTable>.Instance);
            var membership2 = new RavenDbMembershipTable(options2, NullLogger<RavenDbMembershipTable>.Instance);

            await membership1.InitializeMembershipTableAsync(true);
            await membership2.InitializeMembershipTableAsync(true);

            var siloEntry1 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1111), 0),
                HostName = "NodeA"
            };

            var siloEntry2 = new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 2222), 0),
                HostName = "NodeB"
            };

            // Each service has its own table version, so each insert uses the version its own table reports.
            var cancellationToken = TestContext.Current.CancellationToken;
            Assert.True(await membership1.InsertRowAsync(siloEntry1, (await membership1.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));
            Assert.True(await membership2.InsertRowAsync(siloEntry2, (await membership2.ReadAllAsync(cancellationToken)).Version.Next(), cancellationToken));

            using (var session = documentStore.OpenAsyncSession())
            {
                var versionDocs = await session.Query<TableVersionDocument>().ToListAsync();
                Assert.Equal(2, versionDocs.Count);

                var membershipDocs = await session.Query<MembershipEntryDocument>().ToListAsync();
                Assert.Equal(2, membershipDocs.Count);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SiloMembership_WithoutClusterId_UsesClusterOptionsClusterId(bool withDocumentStore)
        {
            var options = GetSiloMembershipOptions(withDocumentStore, clusterOptionsClusterId: "cluster-from-orleans", providerClusterId: null);

            Assert.Equal("cluster-from-orleans", options.ClusterId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SiloMembership_WithClusterId_KeepsItsOwnClusterId(bool withDocumentStore)
        {
            var options = GetSiloMembershipOptions(withDocumentStore, clusterOptionsClusterId: "cluster-from-orleans", providerClusterId: "cluster-from-provider");

            Assert.Equal("cluster-from-provider", options.ClusterId);
        }

        private static RavenDbMembershipOptions GetSiloMembershipOptions(bool withDocumentStore, string clusterOptionsClusterId, string? providerClusterId)
        {
            void Configure(RavenDbMembershipOptions o)
            {
                o.Urls = new[] { "http://localhost:8080" };
                o.DatabaseName = "unused";
                o.ClusterId = providerClusterId;
            }

            // The host is only built to resolve the options; it isn't started, so no server is needed, and the document
            // store is never initialized.
            using var documentStore = new DocumentStore();
            using var host = Host.CreateDefaultBuilder()
                .UseOrleans((_, siloBuilder) =>
                {
                    siloBuilder.Configure<ClusterOptions>(o => o.ClusterId = clusterOptionsClusterId);
                    if (withDocumentStore)
                        siloBuilder.UseRavenDbMembershipTable(documentStore, Configure);
                    else
                        siloBuilder.UseRavenDbMembershipTable(Configure);
                })
                .Build();

            return host.Services.GetRequiredService<IOptions<RavenDbMembershipOptions>>().Value;
        }
    }
}
