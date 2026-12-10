using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Providers.RavenDb.Transactions;
using Orleans.Runtime;
using Orleans.TestingHost;
using Orleans.Transactions.Abstractions;
using Orleans.Transactions.TestKit.xUnit;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Orleans' transactional state storage conformance tests (Orleans.Transactions.TestKit), run against
/// <see cref="RavenDbTransactionalStateStorage{TState}"/> on the embedded RavenDB server.
/// </summary>
public class RavenDbTransactionalStateStorageTests(RavenDbTransactionalStateStorageTests.Fixture fixture, ITestOutputHelper testOutput)
    : TransactionalStateStorageTestRunnerxUnit<RavenDbTransactionalStateStorageTests.TestState>(
        () => CreateStorage(fixture),
        seed => new TestState { State = seed },
        fixture.GrainFactory,
        testOutput),
      IClassFixture<RavenDbTransactionalStateStorageTests.Fixture>
{
    public class Fixture : RavenDbFixture
    {
        protected override void ConfigureTestCluster(TestClusterBuilder builder)
        {
            // The runner needs a grain factory only to create grain references for transaction participants.
            builder.Options.InitialSilosCount = 1;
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
    private static Task<ITransactionalStateStorage<TestState>> CreateStorage(Fixture fixture)
    {
        var grainId = GrainId.Create("test", Guid.NewGuid().ToString("N"));
        ITransactionalStateStorage<TestState> storage = new RavenDbTransactionalStateStorage<TestState>(
            fixture.DocumentStore,
            $"TransactionalStates/test/state/{grainId.Key}",
            grainId,
            useClusterWideTransactions: true,
            NullLogger.Instance);
        return Task.FromResult(storage);
    }
}
