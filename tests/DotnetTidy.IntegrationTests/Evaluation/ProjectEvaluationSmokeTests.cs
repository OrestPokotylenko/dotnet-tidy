using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Evaluation;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class ProjectEvaluationSmokeTests
{
    private const string PackageId = "DotnetTidy.Test.Dependency";
    private const string PackageVersion = "1.0.0";

    [Fact]
    public async Task RestoreAndEvaluate_WithIsolatedFeed_ReturnsPackageMetadata()
    {
        using TemporaryDotnetWorkspace workspace = new();

        TemporaryProject packageProject =
            TemporaryProject.CreatePackageProject(
                workspace.RootPath,
                PackageId,
                PackageVersion);

        await workspace.CreatePackageAsync(
            packageProject,
            TestContext.Current.CancellationToken);

        TemporaryProject consumerProject =
            TemporaryProject.CreateConsumerProject(
                workspace.RootPath,
                PackageId,
                PackageVersion);

        DotnetCommandResult restore =
            await workspace.RestoreAsync(
                consumerProject,
                TestContext.Current.CancellationToken);

        restore.EnsureSuccess();

        Assert.True(File.Exists(consumerProject.AssetsFilePath));
        Assert.True(File.Exists(Path.Combine(
            consumerProject.DirectoryPath,
            "packages.lock.json")));
        Assert.True(Directory.Exists(Path.Combine(
            workspace.PackageCachePath,
            PackageId.ToLowerInvariant(),
            PackageVersion)));

        EvaluatedProject project =
            ProjectEvaluator.Evaluate(consumerProject.ProjectPath);

        Assert.Equal(consumerProject.ProjectPath, project.Path);

        EvaluatedTargetFramework framework =
            Assert.Single(project.TargetFrameworks);

        Assert.Equal("net10.0", framework.TargetFramework);
        Assert.Equal(consumerProject.AssetsFilePath, framework.AssetsFilePath);

        PackageReference package = Assert.Single(
            framework.PackageReferences,
            reference => reference.Id == PackageId);

        Assert.Equal(PackageVersion, package.Version);
        Assert.Equal(consumerProject.ProjectPath, package.DefiningProjectPath);
    }
}
