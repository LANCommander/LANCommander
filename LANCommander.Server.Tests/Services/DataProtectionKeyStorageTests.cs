using LANCommander.SDK;
using LANCommander.Server.Services.Events;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// These tests change an environment variable, which is process-wide, so they run on their own.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DataProtectionKeyStorageCollection
{
    public const string Name = "DataProtectionKeyStorage";
}

[Collection(DataProtectionKeyStorageCollection.Name)]
public sealed class DataProtectionKeyStorageTests : IDisposable
{
    private const string ContainerVariable = "DOTNET_RUNNING_IN_CONTAINER";

    private readonly string? _original = Environment.GetEnvironmentVariable(ContainerVariable);

    public void Dispose() => Environment.SetEnvironmentVariable(ContainerVariable, _original);

    [Fact]
    public void KeysAreStoredInTheDataDirectoryInAContainer()
    {
        Environment.SetEnvironmentVariable(ContainerVariable, "true");

        using var services = new ServiceCollection().AddLogging().AddServerEvents().BuildServiceProvider();

        services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository
            .ShouldBeOfType<FileSystemXmlRepository>()
            .Directory.FullName.ShouldBe(AppPaths.GetConfigPath("DataProtection-Keys"));
    }
}
