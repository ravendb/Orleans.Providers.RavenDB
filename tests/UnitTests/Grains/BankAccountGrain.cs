using Orleans;
using Orleans.Concurrency;
using Orleans.Transactions.Abstractions;

namespace UnitTests.Grains;

public interface IBankAccountGrain : IGrainWithStringKey
{
    [Transaction(TransactionOption.CreateOrJoin)]
    Task Deposit(int amount);

    [Transaction(TransactionOption.CreateOrJoin)]
    Task Withdraw(int amount);

    [Transaction(TransactionOption.CreateOrJoin)]
    Task<int> GetBalance();

    // Not transactional: the next call gets a new activation, which loads the balance from storage.
    Task Deactivate();
}

public interface IMoneyTransferGrain : IGrainWithIntegerKey
{
    [Transaction(TransactionOption.Create)]
    Task Transfer(string fromAccount, string toAccount, int amount);
}

[GenerateSerializer]
public class AccountBalance
{
    [Id(0)]
    public int Value { get; set; }
}

public class BankAccountGrain : Grain, IBankAccountGrain
{
    public const string StateName = "balance";

    private readonly ITransactionalState<AccountBalance> _balance;

    // No storage name: the default transactional state storage.
    public BankAccountGrain([TransactionalState(StateName)] ITransactionalState<AccountBalance> balance)
    {
        _balance = balance;
    }

    public Task Deposit(int amount) => _balance.PerformUpdate(balance => balance.Value += amount);

    public Task Withdraw(int amount) => _balance.PerformUpdate(balance =>
    {
        if (balance.Value < amount)
            throw new InvalidOperationException($"Insufficient funds: {balance.Value} < {amount}.");

        balance.Value -= amount;
    });

    public Task<int> GetBalance() => _balance.PerformRead(balance => balance.Value);

    public Task Deactivate()
    {
        DeactivateOnIdle();
        return Task.CompletedTask;
    }
}

[StatelessWorker]
public class MoneyTransferGrain : Grain, IMoneyTransferGrain
{
    // Both calls join this grain's transaction: either both are committed or neither is.
    // One after the other, deposit first: transfers between the same accounts then lock them in the same order, so they
    // can't deadlock (Orleans breaks a deadlock only after its lock timeout), and a failed withdraw has a deposit to undo.
    public async Task Transfer(string fromAccount, string toAccount, int amount)
    {
        await GrainFactory.GetGrain<IBankAccountGrain>(toAccount).Deposit(amount);
        await GrainFactory.GetGrain<IBankAccountGrain>(fromAccount).Withdraw(amount);
    }
}
