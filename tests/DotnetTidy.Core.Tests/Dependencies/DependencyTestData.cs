using System.Collections.Immutable;
using DotnetTidy.Core.Domain.Evaluation;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Versioning;
using EvaluatedPackageReference = DotnetTidy.Core.Domain.Evaluation.PackageReference;
using EvaluatedProjectReference = DotnetTidy.Core.Domain.Evaluation.ProjectReference;

namespace DotnetTidy.Core.Tests.Dependencies;

internal static class DependencyTestData
{
    internal static string CreateProjectPath()
    {
        return Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"),
            "Root.csproj");
    }

    public const string Framework = "net10.0";
    public const string DirectPackage = "Direct.Package";
    public const string TransitivePackage = "Transitive.Package";
    public const string ProjectDependency = "Referenced.Project";

    public static ValidationScenario CreateValidationScenario(
        string rootProjectPath)
    {
        string referencedProjectPath = Path.Combine(
            Path.GetDirectoryName(rootProjectPath)!,
            "Referenced",
            "Referenced.csproj");

        NuGetFramework framework = NuGetFramework.ParseFolder(Framework);

        var directPackage = new LibraryDependency
        {
            LibraryRange = new LibraryRange(
                DirectPackage,
                VersionRange.Parse("1.0.0"),
                LibraryDependencyTarget.Package),
            IncludeType = LibraryIncludeFlags.All,
            SuppressParent = LibraryIncludeFlagUtils.DefaultSuppressParent
        };

        var frameworkInfo = new TargetFrameworkInformation
        {
            FrameworkName = framework,
            Dependencies = ImmutableArray.Create(directPackage)
        };

        var restoreReference = new ProjectRestoreReference
        {
            ProjectPath = referencedProjectPath,
            ProjectUniqueName = referencedProjectPath,
            IncludeAssets = LibraryIncludeFlags.All,
            ExcludeAssets = LibraryIncludeFlags.None,
            PrivateAssets = LibraryIncludeFlagUtils.DefaultSuppressParent
        };

        var restoreFramework =
            new ProjectRestoreMetadataFrameworkInfo(framework)
            {
                ProjectReferences = [restoreReference]
            };

        var restoreMetadata = new ProjectRestoreMetadata
        {
            ProjectPath = rootProjectPath,
            ProjectName = "Root",
            ProjectUniqueName = rootProjectPath,
            TargetFrameworks = [restoreFramework]
        };

        var packageSpec = new PackageSpec([frameworkInfo])
        {
            Name = "Root",
            FilePath = rootProjectPath,
            RestoreMetadata = restoreMetadata
        };

        LockFile lockFile = CreateGraphLockFile(
            rootProjectPath,
            referencedProjectPath);
        lockFile.PackageSpec = packageSpec;

        var evaluatedFramework = new EvaluatedTargetFramework(
            TargetFramework: Framework,
            Configuration: "Debug",
            Platform: "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: Path.Combine(
                Path.GetDirectoryName(rootProjectPath)!,
                "obj",
                "project.assets.json"),
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences:
            [
                new EvaluatedPackageReference(
                    Id: DirectPackage,
                    Version: "1.0.0",
                    VersionOverride: null,
                    PrivateAssets: null,
                    IncludeAssets: null,
                    ExcludeAssets: null,
                    DefiningProjectPath: rootProjectPath,
                    IsImplicitlyDefined: false)
            ],
            ProjectReferences:
            [
                new EvaluatedProjectReference(
                    Path: referencedProjectPath,
                    DefiningProjectPath: rootProjectPath,
                    ReferenceOutputAssembly: true,
                    IncludeAssets: null,
                    ExcludeAssets: null,
                    PrivateAssets: null)
            ],
            AssemblyReferences: [],
            CentralPackageVersions: []);

        var project = new EvaluatedProject(
            rootProjectPath,
            [evaluatedFramework]);

        return new ValidationScenario(
            lockFile,
            project,
            frameworkInfo,
            restoreMetadata,
            restoreFramework);
    }

    public static ValidationScenario CreateCpmValidationScenario(
        string rootProjectPath)
    {
        ValidationScenario scenario =
            CreateValidationScenario(rootProjectPath);

        var centralDependency = new LibraryDependency
        {
            LibraryRange = new LibraryRange(
                DirectPackage,
                VersionRange.Parse("1.0.0"),
                LibraryDependencyTarget.Package),
            IncludeType = LibraryIncludeFlags.All,
            SuppressParent = LibraryIncludeFlagUtils.DefaultSuppressParent,
            VersionCentrallyManaged = true
        };

        var cpmFrameworkInfo =
            new TargetFrameworkInformation(scenario.Framework)
            {
                Dependencies = ImmutableArray.Create(centralDependency),
                CentralPackageVersions =
                    new Dictionary<
                        string,
                        NuGet.LibraryModel.CentralPackageVersion>(
                        StringComparer.OrdinalIgnoreCase)
                    {
                        [DirectPackage] = new(
                            DirectPackage,
                            VersionRange.Parse("1.0.0"))
                    }
            };

        scenario.LockFile.PackageSpec!.TargetFrameworks[0] =
            cpmFrameworkInfo;

        scenario.RestoreMetadata.CentralPackageVersionsEnabled = true;
        scenario.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
        scenario.RestoreMetadata.CentralPackageVersionOverrideDisabled = false;

        EvaluatedTargetFramework original =
            Assert.Single(scenario.Project.TargetFrameworks);
        EvaluatedPackageReference reference =
            Assert.Single(original.PackageReferences);

        EvaluatedTargetFramework cpmFramework = original with
        {
            ManagePackageVersionsCentrally = true,
            CentralPackageTransitivePinningEnabled = true,
            CentralPackageVersionOverrideEnabled = true,
            PackageReferences = [reference with { Version = null }],
            CentralPackageVersions =
            [
                new DotnetTidy.Core.Domain.Evaluation.CentralPackageVersion(
                    DirectPackage,
                    "1.0.0",
                    Path.Combine(
                        Path.GetDirectoryName(rootProjectPath)!,
                        "Directory.Packages.props"))
            ]
        };

        return scenario with
        {
            Framework = cpmFrameworkInfo,
            Project = scenario.Project with
            {
                TargetFrameworks = [cpmFramework]
            }
        };
    }

    public static LockFile CreateGraphLockFile(
        string rootProjectPath,
        string? referencedProjectPath = null)
    {
        referencedProjectPath ??= Path.Combine(
            Path.GetDirectoryName(rootProjectPath)!,
            "Referenced",
            "Referenced.csproj");

        NuGetFramework framework = NuGetFramework.ParseFolder(Framework);

        var directDependency = new LibraryDependency
        {
            LibraryRange = new LibraryRange(
                DirectPackage,
                VersionRange.Parse("1.0.0"),
                LibraryDependencyTarget.Package),
            IncludeType = LibraryIncludeFlags.All,
            SuppressParent = LibraryIncludeFlagUtils.DefaultSuppressParent
        };

        var frameworkInfo = new TargetFrameworkInformation
        {
            FrameworkName = framework,
            Dependencies = ImmutableArray.Create(directDependency)
        };

        var restoreFramework =
            new ProjectRestoreMetadataFrameworkInfo(framework)
            {
                ProjectReferences =
                [
                    new ProjectRestoreReference
                    {
                        ProjectPath = referencedProjectPath,
                        ProjectUniqueName = referencedProjectPath,
                        IncludeAssets = LibraryIncludeFlags.All,
                        ExcludeAssets = LibraryIncludeFlags.None,
                        PrivateAssets =
                            LibraryIncludeFlagUtils.DefaultSuppressParent
                    }
                ]
            };

        var packageSpec = new PackageSpec([frameworkInfo])
        {
            Name = "Root",
            FilePath = rootProjectPath,
            RestoreMetadata = new ProjectRestoreMetadata
            {
                ProjectPath = rootProjectPath,
                ProjectName = "Root",
                ProjectUniqueName = rootProjectPath,
                TargetFrameworks = [restoreFramework]
            }
        };

        var directTarget = new LockFileTargetLibrary
        {
            Name = DirectPackage,
            Version = NuGetVersion.Parse("1.0.0"),
            Type = "package",
            Dependencies =
            [
                new PackageDependency(
                    TransitivePackage,
                    VersionRange.Parse("[2.0.0, 3.0.0)"))
            ],
            CompileTimeAssemblies =
            [
                new LockFileItem("lib/net10.0/Direct.Package.dll")
            ]
        };

        var transitiveTarget = new LockFileTargetLibrary
        {
            Name = TransitivePackage,
            Version = NuGetVersion.Parse("2.1.0"),
            Type = "package"
        };

        var projectTarget = new LockFileTargetLibrary
        {
            Name = ProjectDependency,
            Version = NuGetVersion.Parse("1.0.0"),
            Type = "project"
        };

        string relativeProjectPath = Path.GetRelativePath(
            Path.GetDirectoryName(rootProjectPath)!,
            referencedProjectPath);

        return new LockFile
        {
            Version = 3,
            PackageSpec = packageSpec,
            Targets =
            [
                new LockFileTarget
                {
                    TargetFramework = framework,
                    RuntimeIdentifier = "win-x64",
                    Libraries =
                    [
                        directTarget,
                        transitiveTarget,
                        projectTarget
                    ]
                }
            ],
            Libraries =
            [
                new LockFileLibrary
                {
                    Name = DirectPackage,
                    Version = NuGetVersion.Parse("1.0.0"),
                    Type = "package",
                    Path = "direct.package/1.0.0",
                    Files =
                    [
                        "lib/net10.0/Direct.Package.dll",
                        "analyzers/dotnet/cs/Direct.Analyzer.dll"
                    ]
                },
                new LockFileLibrary
                {
                    Name = TransitivePackage,
                    Version = NuGetVersion.Parse("2.1.0"),
                    Type = "package",
                    Path = "transitive.package/2.1.0"
                },
                new LockFileLibrary
                {
                    Name = ProjectDependency,
                    Version = NuGetVersion.Parse("1.0.0"),
                    Type = "project",
                    MSBuildProject = relativeProjectPath
                }
            ],
            PackageFolders =
            [
                new LockFileItem(Path.Combine(
                    Path.GetDirectoryName(rootProjectPath)!,
                    "packages"))
            ]
        };
    }
}

internal sealed record ValidationScenario(
    LockFile LockFile,
    EvaluatedProject Project,
    TargetFrameworkInformation Framework,
    ProjectRestoreMetadata RestoreMetadata,
    ProjectRestoreMetadataFrameworkInfo RestoreFramework);
