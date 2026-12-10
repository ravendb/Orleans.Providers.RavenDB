using Raven.Embedded;
using UnitTests.Infrastructure;
using Xunit;

[assembly: AssemblyFixture(typeof(EmbeddedServerAssemblyFixture))]

namespace UnitTests.Infrastructure;

/// <summary>
/// Stops the embedded RavenDB server after the last test, so no server threads keep the test process alive.
/// The server itself is started on first use by <see cref="RavenDbFixture"/>.
/// </summary>
public sealed class EmbeddedServerAssemblyFixture : IDisposable
{
    public void Dispose() => EmbeddedServer.Instance.Dispose();
}
