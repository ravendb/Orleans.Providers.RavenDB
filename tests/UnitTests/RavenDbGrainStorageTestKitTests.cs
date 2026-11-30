using Orleans.Hosting;
using Orleans.Persistence.TestKit;
using Orleans.Providers.RavenDb.StorageProviders;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;
using UnitTests.Infrastructure;
using Xunit;

namespace UnitTests;

/// <summary>
/// Orleans' grain storage conformance tests (Orleans.Persistence.TestKit), run against RavenDbGrainStorage
/// on the embedded RavenDB server the other tests use.
/// </summary>
public class RavenDbGrainStorageTestKitTests : GrainStorageTestRunner, IClassFixture<RavenDbGrainStorageTestKitTests.Fixture>
{
    public class Fixture : GrainStorageTestFixture, IAsyncLifetime
    {
        private readonly string _databaseName = Guid.NewGuid().ToString();

        protected override string StorageProviderName => "RavenDbTestKitStorage";

        protected override void ConfigureSilo(ISiloBuilder siloBuilder)
        {
            // The provider creates the database on startup (EnsureDatabaseExists is on by default).
            siloBuilder.AddRavenDbGrainStorage(StorageProviderName, options =>
            {
                options.DatabaseName = _databaseName;
                options.Urls = [RavenDbFixture.ServerUrl.AbsoluteUri];
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();

            using var store = new DocumentStore { Urls = [RavenDbFixture.ServerUrl.AbsoluteUri] }.Initialize();
            await store.Maintenance.Server.SendAsync(new DeleteDatabasesOperation(_databaseName, hardDelete: true));
        }
    }

    public RavenDbGrainStorageTestKitTests(Fixture fixture)
        : base(fixture.Storage)
    {
    }

    [Fact]
    public override Task PersistenceStorage_WriteReadIdCyrillic() => base.PersistenceStorage_WriteReadIdCyrillic();

    [Fact]
    public override Task PersistenceStorage_WriteDuplicateFailsWithInconsistentStateException() => base.PersistenceStorage_WriteDuplicateFailsWithInconsistentStateException();

    [Fact]
    public override Task PersistenceStorage_WriteInconsistentFailsWithInconsistentStateException() => base.PersistenceStorage_WriteInconsistentFailsWithInconsistentStateException();

    [Fact]
    public override Task PersistenceStorage_WriteReadWriteReadStatesInParallel() => base.PersistenceStorage_WriteReadWriteReadStatesInParallel();

    [Fact]
    public override Task PersistenceStorage_ReadNonExistentState() => base.PersistenceStorage_ReadNonExistentState();

    [Fact]
    public override Task PersistenceStorage_WriteClearWrite() => base.PersistenceStorage_WriteClearWrite();

    [Fact]
    public override Task PersistenceStorage_WriteClearRead() => base.PersistenceStorage_WriteClearRead();

    [Fact]
    public override Task PersistenceStorage_WriteRead_StringKey() => base.PersistenceStorage_WriteRead_StringKey();

    [Fact]
    public override Task PersistenceStorage_WriteRead_IntegerKey() => base.PersistenceStorage_WriteRead_IntegerKey();

    [Fact]
    public override Task PersistenceStorage_ETagChangesOnWrite() => base.PersistenceStorage_ETagChangesOnWrite();

    [Fact]
    public override Task PersistenceStorage_ClearBeforeWrite() => base.PersistenceStorage_ClearBeforeWrite();

    [Fact]
    public override Task PersistenceStorage_ClearStateDoesNotNullifyState() => base.PersistenceStorage_ClearStateDoesNotNullifyState();

    [Fact]
    public override Task PersistenceStorage_ClearUpdatesETag() => base.PersistenceStorage_ClearUpdatesETag();

    [Fact]
    public override Task PersistenceStorage_ReadAfterClear() => base.PersistenceStorage_ReadAfterClear();

    [Fact]
    public override Task PersistenceStorage_MultipleClearOperations() => base.PersistenceStorage_MultipleClearOperations();

    [Fact]
    public override Task PersistenceStorage_ReadNonExistentStateHasNonNullState() => base.PersistenceStorage_ReadNonExistentStateHasNonNullState();

    [Fact]
    public override Task PersistenceStorage_StateNamesUseIndependentRecords() => base.PersistenceStorage_StateNamesUseIndependentRecords();

    [Fact]
    public override Task PersistenceStorage_ClearInconsistentFailsWithInconsistentStateException() => base.PersistenceStorage_ClearInconsistentFailsWithInconsistentStateException();

    [Fact]
    public override Task PersistenceStorage_WriteReadClearReadCycle() => base.PersistenceStorage_WriteReadClearReadCycle();

    [Fact]
    public override Task PersistenceStorage_WriteWithSameValuesUpdatesETag() => base.PersistenceStorage_WriteWithSameValuesUpdatesETag();

    /// <summary>
    /// Generated sequences of read, write and clear, checked against Orleans' behavioral model.
    /// </summary>
    [Fact]
    public Task GrainStorage_ModelBasedGeneratedConformance()
        => new GrainStorageModelBasedTestRunner(Storage, "RavenDb").RunGeneratedConformanceTests(TestContext.Current.CancellationToken);
}
