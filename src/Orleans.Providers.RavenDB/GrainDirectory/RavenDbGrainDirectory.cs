using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Runtime;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.CompareExchange;
using Raven.Client.Exceptions;

namespace Orleans.Providers.RavenDb.GrainDirectory
{
    /// <summary>
    /// A grain directory that stores each registration as a RavenDB compare-exchange value.
    /// </summary>
    /// <remarks>
    /// Compare-exchange values are written through the RavenDB cluster's consensus, so two silos that register the same
    /// grain at the same time get the same winner even when they talk to different nodes of a multi-node database.
    /// The key is <c>{ClusterId}/directory/{hash}</c>, where the hash is the SHA-256 of the grain ID in lower-case hex:
    /// compare-exchange keys are case-insensitive and limited to 512 bytes, while grain IDs are case-sensitive and unbounded.
    /// </remarks>
    public class RavenDbGrainDirectory : IGrainDirectory, ILifecycleParticipant<ISiloLifecycle>, IDisposable
    {
        // A conditional put fails only when another silo changed the same entry in between, so a few attempts are plenty.
        private const int MaxRegisterAttempts = 5;
        private const int StackallocThreshold = 512;

        private readonly RavenDbGrainDirectoryOptions _options;
        private readonly ILogger<RavenDbGrainDirectory> _logger;
        private readonly string _keyPrefix;
        private IDocumentStore? _documentStore;
        private bool _ownsDocumentStore;
        private OperationExecutor? _operations;
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbGrainDirectory"/> class.
        /// </summary>
        /// <param name="options">The RavenDB grain directory options.</param>
        /// <param name="clusterOptions">The cluster options; entries are scoped by <see cref="ClusterOptions.ClusterId"/>.</param>
        /// <param name="logger">The logger.</param>
        public RavenDbGrainDirectory(
            RavenDbGrainDirectoryOptions options,
            IOptions<ClusterOptions> clusterOptions,
            ILogger<RavenDbGrainDirectory> logger)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(clusterOptions);
            ArgumentNullException.ThrowIfNull(logger);

            _options = options;
            _logger = logger;
            _keyPrefix = $"{clusterOptions.Value.ClusterId}/directory/";
        }

        private OperationExecutor Operations
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _operations ?? throw new InvalidOperationException($"{nameof(RavenDbGrainDirectory)} is not initialized.");
            }
        }

        /// <inheritdoc />
        public Task<GrainAddress?> Register(GrainAddress address) => Register(address, null, CancellationToken.None);

        /// <inheritdoc />
        public Task<GrainAddress?> Register(GrainAddress address, CancellationToken cancellationToken) =>
            Register(address, null, cancellationToken);

        /// <inheritdoc />
        public Task<GrainAddress?> Register(GrainAddress address, GrainAddress? previousAddress) =>
            Register(address, previousAddress, CancellationToken.None);

        /// <summary>
        /// Registers <paramref name="address"/> if the grain has no entry, or replaces the entry when it is
        /// <paramref name="previousAddress"/> (compared by activation ID). Otherwise leaves the entry unchanged.
        /// </summary>
        /// <returns>The entry that is registered after the call.</returns>
        public async Task<GrainAddress?> Register(GrainAddress address, GrainAddress? previousAddress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(address);

            var key = GetKey(address.GrainId);
            var entry = GrainDirectoryEntry.From(address);
            var previousActivationId = previousAddress?.ActivationId.ToParsableString();

            // Index 0 means "create only if the key does not exist"; any other index means "replace only that version".
            long index = 0;

            // To replace the previous activation, start from the index of its entry, so the common case is a single write.
            // The read only picks the first index: every decision below comes from the result of a put.
            if (previousActivationId is not null)
            {
                var current = await SendAsync(
                    new GetCompareExchangeValueOperation<GrainDirectoryEntry>(key),
                    nameof(Register),
                    address.GrainId,
                    cancellationToken);

                if (current?.Value?.ActivationId == previousActivationId)
                    index = current.Index;
            }

            for (var attempt = 0; attempt < MaxRegisterAttempts; attempt++)
            {
                var result = await SendAsync(
                    new PutCompareExchangeValueOperation<GrainDirectoryEntry>(key, entry, index),
                    nameof(Register),
                    address.GrainId,
                    cancellationToken);

                if (result.Successful)
                    return address;

                // A failed put returns the current entry; no entry means it was removed since our last attempt.
                if (result.Value is null)
                {
                    index = 0;
                    continue;
                }

                if (previousActivationId is null || result.Value.ActivationId != previousActivationId)
                    return result.Value.ToGrainAddress(address.GrainId);

                index = result.Index;
            }

            throw new OrleansException($"Failed to register {address.GrainId} after {MaxRegisterAttempts} attempts: the entry kept changing.");
        }

        /// <inheritdoc />
        public Task Unregister(GrainAddress address) => Unregister(address, CancellationToken.None);

        /// <summary>
        /// Removes the grain's entry if it still points to the activation of <paramref name="address"/>.
        /// </summary>
        public async Task Unregister(GrainAddress address, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(address);

            var key = GetKey(address.GrainId);
            var current = await SendAsync(
                new GetCompareExchangeValueOperation<GrainDirectoryEntry>(key),
                nameof(Unregister),
                address.GrainId,
                cancellationToken);

            if (current?.Value is null || current.Value.ActivationId != address.ActivationId.ToParsableString())
                return;

            // If the delete fails, the entry changed after the read and now belongs to another activation.
            await SendAsync(
                new DeleteCompareExchangeValueOperation<GrainDirectoryEntry>(key, current.Index),
                nameof(Unregister),
                address.GrainId,
                cancellationToken);
        }

        /// <inheritdoc />
        public Task<GrainAddress?> Lookup(GrainId grainId) => Lookup(grainId, CancellationToken.None);

        /// <inheritdoc />
        public async Task<GrainAddress?> Lookup(GrainId grainId, CancellationToken cancellationToken)
        {
            var current = await SendAsync(
                new GetCompareExchangeValueOperation<GrainDirectoryEntry>(GetKey(grainId)),
                nameof(Lookup),
                grainId,
                cancellationToken);

            return current?.Value?.ToGrainAddress(grainId);
        }

        /// <summary>
        /// Does nothing: Orleans replaces or removes an entry that points to a dead silo when it next registers or looks up
        /// that grain.
        /// </summary>
        public Task UnregisterSilos(List<SiloAddress> siloAddresses) => Task.CompletedTask;

        /// <inheritdoc />
        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(nameof(RavenDbGrainDirectory), ServiceLifecycleStage.RuntimeInitialize, Initialize);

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

            var databaseName = _options.DatabaseName ?? _documentStore.Database;
            _operations = _documentStore.Operations.ForDatabase(databaseName);

            if (_options.EnsureDatabaseExists)
            {
                await RavenDbDatabaseInitializer.EnsureDatabaseExistsAsync(
                    _documentStore,
                    databaseName,
                    cancellationToken);
            }

            _logger.LogInformation("RavenDB grain directory initialized for key prefix {KeyPrefix}.", _keyPrefix);
        }

        /// <summary>
        /// Disposes the document store if this directory created it.
        /// </summary>
        public void Dispose()
        {
            if (_ownsDocumentStore)
                _documentStore?.Dispose();

            _documentStore = null;
            _operations = null;
            _disposed = true;
        }

        // Logs a RavenDB failure and rethrows it as an OrleansException, like the other providers in this package.
        private async Task<TResult> SendAsync<TResult>(
            IOperation<TResult> operation,
            string directoryOperation,
            GrainId grainId,
            CancellationToken cancellationToken)
        {
            try
            {
                return await Operations.SendAsync(operation, token: cancellationToken);
            }
            catch (RavenException ex)
            {
                _logger.LogError(ex, "RavenDB grain directory {Operation} failed for GrainId={GrainId}", directoryOperation, grainId);
                throw new OrleansException($"RavenDB grain directory {directoryOperation} failed for grain {grainId}.", ex);
            }
        }

        // The hash input is the grain ID's raw bytes: its type, '/', then its key.
        private string GetKey(GrainId grainId)
        {
            var type = grainId.Type.AsSpan();
            var grainKey = grainId.Key.AsSpan();
            var length = type.Length + 1 + grainKey.Length;

            byte[]? rented = null;
            Span<byte> buffer = length <= StackallocThreshold
                ? stackalloc byte[length]
                : rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                type.CopyTo(buffer);
                buffer[type.Length] = (byte)'/';
                grainKey.CopyTo(buffer[(type.Length + 1)..]);

                Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                SHA256.HashData(buffer[..length], hash);

                Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
                Convert.TryToHexStringLower(hash, hex, out _);

                return string.Concat(_keyPrefix.AsSpan(), hex);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
