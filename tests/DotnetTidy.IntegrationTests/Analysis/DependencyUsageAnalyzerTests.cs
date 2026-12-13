using System.Xml.Linq;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using NuGet.ProjectModel;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class DependencyUsageAnalyzerTests
{
    private const string PackageVersion = "1.0.0";

    [Fact]
    public async Task Analyze_WithRealReferences_PreservesOriginsAndDeclarationOnlyProject()
    {
        using TemporaryDotnetWorkspace workspace = new();
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Integration.Origin",
            "OriginPackage",
            "namespace OriginPackage; public sealed class Marker { }");

        TemporaryProject explicitProject = CreateClassLibrary(
            workspace,
            "ExplicitDependency",
            "namespace ExplicitDependency; public sealed class Marker { }");
        await RestoreAndBuildAsync(workspace, explicitProject);
        string explicitAssemblyPath = Path.Combine(
            explicitProject.DirectoryPath,
            "bin",
            "Release",
            "net10.0",
            "ExplicitDependency.dll");
        TemporaryProject nonCompilingProject = CreateClassLibrary(
            workspace,
            "BuildOnlyProject",
            "namespace BuildOnlyProject; public sealed class Marker { }");

        XDocument project = CreateProject("net10.0");
        project.Root!.Add(
            new XElement(
                "ItemGroup",
                new XElement(
                    "PackageReference",
                    new XAttribute("Include", "DotnetTidy.Integration.Origin"),
                    new XAttribute("Version", PackageVersion)),
                new XElement(
                    "Reference",
                    new XAttribute("Include", "ExplicitDependency"),
                    new XElement("HintPath", explicitAssemblyPath)),
                new XElement(
                    "ProjectReference",
                    new XAttribute("Include", nonCompilingProject.ProjectPath),
                    new XAttribute("ReferenceOutputAssembly", "false"),
                    new XAttribute("PrivateAssets", "all"))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "OriginConsumer",
            project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace OriginConsumer; internal sealed class Value { private readonly OriginPackage.Marker _package = new(); private readonly ExplicitDependency.Marker _explicit = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        ProjectDependencyUsageAnalysis result = await AnalyzeAsync(
            consumer,
            TestContext.Current.CancellationToken);

        FrameworkDependencyUsageAnalysis framework = Assert.Single(
            result.Frameworks);
        Assert.Equal(DependencyUsageStatus.Used, Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "DotnetTidy.Integration.Origin").Status);

        DependencyUsage declaration = Assert.Single(
            framework.Dependencies,
            dependency => dependency.IsDeclarationOnly &&
                          dependency.Type == DependencyType.Project);
        Assert.Equal(DependencyUsageStatus.NotApplicable, declaration.Status);
        Assert.False(declaration.ProjectReference!.ReferenceOutputAssembly);
        Assert.Equal("all", declaration.ProjectReference.PrivateAssets);

        Assert.Contains(
            framework.AssemblyMappings,
            mapping => mapping.Candidates.Any(candidate =>
                candidate.Kind == AssemblyOriginKind.ExplicitReference));
        Assert.Contains(
            framework.AssemblyMappings,
            mapping => mapping.Candidates.Any(candidate =>
                candidate.Kind == AssemblyOriginKind.Framework));
    }

    [Fact]
    public async Task Analyze_WithMissingPackageAsset_InvalidatesOnlyAffectedDependency()
    {
        using TemporaryDotnetWorkspace workspace = new();
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Integration.Present",
            "PresentPackage",
            "namespace PresentPackage; public sealed class Marker { }");
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Integration.Missing",
            "MissingPackage",
            "namespace MissingPackage; public sealed class Marker { }");

        XDocument project = CreateProject("net10.0");
        project.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "PackageReference",
                new XAttribute("Include", "DotnetTidy.Integration.Present"),
                new XAttribute("Version", PackageVersion)),
            new XElement(
                "PackageReference",
                new XAttribute("Include", "DotnetTidy.Integration.Missing"),
                new XAttribute("Version", PackageVersion))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "MissingAssetConsumer",
            project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace MissingAssetConsumer; internal sealed class Value { private readonly PresentPackage.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            consumer.ProjectPath);
        LockFile lockFile = AssetsFileReader.Read(
            Assert.Single(evaluated.TargetFrameworks).AssetsFilePath);
        AssetsFileValidator.Validate(lockFile, evaluated);
        IReadOnlyList<DependencyGraph> graphs =
            DependencyGraphBuilder.Build(lockFile);
        ProjectUsageAnalysis assemblyUsage = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            TestContext.Current.CancellationToken);
        IReadOnlyList<ReferenceResolutionAnalysis> references =
            await ResolveReferencesAsync(
                evaluated,
                TestContext.Current.CancellationToken);

        DependencyNode missing = Assert.Single(graphs).Nodes[
            "DotnetTidy.Integration.Missing"];
        string missingAssetPath = Path.Combine(
            workspace.PackageCachePath,
            missing.PackagePath!,
            Assert.Single(missing.Assets.Compile));
        File.Delete(missingAssetPath);

        ProjectDependencyUsageAnalysis result = DependencyUsageAnalyzer.Analyze(
            evaluated,
            graphs,
            assemblyUsage,
            references,
            TestContext.Current.CancellationToken);
        FrameworkDependencyUsageAnalysis framework = Assert.Single(
            result.Frameworks);

        Assert.Equal(DependencyUsageStatus.Used, Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "DotnetTidy.Integration.Present").Status);
        Assert.Equal(DependencyUsageStatus.Unknown, Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "DotnetTidy.Integration.Missing").Status);
    }

    [Fact]
    public async Task Analyze_WithUsedTransitivePackage_DoesNotMarkDirectParentUsed()
    {
        using TemporaryDotnetWorkspace workspace = new();
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Integration.Child",
            "ChildPackage",
            "namespace ChildPackage; public sealed class Marker { }");

        XDocument parentProject = CreateProject("net10.0");
        parentProject.Root!.Element("PropertyGroup")!.Add(
            new XElement("PackageId", "DotnetTidy.Integration.Parent"),
            new XElement("PackageVersion", PackageVersion),
            new XElement("AssemblyName", "ParentPackage"),
            new XElement("Authors", "DotnetTidy"),
            new XElement("Description", "Transitive dependency integration package."));
        parentProject.Root.Add(new XElement(
            "ItemGroup",
            new XElement(
                "PackageReference",
                new XAttribute("Include", "DotnetTidy.Integration.Child"),
                new XAttribute("Version", PackageVersion))));
        TemporaryProject parentPackage = TemporaryProject.Create(
            workspace.RootPath,
            "ParentPackage",
            parentProject,
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    "namespace ParentPackage; public sealed class Marker { }"
            });
        await workspace.CreatePackageAsync(
            parentPackage,
            TestContext.Current.CancellationToken);

        XDocument consumerProject = CreateProject("net10.0");
        consumerProject.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "PackageReference",
                new XAttribute("Include", "DotnetTidy.Integration.Parent"),
                new XAttribute("Version", PackageVersion))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "TransitiveConsumer",
            consumerProject,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace TransitiveConsumer; internal sealed class Value { private readonly ChildPackage.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        FrameworkDependencyUsageAnalysis framework = Assert.Single(
            (await AnalyzeAsync(
                consumer,
                TestContext.Current.CancellationToken)).Frameworks);
        DependencyUsage parent = Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "DotnetTidy.Integration.Parent");
        DependencyUsage child = Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "DotnetTidy.Integration.Child");

        Assert.Equal(DependencyUsageStatus.NotUsed, parent.Status);
        Assert.True(parent.IsDirectDependency);
        Assert.Equal(DependencyUsageStatus.Used, child.Status);
        Assert.False(child.IsDirectDependency);
    }

    [Fact]
    public async Task Analyze_WithProjectReferences_AggregatesEachProjectIndependently()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject usedProject = CreateClassLibrary(
            workspace,
            "UsedProjectDependency",
            "namespace UsedProjectDependency; public sealed class Marker { }");
        TemporaryProject unusedProject = CreateClassLibrary(
            workspace,
            "UnusedProjectDependency",
            "namespace UnusedProjectDependency; public sealed class Marker { }");
        XDocument consumerProject = CreateProject("net10.0");
        consumerProject.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "ProjectReference",
                new XAttribute("Include", usedProject.ProjectPath)),
            new XElement(
                "ProjectReference",
                new XAttribute("Include", unusedProject.ProjectPath))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "ProjectReferenceConsumer",
            consumerProject,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace ProjectReferenceConsumer; internal sealed class Value { private readonly UsedProjectDependency.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        FrameworkDependencyUsageAnalysis framework = Assert.Single(
            (await AnalyzeAsync(
                consumer,
                TestContext.Current.CancellationToken)).Frameworks);

        Assert.Equal(DependencyUsageStatus.Used, Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "UsedProjectDependency").Status);
        Assert.Equal(DependencyUsageStatus.NotUsed, Assert.Single(
            framework.Dependencies,
            dependency => dependency.Id ==
                "UnusedProjectDependency").Status);
    }

    [Fact]
    public async Task Analyze_WithUnrestoredRuntimeIdentifiers_ReportsEveryContext()
    {
        using TemporaryDotnetWorkspace workspace = new();
        XDocument project = CreateProject("net10.0");
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "RuntimeConsumer",
            project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace RuntimeConsumer; internal sealed class Value { }"
            });
        await RestoreAsync(workspace, consumer);

        project.Root!.Element("PropertyGroup")!.Add(
            new XElement("RuntimeIdentifiers", "win-x64;linux-x64"));
        project.Save(consumer.ProjectPath);

        ProjectDependencyUsageAnalysis result = await AnalyzeAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Frameworks.Count);
        Assert.Contains(result.Frameworks, framework =>
            framework.RuntimeIdentifier is null);
        Assert.Contains(result.Frameworks, framework =>
            framework.RuntimeIdentifier == "win-x64");
        Assert.Contains(result.Frameworks, framework =>
            framework.RuntimeIdentifier == "linux-x64");
        Assert.All(
            result.Frameworks.Where(framework =>
                framework.RuntimeIdentifier is not null),
            framework =>
            {
                Assert.Equal(AnalysisStatus.Incomplete, framework.Status);
                Assert.Contains(
                    framework.Diagnostics,
                    diagnostic => diagnostic.Message.Contains(
                        "No restored dependency graph matches",
                        StringComparison.Ordinal));
            });
    }

    private static async Task<ProjectDependencyUsageAnalysis> AnalyzeAsync(
        TemporaryProject project,
        CancellationToken ct)
    {
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            project.ProjectPath);
        LockFile lockFile = AssetsFileReader.Read(
            evaluated.TargetFrameworks[0].AssetsFilePath);
        AssetsFileValidator.Validate(lockFile, evaluated);
        IReadOnlyList<DependencyGraph> graphs =
            DependencyGraphBuilder.Build(lockFile);
        ProjectUsageAnalysis assemblyUsage =
            await AssemblyUsageAnalyzer.AnalyzeAsync(evaluated, ct);
        IReadOnlyList<ReferenceResolutionAnalysis> references =
            await ResolveReferencesAsync(evaluated, ct);

        return DependencyUsageAnalyzer.Analyze(
            evaluated,
            graphs,
            assemblyUsage,
            references,
            ct);
    }

    private static async Task<IReadOnlyList<ReferenceResolutionAnalysis>>
        ResolveReferencesAsync(
            EvaluatedProject project,
            CancellationToken ct)
    {
        List<ReferenceResolutionAnalysis> results = [];

        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            results.Add(await ResolvedAssemblyReferenceReader.ReadAsync(
                project.Path,
                framework,
                ct));
        }

        return results;
    }

    private static async Task CreatePackageAsync(
        TemporaryDotnetWorkspace workspace,
        string packageId,
        string assemblyName,
        string source)
    {
        XDocument project = CreateProject("net10.0");
        project.Root!.Element("PropertyGroup")!.Add(
            new XElement("PackageId", packageId),
            new XElement("PackageVersion", PackageVersion),
            new XElement("AssemblyName", assemblyName),
            new XElement("Authors", "DotnetTidy"),
            new XElement("Description", "Dependency usage integration package."));
        TemporaryProject package = TemporaryProject.Create(
            workspace.RootPath,
            assemblyName,
            project,
            new Dictionary<string, string> { ["Marker.cs"] = source });

        await workspace.CreatePackageAsync(
            package,
            TestContext.Current.CancellationToken);
    }

    private static TemporaryProject CreateClassLibrary(
        TemporaryDotnetWorkspace workspace,
        string name,
        string source)
    {
        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            CreateProject("net10.0"),
            new Dictionary<string, string> { ["Marker.cs"] = source });
    }

    private static XDocument CreateProject(string targetFramework)
    {
        return new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", targetFramework),
                    new XElement("NuGetAudit", "false"))));
    }

    private static async Task RestoreAsync(
        TemporaryDotnetWorkspace workspace,
        TemporaryProject project)
    {
        DotnetCommandResult restore = await workspace.RestoreAsync(
            project,
            TestContext.Current.CancellationToken);
        restore.EnsureSuccess();
    }

    private static async Task RestoreAndBuildAsync(
        TemporaryDotnetWorkspace workspace,
        TemporaryProject project)
    {
        await RestoreAsync(workspace, project);
        DotnetCommandResult build = await workspace.BuildAsync(
            project,
            TestContext.Current.CancellationToken);
        build.EnsureSuccess();
    }
}
