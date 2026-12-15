using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;

namespace DotnetTidy.Core.Tests.Evaluation;

[Collection(MSBuildEvaluationCollectionDefinition.Name)]
public sealed class ProjectEvaluatorTests : IDisposable
{
    private readonly string _testRoot;

    public ProjectEvaluatorTests()
    {
        string source = Path.Combine(
            AppContext.BaseDirectory,
            "Evaluation",
            "TestData");

        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"));

        CopyDirectory(source, _testRoot);
    }

    [Fact]
    public void Evaluate_WithSingleTargetProject_ReturnsEvaluatedMetadata()
    {
        string projectPath = GetProjectPath(
            "SingleTarget",
            "SingleTarget.csproj");

        EvaluatedProject project = ProjectEvaluator.Evaluate(projectPath);

        Assert.Equal(projectPath, project.Path);

        EvaluatedTargetFramework framework =
            Assert.Single(project.TargetFrameworks);

        Assert.Equal("net10.0", framework.TargetFramework);
        Assert.Equal("Debug", framework.Configuration);
        Assert.Equal("AnyCPU", framework.Platform);
        Assert.Equal(
            Path.Combine(
                Path.GetDirectoryName(projectPath)!,
                "obj",
                "project.assets.json"),
            framework.AssetsFilePath);
        Assert.False(framework.ManagePackageVersionsCentrally);
        Assert.False(framework.CentralPackageTransitivePinningEnabled);
        Assert.True(framework.CentralPackageVersionOverrideEnabled);
        Assert.Empty(framework.CentralPackageVersions);

        PackageReference package =
            Assert.Single(framework.PackageReferences);

        Assert.Equal("Example.Package", package.Id);
        Assert.Equal("1.2.3", package.Version);
        Assert.Null(package.VersionOverride);
        Assert.Equal("all", package.PrivateAssets);
        Assert.Equal("runtime; build", package.IncludeAssets);
        Assert.Equal("compile", package.ExcludeAssets);
        Assert.Equal(projectPath, package.DefiningProjectPath);
        Assert.False(package.IsImplicitlyDefined);

        ProjectReference projectReference =
            Assert.Single(framework.ProjectReferences);

        Assert.Equal(
            GetProjectPath("Referenced", "Referenced.csproj"),
            projectReference.Path);
        Assert.Equal(projectPath, projectReference.DefiningProjectPath);
        Assert.False(projectReference.ReferenceOutputAssembly);
        Assert.Equal("runtime; compile", projectReference.IncludeAssets);
        Assert.Equal("contentFiles", projectReference.ExcludeAssets);
        Assert.Equal("all", projectReference.PrivateAssets);

        AssemblyReference assemblyReference =
            Assert.Single(framework.AssemblyReferences);

        Assert.Equal("Example.Assembly", assemblyReference.Name);
        Assert.Equal("lib/Example.Assembly.dll", assemblyReference.HintPath);
        Assert.Equal(projectPath, assemblyReference.DefiningProjectPath);
    }

    [Fact]
    public void Evaluate_WithMultiTargetProject_EvaluatesEachFramework()
    {
        string projectPath = GetProjectPath(
            "MultiTarget",
            "MultiTarget.csproj");

        EvaluatedProject project = ProjectEvaluator.Evaluate(projectPath);

        Assert.Collection(
            project.TargetFrameworks,
            netNine =>
            {
                Assert.Equal("net9.0", netNine.TargetFramework);
                Assert.False(netNine.ManagePackageVersionsCentrally);
                Assert.Empty(netNine.CentralPackageVersions);
                PackageReference package =
                    Assert.Single(netNine.PackageReferences);
                Assert.Equal("Net9.Package", package.Id);
            },
            netTen =>
            {
                Assert.Equal("net10.0", netTen.TargetFramework);
                Assert.False(netTen.ManagePackageVersionsCentrally);
                Assert.Empty(netTen.CentralPackageVersions);
                PackageReference package =
                    Assert.Single(netTen.PackageReferences);
                Assert.Equal("Net10.Package", package.Id);
            });
    }

    [Fact]
    public void Evaluate_WithRuntimeIdentifiers_PreservesIndependentAndRuntimeContexts()
    {
        string directory = Path.Combine(_testRoot, "RuntimeIdentifiers");
        string projectPath = Path.Combine(directory, "RuntimeIdentifiers.csproj");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RuntimeIdentifiers>win-x64;linux-x64;win-x64</RuntimeIdentifiers>
              </PropertyGroup>
            </Project>
            """);

        EvaluatedProject project = ProjectEvaluator.Evaluate(projectPath);

        Assert.Equal(3, project.TargetFrameworks.Count);
        Assert.Contains(project.TargetFrameworks, framework =>
            framework.RuntimeIdentifier is null);
        Assert.Contains(project.TargetFrameworks, framework =>
            framework.RuntimeIdentifier == "win-x64");
        Assert.Contains(project.TargetFrameworks, framework =>
            framework.RuntimeIdentifier == "linux-x64");
    }

    [Fact]
    public void Evaluate_WithCentralPackageManagement_ReturnsCentralMetadata()
    {
        string projectPath = GetProjectPath(
            "CentralPackages",
            "CentralPackages.csproj");

        EvaluatedProject project = ProjectEvaluator.Evaluate(projectPath);

        EvaluatedTargetFramework framework =
            Assert.Single(project.TargetFrameworks);
        PackageReference package =
            Assert.Single(framework.PackageReferences);

        Assert.True(framework.ManagePackageVersionsCentrally);
        Assert.False(framework.CentralPackageTransitivePinningEnabled);
        Assert.True(framework.CentralPackageVersionOverrideEnabled);
        Assert.Equal("Central.Package", package.Id);
        Assert.Null(package.Version);
        Assert.Equal("9.9.9", package.VersionOverride);

        Assert.Collection(
            framework.CentralPackageVersions,
            centralPackage =>
            {
                Assert.Equal("Central.Package", centralPackage.Id);
                Assert.Equal("1.2.3", centralPackage.Version);
                Assert.Equal(
                    GetProjectPath(
                        "CentralPackages",
                        "Directory.Packages.props"),
                    centralPackage.DefiningProjectPath);
            },
            unusedPackage =>
            {
                Assert.Equal("Unused.Package", unusedPackage.Id);
                Assert.Equal("4.5.6", unusedPackage.Version);
                Assert.Equal(
                    GetProjectPath(
                        "CentralPackages",
                        "Directory.Packages.props"),
                    unusedPackage.DefiningProjectPath);
            });
    }

    [Fact]
    public void Evaluate_WithMultiTargetCpm_ReturnsFrameworkSpecificVersions()
    {
        string projectPath = GetProjectPath(
            "CentralMultiTarget",
            "CentralMultiTarget.csproj");

        EvaluatedProject project = ProjectEvaluator.Evaluate(projectPath);

        Assert.Collection(
            project.TargetFrameworks,
            netNine => AssertCentralVersions(
                netNine,
                "net9.0",
                "9.0.0"),
            netTen => AssertCentralVersions(
                netTen,
                "net10.0",
                "10.0.0"));
    }

    [Fact]
    public void Evaluate_WithMissingProject_ThrowsFileNotFoundException()
    {
        string projectPath = GetProjectPath(
            "Missing",
            "Missing.csproj");

        FileNotFoundException exception =
            Assert.Throws<FileNotFoundException>(() =>
                ProjectEvaluator.Evaluate(projectPath));

        Assert.Equal(projectPath, exception.FileName);
        Assert.Contains("Project file was not found.", exception.Message);
    }

    [Fact]
    public void Evaluate_WithoutTargetFramework_ThrowsNotSupportedException()
    {
        string projectPath = GetProjectPath(
            "NoTargetFramework",
            "NoTargetFramework.csproj");

        NotSupportedException exception =
            Assert.Throws<NotSupportedException>(() =>
                ProjectEvaluator.Evaluate(projectPath));

        Assert.Equal(
            $"No target framework found in '{projectPath}'.",
            exception.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private string GetProjectPath(params string[] parts)
    {
        return Path.Combine([_testRoot, .. parts]);
    }

    private static void AssertCentralVersions(
        EvaluatedTargetFramework framework,
        string expectedFramework,
        string expectedConditionalVersion)
    {
        Assert.Equal(expectedFramework, framework.TargetFramework);
        Assert.True(framework.ManagePackageVersionsCentrally);
        Assert.True(framework.CentralPackageTransitivePinningEnabled);
        Assert.False(framework.CentralPackageVersionOverrideEnabled);
        Assert.All(
            framework.PackageReferences,
            package => Assert.Null(package.Version));

        CentralPackageVersion sharedVersion =
            Assert.Single(
                framework.CentralPackageVersions,
                version => version.Id == "Shared.Package");
        CentralPackageVersion conditionalVersion =
            Assert.Single(
                framework.CentralPackageVersions,
                version => version.Id == "Framework.Package");

        Assert.Equal("1.0.0", sharedVersion.Version);
        Assert.Equal(
            expectedConditionalVersion,
            conditionalVersion.Version);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string directory in Directory.EnumerateDirectories(
                     source,
                     "*",
                     SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(
                Path.Combine(
                    destination,
                    Path.GetRelativePath(source, directory)));
        }

        foreach (string file in Directory.EnumerateFiles(
                     source,
                     "*",
                     SearchOption.AllDirectories))
        {
            string destinationPath = Path.Combine(
                destination,
                Path.GetRelativePath(source, file));

            File.Copy(file, destinationPath);
        }
    }
}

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
