using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Transactions.Abstractions;
using Raven.Client.Documents;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// Stores one grain's transactional state in a single RavenDB document: the committed state, the pending
    /// (prepared) versions and Orleans' transaction metadata.
    /// </summary>
    /// <typeparam name="TState">The transactional state type.</typeparam>
    public class RavenDbTransactionalStateStorage<TState> : ITransactionalStateStorage<TState>
        where TState : class, new()
    {
        private readonly IDocumentStore _documentStore;
        private readonly string _documentId;
        private readonly GrainId _grainId;
        private readonly bool _useClusterWideTransactions;
        private readonly ILogger _logger;

        public RavenDbTransactionalStateStorage(
            IDocumentStore documentStore,
            string documentId,
            GrainId grainId,
            bool useClusterWideTransactions,
            ILogger logger)
        {
            _documentStore = documentStore;
            _documentId = documentId;
            _grainId = grainId;
            _useClusterWideTransactions = useClusterWideTransactions;
            _logger = logger;
        }

        public Task<TransactionalStorageLoadResponse<TState>> Load() => throw new NotImplementedException();

        public Task<string> Store(
            string? expectedETag,
            TransactionalStateMetaData metadata,
            List<PendingTransactionState<TState>>? statesToPrepare,
            long? commitUpTo,
            long? abortAfter) => throw new NotImplementedException();
    }
}
