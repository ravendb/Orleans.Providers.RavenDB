using System.Linq.Expressions;
using Microsoft.Extensions.Logging;
using Orleans.Providers.RavenDb.Configuration;
using Raven.Client.Documents;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Queries;
using Raven.Client.Documents.Queries.TimeSeries;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Documents;
using Raven.Client.ServerWide;
using Raven.Client.ServerWide.Operations;

namespace Orleans.Providers.RavenDb.Membership;

/// <summary>
/// Implements the Orleans <see cref="IMembershipTable"/> interface using RavenDB as the storage provider.
/// Responsible for managing silo membership entries and the global membership table version.
/// </summary>
public class RavenDbMembershipTable : IMembershipTable
{
    private IDocumentStore? _documentStore;
    private readonly RavenDbMembershipOptions _options;
    private readonly ILogger<RavenDbMembershipTable> _logger;
    private readonly string? _databaseName;
    private readonly string _clusterId;
    private readonly string _serviceId;
    private string? _readRowQuery;

    // Heartbeats are stored in a time series on the silo's document, not in the document itself. Appending to an existing
    // time series doesn't change the document's change vector, so a heartbeat leaves the row ETag that Orleans read before
    // it valid. Creating a time series does change the document (its metadata lists the series), so InsertRow creates it
    // in the same save as the document.
    private const string HeartbeatTimeSeries = "IAmAlive";

    // How many times ReadAll retries when a write lands between its reads (the same limit as Orleans' Cosmos provider).
    private const int MaxReadAllAttempts = 5;

    // Projects each silo document with its change vector and its latest heartbeat, so a read needs one request.
    private static readonly Expression<Func<MembershipEntryDocument, MembershipRow>> ToMembershipRow = m => new MembershipRow
    {
        Document = m,
        ChangeVector = RavenQuery.Metadata(m)["@change-vector"].ToString()!,
        LatestHeartbeat = RavenQuery.TimeSeries(m, HeartbeatTimeSeries).Select(x => x.Max()).ToList()
    };

    public RavenDbMembershipTable(RavenDbMembershipOptions options,
        ILogger<RavenDbMembershipTable> logger)
    {
        _options = options;
        _logger = logger;
        _databaseName = options.DatabaseName;
        _clusterId = options.ClusterId ?? Guid.NewGuid().ToString();
        _serviceId = options.ServiceId ?? _clusterId; // use ClusterId as default ServiceId if not provided
    }

    private async Task InitializeDocumentStoreAsync(CancellationToken cancellationToken)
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
                _documentStore = new DocumentStore
                {
                    Database = _options.DatabaseName,
                    Urls = _options.Urls,
                    Certificate = _options.Certificate,
                    Conventions = _options.Conventions
                }.Initialize();

                _logger.LogInformation("RavenDB Membership Table DocumentStore initialized successfully.");
            }

            if (_options.EnsureDatabaseExists)
            {
                await RavenDbDatabaseInitializer.EnsureDatabaseExistsAsync(
                    _documentStore,
                    _options.DatabaseName!,
                    cancellationToken);
            }

            var indexes = await _documentStore.Maintenance.SendAsync(new GetIndexNamesOperation(0, int.MaxValue), cancellationToken);
            if (indexes.Contains(nameof(MembershipByClusterIdAliveTimeStatusAndPort)) == false)
                await new MembershipByClusterIdAliveTimeStatusAndPort().ExecuteAsync(_documentStore, token: cancellationToken);

        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, $"Failed to initialize RavenDB DocumentStore. Exception={ex}");
            throw;
        }
    }

    [Obsolete("Use InitializeMembershipTableAsync instead.")]
    public Task InitializeMembershipTable(bool tryInitTable) => InitializeMembershipTableAsync(tryInitTable, CancellationToken.None);

    public async Task InitializeMembershipTableAsync(bool tryInitTable, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Initializing RavenDB Membership Table for ClusterId={ClusterId}", _options.ClusterId);
        try
        {
            await InitializeDocumentStoreAsync(cancellationToken);

            if (tryInitTable)
            {
                using var session = _documentStore!.OpenAsyncSession(_databaseName);
                // Check for existing entries or ensure the database exists
                var count = await session.Query<MembershipEntryDocument, MembershipByClusterIdAliveTimeStatusAndPort>()
                    .Where(x => x.ClusterId == _clusterId && x.ServiceId == _serviceId)
                    .CountAsync(cancellationToken);

                _logger.LogInformation($"Existing membership entries: {count}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error initializing RavenDB Membership Table for ClusterId={ClusterId}", _options.ClusterId);
            throw new OrleansException($"Failed to initialize RavenDB Membership Table for ClusterId={_options.ClusterId}. Exception={ex}");
        }

    }

    /// <summary>
    /// Reads the membership entry corresponding to the given <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The <see cref="SiloAddress"/> of the entry to read.</param>
    /// <returns>The membership data including table version and ETags.</returns>
    [Obsolete("Use ReadRowAsync instead.")]
    public Task<MembershipTableData> ReadRow(SiloAddress key) => ReadRowAsync(key, CancellationToken.None);

    /// <inheritdoc cref="ReadRow(SiloAddress)"/>
    public async Task<MembershipTableData> ReadRowAsync(SiloAddress key, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Reading membership entry for SiloAddress={SiloAddress}", key);

        try
        {
            using var session = _documentStore!.OpenAsyncSession(_databaseName);

            // One query reads the table version and the silo row in one read transaction, so they always match.
            var results = await session.Advanced.AsyncRawQuery<ReadRowResult>(GetReadRowQuery())
                .AddParameter("tableId", GetTableVersionDocId())
                .AddParameter("siloId", GetDocumentId(key))
                .ToListAsync(cancellationToken);

            // No table version document yet: InsertRow creates it with the first row, so there are no rows either.
            if (results.Count == 0)
                return new MembershipTableData([], new TableVersion(0, "0"));

            var result = results[0];
            var tableVersion = new TableVersion(result.Table.Version, result.TableChangeVector);
            return new MembershipTableData(result.Row is null ? [] : ToEntriesWithETags([result.Row]), tableVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error reading membership entry for SiloAddress={SiloAddress}", key);
            throw new OrleansException($"Failed to read membership entry for SiloAddress={key}. Exception={ex}");
        }
    }

    /// <summary>
    /// Reads all membership entries from the table along with the current table version.
    /// </summary>
    [Obsolete("Use ReadAllAsync instead.")]
    public Task<MembershipTableData> ReadAll() => ReadAllAsync(CancellationToken.None);

    /// <inheritdoc cref="ReadAll()"/>
    public async Task<MembershipTableData> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Reading all membership entries for ClusterId={ClusterId}", _options.ClusterId);

        try
        {
            // The rows come from an index query and the table version from a separate load, so a write can land
            // between them. Every insert and update changes the table version document in the same transaction as
            // its row, so the rows match the table version when the version is the same before and after the query.
            for (var attempt = 0; attempt < MaxReadAllAttempts; attempt++)
            {
                var before = await ReadTableVersionAsync(cancellationToken);

                List<MembershipRow> rows;
                using (var session = _documentStore!.OpenAsyncSession(_databaseName))
                {
                    // The index must include every write made before the query, or a row written before the first
                    // version read could be missing.
                    rows = await session.Query<MembershipEntryDocument, MembershipByClusterIdAliveTimeStatusAndPort>()
                        .Customize(x => x.WaitForNonStaleResults())
                        .Where(m => m.ClusterId == _clusterId && m.ServiceId == _serviceId)
                        .Select(ToMembershipRow)
                        .ToListAsync(cancellationToken);
                }

                var after = await ReadTableVersionAsync(cancellationToken);
                if (before.VersionEtag == after.VersionEtag)
                    return new MembershipTableData(ToEntriesWithETags(rows), after);
            }

            throw new OrleansException(
                $"Unable to read a consistent membership view for ClusterId={_clusterId} after {MaxReadAllAttempts} attempts.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error reading all membership entries for ClusterId={ClusterId}", _options.ClusterId);
            throw new OrleansException($"Failed to read membership entries for ClusterId={_options.ClusterId}. Exception={ex}");
        }
    }

    /// <summary>
    /// Attempts to insert a new membership entry. Will fail if an entry already exists or version is outdated.
    /// </summary>
    [Obsolete("Use InsertRowAsync instead.")]
    public Task<bool> InsertRow(MembershipEntry entry, TableVersion tableVersion) => InsertRowAsync(entry, tableVersion, CancellationToken.None);

    /// <inheritdoc cref="InsertRow(MembershipEntry, TableVersion)"/>
    public async Task<bool> InsertRowAsync(MembershipEntry entry, TableVersion tableVersion, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Inserting membership entry for SiloAddress={SiloAddress}", entry.SiloAddress);

        try
        {
            using var session = _documentStore!.OpenAsyncSession(_databaseName);

            var versionDocId = GetTableVersionDocId();

            // Load the current TableVersion from RavenDB
            var storedVersionDoc = await session.LoadAsync<TableVersionDocument>(versionDocId, cancellationToken);

            // The table must still be at the version Orleans read. Without a table version document, reads report the ETag "0".
            var currentTableEtag = storedVersionDoc is null ? "0" : session.Advanced.GetChangeVectorFor(storedVersionDoc);
            if (currentTableEtag != tableVersion.VersionEtag)
            {
                _logger.LogWarning("InsertRow failed: the table ETag changed since it was read. Provided={Provided}, Current={Current}",
                    tableVersion.VersionEtag, currentTableEtag);
                return false;
            }

            var versionDoc = storedVersionDoc ?? new TableVersionDocument
            {
                DeploymentId = versionDocId,
                Version = 0
            };

            // Ensure the provided TableVersion is greater than the stored version
            if (versionDoc.Version > 0 &&
                tableVersion.Version <= versionDoc.Version)
            {
                _logger.LogWarning("InsertRow failed due to outdated version. Provided={Provided}, Current={Current}",
                    tableVersion.Version, versionDoc.Version);
                return false; // Reject insert if version is outdated
            }

            var docId = GetDocumentId(entry.SiloAddress);

            // Check for duplicate silo entry
            var exists = await session.Advanced.ExistsAsync(docId, cancellationToken);
            if (exists)
            {
                _logger.LogWarning("InsertRow failed: Duplicate entry for SiloAddress {SiloAddress}", entry.SiloAddress);
                return false;
            }

            // The new row document must not exist yet, and the table document must not change after we loaded it.
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
            if (_options.WaitForIndexesAfterSaveChanges)
                session.Advanced.WaitForIndexesAfterSaveChanges();

            // Insert the new membership entry
            var document = ToDocument(entry);
            document.ClusterId = _clusterId;
            await session.StoreAsync(document, docId, cancellationToken);
            AppendHeartbeat(session, docId, entry.IAmAliveTime); // creates the heartbeat series with the document

            // Update the TableVersion
            versionDoc.Version = tableVersion.Version;
            await session.StoreAsync(versionDoc, versionDocId, cancellationToken);

            await session.SaveChangesAsync(cancellationToken);

            return true;
        }
        catch (ConcurrencyException)
        {
            // Another call inserted the row or changed the table first. Orleans re-reads the table and retries on false.
            _logger.LogDebug("InsertRow lost a concurrent write for SiloAddress={SiloAddress}", entry.SiloAddress);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error inserting membership entry for SiloAddress={SiloAddress}", entry.SiloAddress);
            throw new OrleansException($"Failed to insert membership entry for SiloAddress={entry.SiloAddress}. Exception={ex}");
        }

    }

    /// <summary>
    /// Updates an existing membership entry if the provided ETag and table version are valid.
    /// </summary>
    [Obsolete("Use UpdateRowAsync instead.")]
    public Task<bool> UpdateRow(MembershipEntry entry, string etag, TableVersion tableVersion)
        => UpdateRowAsync(entry, etag, tableVersion, CancellationToken.None);

    /// <inheritdoc cref="UpdateRow(MembershipEntry, string, TableVersion)"/>
    public async Task<bool> UpdateRowAsync(MembershipEntry entry, string etag, TableVersion tableVersion, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Updating membership entry for SiloAddress={SiloAddress}", entry.SiloAddress);

        try
        {
            var documentId = GetDocumentId(entry.SiloAddress);
            var tableVersionDocId = GetTableVersionDocId();

            using var session = _documentStore!.OpenAsyncSession(_databaseName);
            var document = await session.LoadAsync<MembershipEntryDocument>(documentId, builder => builder.IncludeDocuments(x => tableVersionDocId), cancellationToken);

            if (document == null || session.Advanced.GetChangeVectorFor(document) != etag)
                return false; // Document doesn't exist or ETag mismatch

            // Load the global TableVersion
            var versionDoc = await session.LoadAsync<TableVersionDocument>(tableVersionDocId, cancellationToken);

            // The table must still be at the version Orleans read.
            if (versionDoc != null && session.Advanced.GetChangeVectorFor(versionDoc) != tableVersion.VersionEtag)
            {
                _logger.LogWarning("UpdateRow failed: the table ETag changed since it was read. Provided={Provided}, Current={Current}",
                    tableVersion.VersionEtag, session.Advanced.GetChangeVectorFor(versionDoc));
                return false;
            }

            // Ensure the provided TableVersion is greater than the stored version
            if (versionDoc == null || tableVersion.Version <= versionDoc.Version)
            {
                _logger.LogWarning("UpdateRow failed: outdated table version. Provided={Provided}, Current={Current}",
                    tableVersion.Version, versionDoc?.Version);
                return false;
            }

            // The row and table documents must not change after we loaded them.
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
            if (_options.WaitForIndexesAfterSaveChanges)
                session.Advanced.WaitForIndexesAfterSaveChanges();

            // Update entry
            CopyEntryToDocument(entry, document);

            // Update global table version
            versionDoc.Version = tableVersion.Version;

            await session.SaveChangesAsync(cancellationToken);

            return true;
        }
        catch (ConcurrencyException)
        {
            // Another call changed the row or the table first. Orleans re-reads the table and retries on false.
            _logger.LogDebug("UpdateRow lost a concurrent write for SiloAddress={SiloAddress}", entry.SiloAddress);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error updating membership entry for SiloAddress={SiloAddress}", entry.SiloAddress);
            throw new OrleansException($"Failed to update membership entry for SiloAddress={entry.SiloAddress}. Exception={ex}");
        }
    }

    /// <summary>
    /// Updates the <c>IAmAliveTime</c> field for the given membership entry's silo.
    /// </summary>
    [Obsolete("Use UpdateIAmAliveAsync instead.")]
    public Task UpdateIAmAlive(MembershipEntry entry) => UpdateIAmAliveAsync(entry, CancellationToken.None);

    /// <inheritdoc cref="UpdateIAmAlive(MembershipEntry)"/>
    public async Task UpdateIAmAliveAsync(MembershipEntry entry, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Updating IAmAliveTime for SiloAddress={SiloAddress}", entry.SiloAddress);

        try
        {
            // Only the heartbeat time series changes. The document is neither loaded nor saved, so its change vector,
            // the row ETag, stays the same. No index reads the time series, so there is nothing to wait for.
            using var session = _documentStore!.OpenAsyncSession(_databaseName);
            AppendHeartbeat(session, GetDocumentId(entry.SiloAddress), entry.IAmAliveTime);
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (DocumentDoesNotExistException)
        {
            // The silo's row doesn't exist, so there is nothing to heartbeat (as when the row is missing on a load).
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error updating IAmAliveTime for SiloAddress={SiloAddress}", entry.SiloAddress);
            throw new OrleansException($"Failed to update IAmAliveTime for SiloAddress={entry.SiloAddress}. Exception={ex}");
        }

    }

    /// <summary>
    /// Deletes all membership entries for a given cluster.
    /// </summary>
    [Obsolete("Use DeleteMembershipTableEntriesAsync instead.")]
    public Task DeleteMembershipTableEntries(string clusterId) => DeleteMembershipTableEntriesAsync(clusterId, CancellationToken.None);

    /// <inheritdoc cref="DeleteMembershipTableEntries(string)"/>
    public async Task DeleteMembershipTableEntriesAsync(string clusterId, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting membership table entries for ClusterId={ClusterId}", clusterId);

        try
        {
            // Only this service's rows: other services may use the same ClusterId in the same database. Without a configured
            // ServiceId, rows use their ClusterId as ServiceId, so the same default applies to the cluster being deleted.
            var serviceId = _options.ServiceId ?? clusterId;

            using var session = _documentStore!.OpenAsyncSession(_databaseName);
            var entriesToDelete = await session.Query<MembershipEntryDocument, MembershipByClusterIdAliveTimeStatusAndPort>()
                .Where(e => e.ClusterId == clusterId && e.ServiceId == serviceId)
                .ToListAsync(cancellationToken);

            foreach (var entry in entriesToDelete)
            {
                session.Delete(entry);
            }

            var tableVersionDocId = $"TableVersion/{serviceId}/{clusterId}";
            session.Delete(tableVersionDocId);
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error deleting membership table entries for ClusterId={ClusterId}", clusterId);
            throw new OrleansException($"Failed to delete membership table entries for ClusterId={clusterId}. Exception={ex}");
        }
    }

    /// <summary>
    /// Cleans up entries for silos that are no longer active and whose <c>IAmAliveTime</c> is older than the cutoff.
    /// </summary>
    [Obsolete("Use CleanupDefunctSiloEntriesAsync instead.")]
    public Task CleanupDefunctSiloEntries(DateTimeOffset cutoff) => CleanupDefunctSiloEntriesAsync(cutoff, CancellationToken.None);

    /// <inheritdoc cref="CleanupDefunctSiloEntries(DateTimeOffset)"/>
    public async Task CleanupDefunctSiloEntriesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Cleaning up defunct silo entries before cutoff={Cutoff}", cutoff);

        try
        {
            using var session = _documentStore!.OpenAsyncSession(_databaseName);

            // Only Dead rows of this cluster and service, and only when everything recorded for the silo (start time,
            // alive time, latest heartbeat, suspicion votes) is older than the cutoff.
            var deadRows = await session.Query<MembershipEntryDocument, MembershipByClusterIdAliveTimeStatusAndPort>()
                .Where(e => e.ClusterId == _clusterId && e.ServiceId == _serviceId && e.Status == SiloStatus.Dead.ToString())
                .Select(ToMembershipRow)
                .ToListAsync(cancellationToken);

            foreach (var row in deadRows)
            {
                // The change vector makes the delete fail if the row changed since it was read.
                if (GetEffectiveUpdateTime(row.Document, GetLatestHeartbeat(row)) < cutoff.UtcDateTime)
                    session.Delete(GetDocumentId(SiloAddress.FromParsableString(row.Document.SiloAddress)), row.ChangeVector);
            }

            // Removing Dead rows leaves the table version unchanged: no live silo's view of the membership changes.
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (ConcurrencyException)
        {
            // A row changed after it was read, so nothing was deleted. The next cleanup pass reads the rows again.
            _logger.LogDebug("Cleanup of defunct silo entries lost a concurrent write; nothing was deleted");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error cleaning up defunct silo entries before cutoff={Cutoff}", cutoff);
            throw new OrleansException($"Failed to clean up defunct silo entries before cutoff={cutoff}. Exception={ex}");
        }
    }

    /// <summary>
    /// The last time anything was recorded for a silo: its start time, its alive time, its latest heartbeat or a
    /// suspicion vote against it.
    /// </summary>
    private static DateTime GetEffectiveUpdateTime(MembershipEntryDocument document, DateTime? latestHeartbeat)
    {
        var result = document.StartTime > document.IAmAliveTime ? document.StartTime : document.IAmAliveTime;
        if (latestHeartbeat > result)
            result = latestHeartbeat.Value;

        if (document.SuspectTimes is { } suspectTimes)
        {
            foreach (var suspectTime in suspectTimes)
            {
                var time = LogFormatter.ParseDate(suspectTime.IAmAliveTime);
                if (time > result)
                    result = time;
            }
        }

        return result;
    }

    /// <summary>
    /// Appends a heartbeat. The value is the heartbeat time in Unix milliseconds, so the Max() in
    /// <see cref="ToMembershipRow"/> returns the latest heartbeat even if heartbeats arrive out of order.
    /// </summary>
    private static void AppendHeartbeat(IAsyncDocumentSession session, string documentId, DateTime iAmAliveTime)
    {
        var utc = iAmAliveTime.ToUniversalTime();
        session.TimeSeriesFor(documentId, HeartbeatTimeSeries).Append(utc, (utc - DateTime.UnixEpoch).TotalMilliseconds);
    }

    /// <summary>
    /// Reads the table version document and one silo document in one query, so both come from one read transaction.
    /// The silo is loaded by document ID, not through the index, so a just-inserted row is never missed. The silo part
    /// has the same fields as <see cref="ToMembershipRow"/>.
    /// </summary>
    private string GetReadRowQuery()
    {
        return _readRowQuery ??=
            "declare timeseries latestHeartbeat(m) { from m." + HeartbeatTimeSeries + " select max() } " +
            $"from '{_documentStore!.Conventions.GetCollectionName(typeof(TableVersionDocument))}' as t " +
            "where id() = $tableId " +
            "load $siloId as m " +
            "select { Table: t, TableChangeVector: getMetadata(t)['@change-vector'], " +
            "Row: m ? { Document: m, ChangeVector: getMetadata(m)['@change-vector'], LatestHeartbeat: latestHeartbeat(m) } : null }";
    }

    /// <summary>
    /// Reads the table version in its own session, so each call gets the current version from the server
    /// instead of the copy a session already tracks.
    /// </summary>
    private async Task<TableVersion> ReadTableVersionAsync(CancellationToken cancellationToken)
    {
        using var session = _documentStore!.OpenAsyncSession(_databaseName);
        var versionDoc = await session.LoadAsync<TableVersionDocument>(GetTableVersionDocId(), cancellationToken);
        return versionDoc != null
            ? new TableVersion(versionDoc.Version, session.Advanced.GetChangeVectorFor(versionDoc))
            : new TableVersion(0, "0"); // Default if no version doc exists
    }

    private static List<Tuple<MembershipEntry, string>> ToEntriesWithETags(List<MembershipRow> rows)
    {
        var entries = new List<Tuple<MembershipEntry, string>>(rows.Count);
        foreach (var row in rows)
            entries.Add(Tuple.Create(ToMembershipEntry(row.Document, GetLatestHeartbeat(row)), row.ChangeVector));
        return entries;
    }

    private static DateTime? GetLatestHeartbeat(MembershipRow row)
    {
        var results = row.LatestHeartbeat?.Results;
        if (results is not { Length: > 0 } || results[0].Max is not { Length: > 0 } max)
            return null; // no heartbeat series, for example a row written by an older version of this provider

        return DateTime.UnixEpoch.AddMilliseconds(max[0]);
    }

    /// <param name="latestHeartbeat">The latest heartbeat in the time series, if any. The document's own
    /// <c>IAmAliveTime</c> comes from the last insert or update, so the later of the two is the silo's last sign of life.</param>
    private static MembershipEntry ToMembershipEntry(MembershipEntryDocument document, DateTime? latestHeartbeat)
    {
        return new MembershipEntry
        {
            SiloName = document.SiloName,
            SiloAddress = SiloAddress.FromParsableString(document.SiloAddress),
            HostName = document.HostName,
            Status = Enum.Parse<SiloStatus>(document.Status),
            ProxyPort = document.ProxyPort,
            StartTime = document.StartTime,
            IAmAliveTime = latestHeartbeat > document.IAmAliveTime ? latestHeartbeat.Value : document.IAmAliveTime,
            RoleName = document.RoleName,
            SuspectTimes = document.SuspectTimes?.Select(x => x.ToTuple()).ToList()
        };
    }

    /// <summary>
    /// One silo as returned by the read queries: the document, its change vector (the row ETag) and its latest heartbeat.
    /// </summary>
    private sealed class MembershipRow
    {
        public MembershipEntryDocument Document { get; set; } = null!;
        public string ChangeVector { get; set; } = null!;
        public TimeSeriesAggregationResult? LatestHeartbeat { get; set; }
    }

    /// <summary>
    /// The result of <see cref="GetReadRowQuery"/>: the table version document and, if it exists, the silo row.
    /// </summary>
    private sealed class ReadRowResult
    {
        public TableVersionDocument Table { get; set; } = null!;
        public string TableChangeVector { get; set; } = null!;
        public MembershipRow? Row { get; set; }
    }

    private MembershipEntryDocument ToDocument(MembershipEntry entry)
    {
        var document = new MembershipEntryDocument
        {
            ClusterId = _clusterId,
            ServiceId = _serviceId
        };
        CopyEntryToDocument(entry, document);
        return document;
    }

    /// <summary>
    /// Copies every field of a membership entry to its document. Inserts and updates share it, so both store the same fields.
    /// </summary>
    private static void CopyEntryToDocument(MembershipEntry entry, MembershipEntryDocument document)
    {
        document.SiloName = entry.SiloName;
        document.SiloAddress = entry.SiloAddress.ToParsableString();
        document.HostName = entry.HostName;
        document.Status = entry.Status.ToString();
        document.ProxyPort = entry.ProxyPort;
        document.StartTime = entry.StartTime.ToUniversalTime();
        document.IAmAliveTime = entry.IAmAliveTime.ToUniversalTime();
        document.RoleName = entry.RoleName;
        document.SuspectTimes = entry.SuspectTimes?.Select(SuspectTime.Create).ToList() ?? [];
    }

    /// <summary>
    /// Generates the document ID for a membership entry based on the silo address.
    /// </summary>
    private string GetDocumentId(SiloAddress siloAddress)
    {
        // For backward compatibility: if ServiceId == ClusterId, use old format
        if (_serviceId == _clusterId)
            return $"Membership/{_clusterId}/{siloAddress.ToParsableString()}";

        // New format to support multiple ServiceIds
        return $"Membership/{_serviceId}/{_clusterId}/{siloAddress.ToParsableString()}";
    }

    /// <summary>
    /// Generates the document ID for the global table version document.
    /// </summary>
    private string GetTableVersionDocId()
    {
        return $"TableVersion/{_serviceId}/{_clusterId}";
    }

    internal class MembershipByClusterIdAliveTimeStatusAndPort : AbstractIndexCreationTask<MembershipEntryDocument>
    {
        public MembershipByClusterIdAliveTimeStatusAndPort()
        {
            Map = documents => from membershipDoc in documents
                select new
                {
                    membershipDoc.ClusterId,
                    membershipDoc.IAmAliveTime,
                    membershipDoc.Status,
                    membershipDoc.ProxyPort,
                    membershipDoc.ServiceId
                };
        }
    }
}