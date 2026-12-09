using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Tests.Evaluation;

namespace DotnetTidy.Core.Tests.Dependencies;

[Collection(MSBuildEvaluationCollectionDefinition.Name)]
public sealed class AssetsFileValidatorTests
{
    [Fact]
    public void Validate_WithMatchingEvaluation_DoesNotThrow()
    {
        ValidationScenario scenario = CreateScenario();

        Exception? exception = Record.Exception(() =>
            AssetsFileValidator.Validate(
                scenario.LockFile,
                scenario.Project));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_WithDifferentProjectPath_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedProject project = scenario.Project with
        {
            Path = Path.Combine(
                Path.GetDirectoryName(scenario.Project.Path)!,
                "Other.csproj")
        };

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Equal(
            "Assets file belongs to a different project.",
            exception.Message);
    }

    [Fact]
    public void Validate_WithDifferentFrameworks_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                TargetFramework = "net9.0"
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            "target frameworks do not match",
            exception.Message);
    }

    [Fact]
    public void Validate_WithChangedPackageSet_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                PackageReferences = []
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains("Package references changed", exception.Message);
    }

    [Fact]
    public void Validate_WithChangedPackageVersion_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        PackageReference package =
            Assert.Single(framework.PackageReferences);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                PackageReferences =
                [
                    package with { Version = "2.0.0" }
                ]
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            $"Requested version of '{package.Id}' changed",
            exception.Message);
    }

    [Fact]
    public void Validate_WithChangedPackageAssets_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        PackageReference package =
            Assert.Single(framework.PackageReferences);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                PackageReferences =
                [
                    package with { ExcludeAssets = "compile" }
                ]
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            $"Asset metadata of '{package.Id}' changed",
            exception.Message);
    }

    [Fact]
    public void Validate_WithChangedProjectReferences_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                ProjectReferences = []
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains("Project references changed", exception.Message);
    }

    [Fact]
    public void Validate_WithChangedProjectReferenceAssets_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        ProjectReference reference =
            Assert.Single(framework.ProjectReferences);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                ProjectReferences =
                [
                    reference with { IncludeAssets = "runtime" }
                ]
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            "Asset metadata of project reference",
            exception.Message);
    }

    [Fact]
    public void Validate_WithMatchingCpmEvaluation_DoesNotThrow()
    {
        ValidationScenario scenario = CreateCpmScenario();

        Exception? exception = Record.Exception(() =>
            AssetsFileValidator.Validate(
                scenario.LockFile,
                scenario.Project));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_WithChangedCpmSettings_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateCpmScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                CentralPackageTransitivePinningEnabled = false
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            "Central package management settings changed",
            exception.Message);
    }

    [Fact]
    public void Validate_WithChangedCentralDeclarations_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateCpmScenario();
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                CentralPackageVersions =
                [
                    .. framework.CentralPackageVersions,
                    new CentralPackageVersion(
                        "Unused.Package",
                        "3.0.0",
                        "Directory.Packages.props")
                ]
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            "Central package declarations changed",
            exception.Message);
    }

    [Fact]
    public void Validate_WithDisabledVersionOverride_ThrowsInvalidDataException()
    {
        ValidationScenario scenario = CreateCpmScenario();
        scenario.RestoreMetadata.CentralPackageVersionOverrideDisabled = true;
        EvaluatedTargetFramework framework =
            Assert.Single(scenario.Project.TargetFrameworks);
        PackageReference package =
            Assert.Single(framework.PackageReferences);
        EvaluatedProject project = ReplaceFramework(
            scenario.Project,
            framework with
            {
                CentralPackageVersionOverrideEnabled = false,
                PackageReferences =
                [
                    package with { VersionOverride = "2.0.0" }
                ]
            });

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => AssetsFileValidator.Validate(scenario.LockFile, project));

        Assert.Contains(
            $"Version override is disabled for '{package.Id}'",
            exception.Message);
    }

    private static ValidationScenario CreateScenario()
    {
        return DependencyTestData.CreateValidationScenario(
            CreateProjectPath());
    }

    private static ValidationScenario CreateCpmScenario()
    {
        return DependencyTestData.CreateCpmValidationScenario(
            CreateProjectPath());
    }

    private static string CreateProjectPath()
    {
        return Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"),
            "Root.csproj");
    }

    private static EvaluatedProject ReplaceFramework(
        EvaluatedProject project,
        EvaluatedTargetFramework framework)
    {
        return project with { TargetFrameworks = [framework] };
    }
}
