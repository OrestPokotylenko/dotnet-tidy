using DotnetTidy.Core.Evaluation;

namespace DotnetTidy.IntegrationTests.Infrastructure;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MSBuildIntegrationCollectionDefinition
    : ICollectionFixture<MSBuildIntegrationFixture>
{
    public const string Name = "MSBuild integration";
}

public sealed class MSBuildIntegrationFixture
{
    public MSBuildIntegrationFixture()
    {
        MSBuildInitializer.Initialize(
            Path.Combine(RepositoryLayout.Root, "DotnetTidy.slnx"));
    }
}
