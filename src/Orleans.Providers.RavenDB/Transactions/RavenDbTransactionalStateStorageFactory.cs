using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Orleans.Configuration;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Runtime;
using Orleans.Transactions;
using Orleans.Transactions.Abstractions;
using Raven.Client.Documents;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// Creates <see cref="RavenDbTransactionalStateStorage{TState}"/> instances for grains with transactional state.
    /// </summary>
    /// <remarks>
    /// Each grain's state is one document, with the ID <c>TransactionalStates/{ServiceId}/{stateName}/{hash}</c>, where
    /// the hash is the SHA-256 of the grain ID in lower-case hex: document IDs are case-insensitive, while grain IDs are
    /// case-sensitive and unbounded. <see cref="ClusterOptions.ServiceId"/> is kept across deployments, so the state is too.
    /// </remarks>
    public sealed class RavenDbTransactionalStateStorageFactory
        : ITransactionalStateStorageFactory, ILifecycleParticipant<ISiloLifecycle>, IDisposable
    {
        private readonly string _name;
        private readonly RavenDbTransactionalStateOptions _options;
        private readonly string _serviceId;
        private readonly JsonSerializer _orleansJson;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<RavenDbTransactionalStateStorageFactory> _logger;
        private IDocumentStore? _documentStore;
        private string? _databaseName;
        private bool _ownsDocumentStore;
        private bool _disposed;

        /// <summary>
        /// Creates the factory of the named transactional state storage from its registered options.
        /// </summary>
        /// <param name="services">The service provider.</param>
        /// <param name="name">The transactional state storage name.</param>
        /// <returns>The factory.</returns>
        public static RavenDbTransactionalStateStorageFactory Create(IServiceProvider services, string name)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(name);

            return ActivatorUtilities.CreateInstance<RavenDbTransactionalStateStorageFactory>(
                services,
                name,
                services.GetRequiredService<IOptionsMonitor<RavenDbTransactionalStateOptions>>().Get(name));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbTransactionalStateStorageFactory"/> class.
        /// </summary>
        /// <param name="name">The transactional state storage name.</param>
        /// <param name="options">The options.</param>
        /// <param name="clusterOptions">The cluster options; documents are scoped by <see cref="ClusterOptions.ServiceId"/>.</param>
        /// <param name="services">The service provider, for Orleans' JSON settings.</param>
        /// <param name="loggerFactory">The logger factory.</param>
        public RavenDbTransactionalStateStorageFactory(
            string name,
            RavenDbTransactionalStateOptions options,
            IOptions<ClusterOptions> clusterOptions,
            IServiceProvider services,
            ILoggerFactory loggerFactory)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(clusterOptions);
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(loggerFactory);

            _name = name;
            _options = options;
            _serviceId = clusterOptions.Value.ServiceId;
            // The states, the metadata and the participants can hold grain IDs and grain references, which need Orleans'
            // converters. Type names are written only where the declared type isn't enough (TypeNameHandling.All would
            // add one to every object, tie the stored data to the class names and accept only types known to Orleans).
            var jsonSettings = TransactionalStateFactory.GetJsonSerializerSettings(services);
            jsonSettings.TypeNameHandling = TypeNameHandling.Auto;
            _orleansJson = JsonSerializer.Create(jsonSettings);
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<RavenDbTransactionalStateStorageFactory>();
        }

        /// <inheritdoc />
        public ITransactionalStateStorage<TState> Create<TState>(string stateName, IGrainContext context)
            where TState : class, new()
        {
            ArgumentNullException.ThrowIfNull(stateName);
            ArgumentNullException.ThrowIfNull(context);
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_documentStore is null || _databaseName is null)
                throw new InvalidOperationException($"{nameof(RavenDbTransactionalStateStorageFactory)} '{_name}' is not initialized.");

            var grainId = context.GrainId;
            return new RavenDbTransactionalStateStorage<TState>(
                _documentStore,
                _databaseName,
                GrainIdHash.AppendTo($"{TransactionalStateDocument.CollectionName}/{_serviceId}/{stateName}/", grainId),
                grainId,
                _options.UseClusterWideTransactions,
                _orleansJson,
                _loggerFactory.CreateLogger<RavenDbTransactionalStateStorage<TState>>());
        }

        /// <inheritdoc />
        public void Participate(ISiloLifecycle lifecycle)
        {
            ArgumentNullException.ThrowIfNull(lifecycle);
            lifecycle.Subscribe(
                OptionFormattingUtilities.Name<RavenDbTransactionalStateStorageFactory>(_name),
                ServiceLifecycleStage.RuntimeInitialize,
                Initialize);
        }

        /// <summary>
        /// Connects to RavenDB and creates the database if <see cref="RavenDbOptions.EnsureDatabaseExists"/> is set.
        /// </summary>
        public async Task Initialize(CancellationToken cancellationToken = default)
        {
            if (_options.DocumentStore is not null)
            {
                _documentStore = _options.DocumentStore;
            }
            else
            {
                _documentStore = new DocumentStore
                {
                    Database = _options.DatabaseName,
                    Urls = _options.Urls,
                    Certificate = _options.Certificate,
                    Conventions = _options.Conventions
                }.Initialize();
                _ownsDocumentStore = true;
            }

            // Like the validator, an empty DatabaseName means "not set".
            _databaseName = string.IsNullOrEmpty(_options.DatabaseName) ? _documentStore.Database : _options.DatabaseName;

            if (_options.EnsureDatabaseExists)
                await RavenDbDatabaseInitializer.EnsureDatabaseExistsAsync(_documentStore, _databaseName, cancellationToken);

            _logger.LogInformation(
                "RavenDB transactional state storage '{Name}' initialized on database {Database} (cluster-wide transactions: {UseClusterWideTransactions}).",
                _name, _databaseName, _options.UseClusterWideTransactions);
        }

        /// <summary>
        /// Disposes the document store if this factory created it.
        /// </summary>
        public void Dispose()
        {
            if (_ownsDocumentStore)
                _documentStore?.Dispose();

            _documentStore = null;
            _disposed = true;
        }
    }
}
