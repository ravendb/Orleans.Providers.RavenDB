using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Session;
using Raven.Client.Json.Serialization.NewtonsoftJson;
using Raven.Client.ServerWide;
using Raven.Client.ServerWide.Operations;

namespace Orleans.Providers.RavenDb.StorageProviders
{
    /// <summary>
    /// Grain storage provider using RavenDB as the backend storage.
    /// Implements <see cref="IGrainStorage"/> and participates in the Orleans silo lifecycle.
    /// </summary>
    public class RavenDbGrainStorage : IGrainStorage, ILifecycleParticipant<ISiloLifecycle>
    {
        private const string WriteStampMetadataKey = "Orleans-Write-Stamp";

        private readonly RavenDbGrainStorageOptions _options;
        private readonly ILogger<RavenDbGrainStorage> _logger;
        private readonly IActivatorProvider _activatorProvider;
        private IDocumentStore? _documentStore;
        private readonly TransactionMode _transactionMode;

        public RavenDbGrainStorage(IServiceProvider services, RavenDbGrainStorageOptions options, ILogger<RavenDbGrainStorage> logger)
        {
            _options = options;
            _logger = logger;
            _activatorProvider = services.GetRequiredService<IActivatorProvider>();
            _transactionMode = _options.UseClusterWideTransactions
                ? TransactionMode.ClusterWide
                : TransactionMode.SingleNode;

            AddOrleansJsonConvertors(services);
        }


        /// <summary>
        /// Reads persisted grain state from RavenDB and populates the provided <paramref name="grainState"/>.
        /// </summary>
        /// <typeparam name="T">The type of the grain state.</typeparam>
        /// <param name="stateName">The logical name of the state.</param>
        /// <param name="grainId">The unique grain ID.</param>
        /// <param name="grainState">The grain state object to populate.</param>
        public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
            => ReadStateAsync(stateName, grainId, grainState, CancellationToken.None);

        /// <inheritdoc cref="ReadStateAsync{T}(string, GrainId, IGrainState{T})"/>
        public async Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
        {
            _logger.LogDebug("Reading state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
            try
            {
                using var session = _documentStore!.OpenAsyncSession();

                string key = GetKey<T>(stateName, grainId);
                
                var storedData = await session.LoadAsync<T>(key, cancellationToken);
                if (storedData != null)
                {
                    grainState.RecordExists = true;
                    grainState.ETag = session.Advanced.GetChangeVectorFor(storedData);
                    grainState.State = storedData;
                }
                else
                {
                    // No stored state: drop what the grain held in memory, as ClearStateAsync does.
                    grainState.RecordExists = false;
                    grainState.ETag = null;
                    grainState.State = _activatorProvider.GetActivator<T>().Create();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error reading state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
                throw new OrleansException($"Failed to read state for grain {grainId}. Exception={Environment.NewLine}{ex.Message}");
            }
        }

        /// <summary>
        /// Writes grain state to RavenDB, updating the stored document and its ETag.
        /// </summary>
        /// <typeparam name="T">The type of the grain state.</typeparam>
        /// <param name="stateName">The logical name of the state.</param>
        /// <param name="grainId">The unique grain ID.</param>
        /// <param name="grainState">The grain state to persist.</param>
        public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
            => WriteStateAsync(stateName, grainId, grainState, CancellationToken.None);

        /// <inheritdoc cref="WriteStateAsync{T}(string, GrainId, IGrainState{T})"/>
        public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
        {
            _logger.LogDebug("Writing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);

            try
            {
                using var session = _documentStore!.OpenAsyncSession(new SessionOptions
                {
                    TransactionMode = _transactionMode,
                });

                string key = GetKey<T>(stateName, grainId);
                var entity = grainState.State;

                if (_transactionMode == TransactionMode.ClusterWide && grainState.ETag != null)
                {
                    entity = await session.LoadAsync<T>(key, cancellationToken);

                    // A cluster-wide session doesn't accept a change vector on store, so check the grain's ETag here:
                    // if the document was changed or deleted since the grain read it, the grain must not overwrite it.
                    var currentETag = entity == null ? null : session.Advanced.GetChangeVectorFor(entity);
                    if (currentETag != grainState.ETag)
                        throw new Raven.Client.Exceptions.ConcurrencyException(
                            $"Document '{key}' is at change vector '{currentETag ?? "(deleted)"}', but the grain expected '{grainState.ETag}'.");

                    var inMemorySession = session as InMemoryDocumentSessionOperations;
                    using var blittableJson = inMemorySession!.JsonConverter.ToBlittable(grainState.State, documentInfo: null);
                    inMemorySession.JsonConverter.PopulateEntity(entity, key, blittableJson);

                    // The session skips saving an unchanged document, so writing the same values would keep the change
                    // vector (the ETag). Bump a metadata stamp on every write: Orleans expects a new ETag after each one.
                    var metadata = session.Advanced.GetMetadataFor(entity);
                    var stamp = metadata.ContainsKey(WriteStampMetadataKey) ? metadata.GetLong(WriteStampMetadataKey) : 0;
                    metadata[WriteStampMetadataKey] = stamp + 1;
                }
                else if (grainState.ETag == null && _transactionMode == TransactionMode.SingleNode)
                {
                    // A null ETag means the grain expects no stored state, so the save must fail if the document
                    // already exists. In Writes mode, storing without a change vector makes the server require a new document.
                    session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
                    await session.StoreAsync(grainState.State, key, cancellationToken);
                }
                else
                {
                    await session.StoreAsync(grainState.State, changeVector: grainState.ETag, id: key, token: cancellationToken);
                }

                await session.SaveChangesAsync(cancellationToken);

                grainState.ETag = session.Advanced.GetChangeVectorFor(entity);
                grainState.RecordExists = true;
            }
            catch (Raven.Client.Exceptions.ConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency exception writing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
                // The cause is carried as a plain exception rather than as ex itself. Orleans
                // serializes exceptions when they cross a grain boundary and has no codec for
                // RavenDB's ConcurrencyException, so attaching it directly replaces this
                // exception with a CodecNotFoundException on the caller. This keeps the failing
                // type and message available for diagnosis while still crossing the wire.
                // InconsistentStateException is the type Orleans expects for a stale ETag: it deactivates the
                // grain, so the next call reads the current state.
                throw new InconsistentStateException(
                    $"Concurrency exception writing state for grain {grainId}. Exception={Environment.NewLine}{ex.Message}",
                    new Exception($"{ex.GetType().FullName}: {ex.Message}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error writing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
                throw new OrleansException($"Failed to write state for grain {grainId}. Exception={Environment.NewLine}{ex.Message}");
            }
        }

        /// <summary>
        /// Deletes grain state from RavenDB, clearing the document for the specified grain.
        /// </summary>
        /// <typeparam name="T">The type of the grain state.</typeparam>
        /// <param name="stateName">The logical name of the state.</param>
        /// <param name="grainId">The unique grain ID.</param>
        /// <param name="grainState">The grain state being cleared.</param>
        public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
            => ClearStateAsync(stateName, grainId, grainState, CancellationToken.None);

        /// <inheritdoc cref="ClearStateAsync{T}(string, GrainId, IGrainState{T})"/>
        public async Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
        {
            _logger.LogDebug("Clearing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);

            try
            {
                using var session = _documentStore!.OpenAsyncSession(new SessionOptions
                {
                    TransactionMode = _transactionMode
                });

                string key = GetKey<T>(stateName, grainId);

                // Delete only if the document is still at the ETag the grain holds, so a stale activation can't delete
                // newer state. A null ETag deletes without a check, as before.
                if (_transactionMode == TransactionMode.SingleNode)
                {
                    session.Delete(key, grainState.ETag);
                }
                else if (grainState.ETag != null)
                {
                    // A cluster-wide session doesn't accept a change vector on delete, so load the document and check the
                    // grain's ETag here, as in WriteStateAsync. Deleting the loaded entity keeps it under the atomic guard.
                    var entity = await session.LoadAsync<T>(key, cancellationToken);
                    var currentETag = entity == null ? null : session.Advanced.GetChangeVectorFor(entity);
                    if (currentETag != grainState.ETag)
                        throw new Raven.Client.Exceptions.ConcurrencyException(
                            $"Document '{key}' is at change vector '{currentETag ?? "(deleted)"}', but the grain expected '{grainState.ETag}'.");

                    session.Delete(entity);
                }
                else
                {
                    session.Delete(key);
                }
                
                await session.SaveChangesAsync(cancellationToken);

                grainState.RecordExists = false;
                grainState.ETag = null;
                grainState.State = _activatorProvider.GetActivator<T>().Create();
            }
            catch (Raven.Client.Exceptions.ConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency exception clearing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
                // As in WriteStateAsync: the type Orleans expects for a stale ETag, with the cause as a plain exception.
                throw new InconsistentStateException(
                    $"Concurrency exception clearing state for grain {grainId}. Exception={Environment.NewLine}{ex.Message}",
                    new Exception($"{ex.GetType().FullName}: {ex.Message}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error clearing state for stateName={StateName}, grainId={GrainId}", stateName, grainId);
                throw new OrleansException($"Failed to clear state for grain {grainId}. Exception={Environment.NewLine}{ex.Message}");
            }
        }

        /// <summary>
        /// Registers the storage provider to participate in the Orleans silo lifecycle.
        /// </summary>
        /// <param name="observer">The silo lifecycle observer.</param>
        public void Participate(ISiloLifecycle observer)
        {
            observer.Subscribe<RavenDbGrainStorage>(ServiceLifecycleStage.ApplicationServices, Init);
        }

        /// <summary>
        /// Initializes the RavenDB document store.
        /// </summary>
        /// <param name="ct">The cancellation token.</param>
        private async Task Init(CancellationToken ct)
        {
            try
            {
                if (_options.DocumentStore != null)
                {
                    _documentStore = _options.DocumentStore;
                    _logger.LogInformation("Using externally provided DocumentStore.");
                }
                else
                {
                    _logger.LogInformation(
                        "Initializing RavenDB document store for database '{DatabaseName}' at URLs: {Urls}",
                        _options.DatabaseName, string.Join(", ", _options.Urls ?? []));

                    _documentStore = new DocumentStore
                    {
                        Database = _options.DatabaseName,
                        Certificate = _options.Certificate,
                        Conventions = _options.Conventions,
                        Urls = _options.Urls
                    }.Initialize();
                }

                if (_options.EnsureDatabaseExists)
                {
                    await RavenDbDatabaseInitializer.EnsureDatabaseExistsAsync(
                        _documentStore,
                        _options.DatabaseName!,
                        ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing RavenDB document store.");
                throw new OrleansException($"Failed to initialize RavenDB document store. Exception={Environment.NewLine}{ex.Message}");
            }
        }

        private void AddOrleansJsonConvertors(IServiceProvider services)
        {
            var settings = OrleansJsonSerializerSettings.GetDefaultSerializerSettings(services);

            _options.Conventions ??= new DocumentConventions
            {
                Serialization = new NewtonsoftJsonSerializationConventions()
            };

            ((NewtonsoftJsonSerializationConventions)_options.Conventions.Serialization).CustomizeJsonSerializer +=
                serializer =>
                {
                    foreach (var converter in settings.Converters)
                    {
                        serializer.Converters.Add(converter);
                    }
                };
        }

        private string GetKey<T>(string grainType, GrainId grainId)
        {
            if (_options.KeyGenerator != null)
                return _options.KeyGenerator(grainType, grainId);

            var typeName = grainType != "state" ? grainType : typeof(T).Name;
            var separator = _options.GrainKeySeparator ?? "/";
            return $"{typeName}{separator}{grainId}";
        }
    }
}
