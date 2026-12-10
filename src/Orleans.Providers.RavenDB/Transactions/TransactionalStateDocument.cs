using Orleans.Transactions.Abstractions;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// The RavenDB document that holds one grain's transactional state: one document, so that every store is a
    /// single atomic save and the document's change vector is the state's ETag.
    /// </summary>
    /// <typeparam name="TState">The transactional state type.</typeparam>
    internal sealed class TransactionalStateDocument<TState>
        where TState : class, new()
    {
        /// <summary>
        /// The RavenDB collection of every transactional state document, whatever the state type.
        /// </summary>
        public const string CollectionName = "TransactionalStates";

        /// <summary>
        /// The grain that owns the state. The document ID holds only a hash of it, so this is for people reading the
        /// database.
        /// </summary>
        public string GrainId { get; set; } = null!;

        /// <summary>
        /// The sequence ID of <see cref="CommittedState"/>; 0 while nothing has been committed.
        /// </summary>
        public long CommittedSequenceId { get; set; }

        /// <summary>
        /// The last committed state.
        /// </summary>
        public TState CommittedState { get; set; } = new();

        /// <summary>
        /// The prepared states that are not committed yet, in ascending sequence ID order.
        /// </summary>
        public List<PendingTransactionState<TState>> PendingStates { get; set; } = [];

        /// <summary>
        /// Orleans' transaction metadata, stored as given.
        /// </summary>
        public TransactionalStateMetaData Metadata { get; set; } = new();
    }
}
