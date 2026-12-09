using Orleans;
using Orleans.GrainDirectory;

namespace UnitTests.Grains;

public interface IDirectoryTestGrain : IGrainWithStringKey
{
    Task<string> GetActivationId();

    Task Deactivate();
}

[GrainDirectory(GrainDirectoryName = DirectoryName)]
public class DirectoryTestGrain : Grain, IDirectoryTestGrain
{
    public const string DirectoryName = "ravendb";

    public Task<string> GetActivationId() => Task.FromResult(GrainContext.ActivationId.ToParsableString());

    public Task Deactivate()
    {
        DeactivateOnIdle();
        return Task.CompletedTask;
    }
}
