using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.Runtime;
using UnitTests.Grains;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Checks that a running Orleans cluster registers and unregisters grains in the RavenDB grain directory.
/// </summary>
public class RavenDbGrainDirectoryClusterTests : IClassFixture<RavenDbGrainDirectoryClusterFixture>, IAsyncLifetime
{
    private static readonly TimeSpan UnregisterTimeout = TimeSpan.FromSeconds(15);

    private readonly RavenDbGrainDirectoryClusterFixture _fixture;
    private RavenDbGrainDirectory _directory = null!;

    public RavenDbGrainDirectoryClusterTests(RavenDbGrainDirectoryClusterFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        // A second directory instance over the same database and cluster ID reads what the silos wrote.
        _directory = new RavenDbGrainDirectory(
            new RavenDbGrainDirectoryOptions { DocumentStore = _fixture.DocumentStore },
            Options.Create(new ClusterOptions { ClusterId = _fixture.HostedCluster.Options.ClusterId }),
            NullLogger<RavenDbGrainDirectory>.Instance);
        await _directory.Initialize(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IGrainDirectory Directory => _directory;

    [Fact]
    public async Task ActivatingAGrain_StoresItsAddressInRavenDb()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grain = _fixture.HostedCluster.GrainFactory.GetGrain<IDirectoryTestGrain>(Guid.NewGuid().ToString("N"));

        var activationId = await grain.GetActivationId();

        var entry = await Directory.Lookup(grain.GetGrainId(), cancellationToken);
        Assert.NotNull(entry);
        Assert.Equal(activationId, entry.ActivationId.ToParsableString());
        Assert.Contains(entry.SiloAddress, _fixture.HostedCluster.Silos.Select(silo => silo.SiloAddress));
    }

    [Fact]
    public async Task DeactivatingAGrain_RemovesItsAddressFromRavenDb()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grain = _fixture.HostedCluster.GrainFactory.GetGrain<IDirectoryTestGrain>(Guid.NewGuid().ToString("N"));
        await grain.GetActivationId();
        Assert.NotNull(await Directory.Lookup(grain.GetGrainId(), cancellationToken));

        await grain.Deactivate();

        var deadline = DateTime.UtcNow + UnregisterTimeout;
        while (await Directory.Lookup(grain.GetGrainId(), cancellationToken) is not null)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The entry was not removed within {UnregisterTimeout}.");
            await Task.Delay(100, cancellationToken);
        }
    }

    [Fact]
    public async Task ConcurrentCalls_ReachTheActivationInTheDirectory()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var grain = _fixture.HostedCluster.GrainFactory.GetGrain<IDirectoryTestGrain>(Guid.NewGuid().ToString("N"));

        var activationIds = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => grain.GetActivationId()));

        var entry = await Directory.Lookup(grain.GetGrainId(), cancellationToken);
        Assert.NotNull(entry);
        Assert.All(activationIds, id => Assert.Equal(entry.ActivationId.ToParsableString(), id));
    }
}
