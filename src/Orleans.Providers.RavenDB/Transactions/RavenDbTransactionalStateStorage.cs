using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.Transactions;
using Orleans.Transactions.Abstractions;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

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
        private const string WriteStampMetadataKey = "Orleans-Write-Stamp";

        private readonly IDocumentStore _documentStore;
        private readonly string _databaseName;
        private readonly string _documentId;
        private readonly GrainId _grainId;
        private readonly bool _useClusterWideTransactions;
        private readonly JsonSerializer _orleansJson;
        private readonly ILogger _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbTransactionalStateStorage{TState}"/> class.
        /// </summary>
        /// <param name="documentStore">The document store.</param>
        /// <param name="databaseName">The database that holds the document.</param>
        /// <param name="documentId">The ID of the document that holds the state.</param>
        /// <param name="grainId">The grain that owns the state.</param>
        /// <param name="useClusterWideTransactions">
        /// Whether each store runs in a cluster-wide transaction; see
        /// <see cref="Configuration.RavenDbTransactionalStateOptions.UseClusterWideTransactions"/>.
        /// </param>
        /// <param name="orleansJson">
        /// The serializer for the states, the metadata and the participants: it needs Orleans' JSON converters.
        /// </param>
        /// <param name="logger">The logger.</param>
        public RavenDbTransactionalStateStorage(
            IDocumentStore documentStore,
            string databaseName,
            string documentId,
            GrainId grainId,
            bool useClusterWideTransactions,
            JsonSerializer orleansJson,
            ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(documentStore);
            ArgumentNullException.ThrowIfNull(databaseName);
            ArgumentNullException.ThrowIfNull(documentId);
            ArgumentNullException.ThrowIfNull(orleansJson);
            ArgumentNullException.ThrowIfNull(logger);

            _documentStore = documentStore;
            _databaseName = databaseName;
            _documentId = documentId;
            _grainId = grainId;
            _useClusterWideTransactions = useClusterWideTransactions;
            _orleansJson = orleansJson;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<TransactionalStorageLoadResponse<TState>> Load()
        {
            // The whole state is one document, so one read returns a consistent view of it.
            using var session = _documentStore.OpenAsyncSession(_databaseName);
            TransactionalStateDocument? document;
            try
            {
                document = await session.LoadAsync<TransactionalStateDocument>(_documentId);
            }
            catch (RavenException ex)
            {
                throw Failure("load", ex);
            }

            if (document == null)
                return new TransactionalStorageLoadResponse<TState>();

            return new TransactionalStorageLoadResponse<TState>(
                session.Advanced.GetChangeVectorFor(document),
                document.CommittedState?.ToObject<TState>(_orleansJson) ?? new TState(),
                document.CommittedSequenceId,
                document.Metadata?.ToObject<TransactionalStateMetaData>(_orleansJson) ?? new TransactionalStateMetaData(),
                document.PendingStates.ConvertAll(ToPendingTransactionState));
        }

        /// <inheritdoc />
        public async Task<string> Store(
            string? expectedETag,
            TransactionalStateMetaData metadata,
            List<PendingTransactionState<TState>>? statesToPrepare,
            long? commitUpTo,
            long? abortAfter)
        {
            ArgumentNullException.ThrowIfNull(metadata);

            try
            {
                // Cluster-wide: the document's atomic guard makes the save fail if any node changed the document after
                // the load below. Single-node: Writes mode makes this node reject the save in that case.
                using var session = _documentStore.OpenAsyncSession(_useClusterWideTransactions
                    ? new SessionOptions { Database = _databaseName, TransactionMode = TransactionMode.ClusterWide }
                    : new SessionOptions { Database = _databaseName, OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes });

                // A cluster-wide session doesn't accept a change vector on store, so compare it here. A null ETag means
                // the caller saw no document, so any existing document is a conflict, with or without an atomic guard.
                var document = await session.LoadAsync<TransactionalStateDocument>(_documentId);
                var currentETag = document == null ? null : session.Advanced.GetChangeVectorFor(document);
                if (currentETag != expectedETag)
                    throw new InconsistentStateException(
                        $"Transactional state of grain {_grainId} was changed since it was loaded.", expectedETag, currentETag);

                if (document == null)
                {
                    document = new TransactionalStateDocument { GrainId = _grainId.ToString() };
                    await session.StoreAsync(document, _documentId);
                    session.Advanced.GetMetadataFor(document)[Constants.Documents.Metadata.Collection] =
                        TransactionalStateDocument.CollectionName;
                }

                ApplyChanges(document, metadata, statesToPrepare, commitUpTo, abortAfter, _orleansJson);

                // The session skips saving an unchanged document, so storing the same values would keep the change
                // vector (the ETag). Bump a metadata stamp on every store: Orleans expects a new ETag after each one.
                var documentMetadata = session.Advanced.GetMetadataFor(document);
                var stamp = documentMetadata.ContainsKey(WriteStampMetadataKey) ? documentMetadata.GetLong(WriteStampMetadataKey) : 0;
                documentMetadata[WriteStampMetadataKey] = stamp + 1;

                await session.SaveChangesAsync();
                return session.Advanced.GetChangeVectorFor(document);
            }
            catch (ConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency conflict storing the transactional state of grain {GrainId}", _grainId);
                throw new InconsistentStateException(
                    $"Transactional state of grain {_grainId} was changed since it was loaded: {ex.Message}",
                    ToPlainException(ex));
            }
            catch (RavenException ex)
            {
                throw Failure("store", ex);
            }
        }

        // Logs a RavenDB failure and returns it as an OrleansException, like the other providers in this package.
        private OrleansException Failure(string operation, RavenException exception)
        {
            _logger.LogError(exception, "RavenDB transactional state {Operation} failed for grain {GrainId}", operation, _grainId);
            return new OrleansException(
                $"RavenDB transactional state {operation} failed for grain {_grainId}.", ToPlainException(exception));
        }

        // The error reaches the caller through a grain call, and Orleans serializes only exceptions of its allowed
        // namespaces (Microsoft, System and Azure by default), so RavenDB's exception travels as its type and message.
        private static Exception ToPlainException(RavenException exception) =>
            new($"{exception.GetType().FullName}: {exception.Message}");

        // Applies one store to the document, in Orleans' order: drop aborted versions, add or replace prepared versions,
        // then move the commit point and drop the versions it covers.
        private static void ApplyChanges(
            TransactionalStateDocument document,
            TransactionalStateMetaData metadata,
            List<PendingTransactionState<TState>>? statesToPrepare,
            long? commitUpTo,
            long? abortAfter,
            JsonSerializer orleansJson)
        {
            var pending = document.PendingStates;

            if (abortAfter.HasValue)
            {
                while (pending.Count > 0 && pending[^1].SequenceId > abortAfter.Value)
                    pending.RemoveAt(pending.Count - 1);
            }

            // Versions below the commit point (the new one or the stored one, whichever is higher) are never pending
            // again, so they aren't stored.
            var obsoleteBefore = Math.Max(commitUpTo ?? 0, document.CommittedSequenceId);
            if (statesToPrepare != null)
            {
                foreach (var state in statesToPrepare)
                {
                    if (state.SequenceId < obsoleteBefore)
                        continue;

                    var index = FindIndex(pending, state.SequenceId, out var found);
                    var entry = ToPendingState(state, orleansJson);
                    if (found)
                        pending[index] = entry;
                    else
                        pending.Insert(index, entry);
                }
            }

            document.Metadata = JObject.FromObject(metadata, orleansJson);

            if (commitUpTo.HasValue && commitUpTo.Value > document.CommittedSequenceId)
            {
                var index = FindIndex(pending, commitUpTo.Value, out var found);
                if (!found)
                    throw new InvalidOperationException(
                        $"Cannot commit up to sequence ID {commitUpTo.Value}: no prepared state has that sequence ID.");

                document.CommittedState = pending[index].State;
                document.CommittedSequenceId = commitUpTo.Value;
                pending.RemoveRange(0, index + 1);
            }
        }

        private static TransactionalStateDocument.PendingState ToPendingState(
            PendingTransactionState<TState> state,
            JsonSerializer orleansJson) => new()
            {
                SequenceId = state.SequenceId,
                TransactionId = state.TransactionId,
                TimeStamp = state.TimeStamp,
                TransactionManager = JObject.FromObject(state.TransactionManager, orleansJson),
                State = JObject.FromObject(state.State, orleansJson)
            };

        private PendingTransactionState<TState> ToPendingTransactionState(TransactionalStateDocument.PendingState state) => new()
        {
            SequenceId = state.SequenceId,
            TransactionId = state.TransactionId,
            TimeStamp = state.TimeStamp,
            TransactionManager = state.TransactionManager?.ToObject<ParticipantId>(_orleansJson) ?? default,
            State = state.State?.ToObject<TState>(_orleansJson) ?? new TState()
        };

        // Pending states are kept in ascending sequence ID order. Returns the index of the given sequence ID, or the
        // index where it would be inserted.
        private static int FindIndex(List<TransactionalStateDocument.PendingState> pending, long sequenceId, out bool found)
        {
            int low = 0, high = pending.Count - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                var current = pending[middle].SequenceId;
                if (current == sequenceId)
                {
                    found = true;
                    return middle;
                }

                if (current < sequenceId)
                    low = middle + 1;
                else
                    high = middle - 1;
            }

            found = false;
            return low;
        }
    }
}
