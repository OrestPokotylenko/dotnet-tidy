using DotnetTidy.Core.Evaluation;

namespace DotnetTidy.Core.Tests.Evaluation;

[CollectionDefinition(Name)]
public sealed class MSBuildEvaluationCollectionDefinition
    : ICollectionFixture<MSBuildEvaluationFixture>
{
    public const string Name = "MSBuild evaluation";
}

public sealed class MSBuildEvaluationFixture
{
    public MSBuildEvaluationFixture()
    {
        string projectPath = Path.Combine(
            AppContext.BaseDirectory,
            "Evaluation",
            "TestData",
            "SingleTarget",
            "SingleTarget.csproj");

        MSBuildInitializer.Initialize(projectPath);
    }
}
