using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans.GrainDirectory;
using Orleans.Providers.RavenDb.Configuration;
using Orleans.Providers.RavenDb.GrainDirectory;
using Orleans.Runtime;
using Raven.Client.Documents;
using Xunit;

namespace UnitTests;

public class RavenDbGrainDirectoryHostingTests
{
    [Fact]
    public void UseRavenDbGrainDirectoryAsDefault_RegistersTheDefaultDirectory()
    {
        using var documentStore = new DocumentStore();
        using var host = new HostBuilder()
            .UseOrleans(silo => silo.UseRavenDbGrainDirectoryAsDefault(options => options.DocumentStore = documentStore))
            .Build();

        var directory = host.Services.GetRequiredKeyedService<IGrainDirectory>(GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY);

        Assert.IsType<RavenDbGrainDirectory>(directory);
    }

    [Fact]
    public void AddRavenDbGrainDirectory_RegistersANamedDirectoryWithItsOwnOptions()
    {
        using var documentStore = new DocumentStore();
        using var host = new HostBuilder()
            .UseOrleans(silo => silo.AddRavenDbGrainDirectory("ravendb", options => options.DocumentStore = documentStore))
            .Build();

        Assert.IsType<RavenDbGrainDirectory>(host.Services.GetRequiredKeyedService<IGrainDirectory>("ravendb"));
        Assert.Same(documentStore, host.Services.GetRequiredService<IOptionsMonitor<RavenDbGrainDirectoryOptions>>().Get("ravendb").DocumentStore);
        Assert.Null(host.Services.GetKeyedService<IGrainDirectory>(GrainDirectoryAttribute.DEFAULT_GRAIN_DIRECTORY));
    }

    [Fact]
    public void ConfigurationProviderType_RegistersTheDirectoryAndBindsItsOptions()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orleans:GrainDirectory:ravendb:ProviderType"] = "RavenDbGrainDirectory",
            ["Orleans:GrainDirectory:ravendb:DatabaseName"] = "Directory",
            ["Orleans:GrainDirectory:ravendb:Urls:0"] = "http://127.0.0.1:1"
        });
        builder.UseOrleans();
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptionsMonitor<RavenDbGrainDirectoryOptions>>().Get("ravendb");

        Assert.IsType<RavenDbGrainDirectory>(host.Services.GetRequiredKeyedService<IGrainDirectory>("ravendb"));
        Assert.Equal("Directory", options.DatabaseName);
        Assert.NotNull(options.Urls);
        Assert.Equal(["http://127.0.0.1:1"], options.Urls);
    }

    [Fact]
    public void DatabaseResourceProviderType_ReadsTheConnectionStringOfTheServiceKey()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:raven"] = "Url=http://127.0.0.1:1;Database=Directory",
            ["Orleans:GrainDirectory:ravendb:ProviderType"] = "RavenDBDatabase",
            ["Orleans:GrainDirectory:ravendb:ServiceKey"] = "raven"
        });
        builder.UseOrleans();
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptionsMonitor<RavenDbGrainDirectoryOptions>>().Get("ravendb");

        Assert.IsType<RavenDbGrainDirectory>(host.Services.GetRequiredKeyedService<IGrainDirectory>("ravendb"));
        Assert.Equal("Directory", options.DatabaseName);
        Assert.NotNull(options.Urls);
        Assert.Equal(["http://127.0.0.1:1"], options.Urls);
    }

    [Fact]
    public void Validator_AcceptsADocumentStoreWithADefaultDatabase()
    {
        using var documentStore = new DocumentStore { Database = "Directory" };
        var validator = new RavenDbOptionsValidator<RavenDbGrainDirectoryOptions>(new RavenDbGrainDirectoryOptions { DocumentStore = documentStore }, "ravendb");

        validator.ValidateConfiguration();
    }

    [Fact]
    public void Validator_RequiresADatabaseWithADocumentStore()
    {
        using var documentStore = new DocumentStore();
        var validator = new RavenDbOptionsValidator<RavenDbGrainDirectoryOptions>(new RavenDbGrainDirectoryOptions { DocumentStore = documentStore }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.DatabaseName), exception.Message);
    }

    [Fact]
    public void Validator_RequiresDatabaseNameWithoutADocumentStore()
    {
        var validator = new RavenDbOptionsValidator<RavenDbGrainDirectoryOptions>(new RavenDbGrainDirectoryOptions { Urls = ["http://127.0.0.1:1"] }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.DatabaseName), exception.Message);
    }

    [Fact]
    public void Validator_RequiresUrlsWithoutADocumentStore()
    {
        var validator = new RavenDbOptionsValidator<RavenDbGrainDirectoryOptions>(new RavenDbGrainDirectoryOptions { DatabaseName = "Directory" }, "ravendb");

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RavenDbOptions.Urls), exception.Message);
    }
}
