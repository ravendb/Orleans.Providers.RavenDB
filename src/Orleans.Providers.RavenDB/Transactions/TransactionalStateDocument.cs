using Newtonsoft.Json.Linq;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// The RavenDB document that holds one grain's transactional state: one document, so that every store is a
    /// single atomic save and the document's change vector is the state's ETag.
    /// </summary>
    /// <remarks>
    /// The states, the metadata and each pending state's transaction manager are kept as JSON written with Orleans' JSON
    /// settings, so Orleans types inside them (grain IDs, grain references) round-trip whatever serialization conventions
    /// the document store uses.
    /// </remarks>
    internal sealed class TransactionalStateDocument
    {
        /// <summary>
        /// The RavenDB collection of every transactional state document, whatever the state type.
        /// </summary>
        public const string CollectionName = "TransactionalStates";

        /// <summary>
        /// The ID of a document that never exists. Deleting it is a cluster-wide write that changes nothing.
        /// </summary>
        public const string ReadFenceId = CollectionName + "/ReadFence";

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
        /// The last committed state, as Orleans' JSON; null while nothing has been committed.
        /// </summary>
        public JToken? CommittedState { get; set; }

        /// <summary>
        /// The prepared states that are not committed yet, in ascending sequence ID order.
        /// </summary>
        public List<PendingState> PendingStates { get; set; } = [];

        /// <summary>
        /// Orleans' transaction metadata, as Orleans' JSON.
        /// </summary>
        public JObject Metadata { get; set; } = null!;

        /// <summary>
        /// A prepared state that is not committed yet.
        /// </summary>
        public sealed class PendingState
        {
            /// <summary>
            /// The state's sequence ID: a later version of the state has a higher one.
            /// </summary>
            public long SequenceId { get; set; }

            /// <summary>
            /// The ID of the transaction that prepared the state.
            /// </summary>
            public string TransactionId { get; set; } = null!;

            /// <summary>
            /// The transaction's timestamp.
            /// </summary>
            public DateTime TimeStamp { get; set; }

            /// <summary>
            /// The transaction manager's participant ID, as Orleans' JSON.
            /// </summary>
            public JObject TransactionManager { get; set; } = null!;

            /// <summary>
            /// The prepared state, as Orleans' JSON.
            /// </summary>
            public JToken State { get; set; } = null!;
        }
    }
}
