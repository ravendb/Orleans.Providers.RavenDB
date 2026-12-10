using System.Security.Cryptography;
using System.Text;
using Orleans;
using Orleans.Runtime;
using Orleans.Transactions;
using Newtonsoft.Json.Linq;
using Raven.Client;
using UnitTests.Grains;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Runs Orleans transactions on a two-silo cluster with the RavenDB transactional state storage.
/// </summary>
public class RavenDbTransactionsClusterTests : IClassFixture<RavenDbTransactionsClusterFixture>
{
    private static readonly TimeSpan CommitTimeout = TimeSpan.FromSeconds(15);

    private readonly RavenDbTransactionsClusterFixture _fixture;

    public RavenDbTransactionsClusterTests(RavenDbTransactionsClusterFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Transfer_MovesMoneyBetweenAccounts()
    {
        var (from, to) = (NewAccount(), NewAccount());
        await Account(from).Deposit(100);

        await Transfer(from, to, 30);

        Assert.Equal(70, await StoredBalance(from));
        Assert.Equal(30, await StoredBalance(to));
    }

    [Fact]
    public async Task FailedTransfer_ChangesNeitherAccount()
    {
        var (from, to) = (NewAccount(), NewAccount());
        await Account(from).Deposit(100);

        // The withdraw fails, so the deposit that ran in the same transaction must not be committed either.
        await Assert.ThrowsAnyAsync<Exception>(() => Transfer(from, to, 500));

        Assert.Equal(100, await StoredBalance(from));
        Assert.Equal(0, await StoredBalance(to));
    }

    [Fact]
    public async Task ConcurrentTransfers_KeepTheTotal()
    {
        var (from, to) = (NewAccount(), NewAccount());
        await Account(from).Deposit(100);

        // Transfers that conflict may abort; whatever commits must move money, never create or lose it.
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            try
            {
                await Transfer(from, to, 1);
                return true;
            }
            catch (OrleansTransactionException)
            {
                return false;
            }
        }));
        var committed = results.Count(result => result);

        Assert.True(committed > 0, "No transfer committed.");
        Assert.Equal(100 - committed, await StoredBalance(from));
        Assert.Equal(committed, await StoredBalance(to));
    }

    [Fact]
    public async Task CommittedBalance_IsStoredInOneDocumentPerGrainState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var account = NewAccount();
        await Account(account).Deposit(100);

        // The ID is TransactionalStates/{ServiceId}/{state name}/{SHA-256 of "{grain type}/{grain key}", lower-case hex}.
        var grainId = Account(account).GetGrainId();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{grainId.Type}/{grainId.Key}")));
        var documentId = $"TransactionalStates/{_fixture.HostedCluster.Options.ServiceId}/{BankAccountGrain.StateName}/{hash}";

        // Orleans may confirm the commit in a later store, so wait until the document holds the committed balance.
        var deadline = DateTime.UtcNow + CommitTimeout;
        while (true)
        {
            using var session = _fixture.DocumentStore.OpenAsyncSession();
            var document = await session.LoadAsync<StoredAccountDocument>(documentId, cancellationToken);
            if (document?.CommittedState?["Value"]?.Value<int>() == 100)
            {
                // Plain JSON: a type name only where the declared type isn't enough, so none here.
                Assert.Equal("""{"Value":100}""", document.CommittedState.ToString(Newtonsoft.Json.Formatting.None));
                Assert.Equal(grainId.ToString(), document.GrainId);
                Assert.Equal("TransactionalStates", session.Advanced.GetMetadataFor(document)[Constants.Documents.Metadata.Collection]);
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Document {documentId} did not hold the committed balance within {CommitTimeout}.");
            await Task.Delay(100, cancellationToken);
        }
    }

    private static string NewAccount() => Guid.NewGuid().ToString("N");

    private IBankAccountGrain Account(string id) => _fixture.HostedCluster.GrainFactory.GetGrain<IBankAccountGrain>(id);

    // Deactivates the account first, so the balance comes from a new activation that loaded it from RavenDB, not from memory.
    private async Task<int> StoredBalance(string id)
    {
        await Account(id).Deactivate();
        return await Account(id).GetBalance();
    }

    private Task Transfer(string from, string to, int amount) =>
        _fixture.HostedCluster.GrainFactory.GetGrain<IMoneyTransferGrain>(0).Transfer(from, to, amount);

    // Only the fields this test reads; the rest of the stored document is ignored.
    private sealed class StoredAccountDocument
    {
        public string GrainId { get; set; } = null!;

        public JObject? CommittedState { get; set; }
    }
}
