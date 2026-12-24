using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;
using Raven.Embedded;
using Xunit;

namespace UnitTests.Infrastructure;

/// <summary>
/// Provides a fresh database on the shared embedded RavenDB server, without starting an Orleans test cluster.
/// </summary>
public sealed class RavenDbGrainDirectoryFixture : IAsyncLifetime
{
    public IDocumentStore DocumentStore { get; private set; } = null!;

    public ValueTask InitializeAsync()
    {
        // Touching the URL runs RavenDbFixture's static constructor, which starts the shared embedded server.
        _ = RavenDbFixture.ServerUrl;
        DocumentStore = EmbeddedServer.Instance.GetDocumentStore(Guid.NewGuid().ToString());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        DocumentStore.Maintenance.Server.Send(new DeleteDatabasesOperation(DocumentStore.Database, hardDelete: true));
        DocumentStore.Dispose();
        return ValueTask.CompletedTask;
    }
}
