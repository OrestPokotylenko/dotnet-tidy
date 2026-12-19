using System.Xml.Linq;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using DotnetTidy.IntegrationTests.Infrastructure;
using NuGet.ProjectModel;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class DependencySafetyClassificationTests
{
    private const string PackageVersion = "1.0.0";

    [Fact]
    public async Task Classify_WithPrivateProjectPackageAndMissingTransitiveTarget_PreservesResolvedReachability()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string ChildId = "DotnetTidy.Classification.FilteredChild";
        const string ParentId = "DotnetTidy.Classification.FilteredParent";
        await CreatePackageAsync(workspace, ChildId, "FilteredChild",
            "namespace FilteredChild; public sealed class Marker { }");
        await CreateParentPackageAsync(workspace, ParentId, "FilteredParent", ChildId);

        XDocument libraryProject = CreatePackageProject(
            "DotnetTidy.Classification.Project", "FilteredProject");
        libraryProject.Root!.Add(new XElement("ItemGroup",
            new XElement("PackageReference",
                new XAttribute("Include", ChildId),
                new XAttribute("Version", PackageVersion),
                new XAttribute("PrivateAssets", "all")),
            new XElement("PackageReference",
                new XAttribute("Include", ParentId),
                new XAttribute("Version", PackageVersion))));
        TemporaryProject library = TemporaryProject.Create(
            workspace.RootPath, "FilteredProject", libraryProject,
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    "namespace FilteredProject; public sealed class Marker { }"
            });
        await RestoreAsync(workspace, library);

        XDocument consumerProject = CreatePackageProject(
            "DotnetTidy.Classification.Consumer", "FilteredConsumer");
        consumerProject.Root!.Add(new XElement("ItemGroup",
            new XElement("ProjectReference",
                new XAttribute("Include", library.ProjectPath))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath, "FilteredConsumer", consumerProject,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace FilteredConsumer; internal sealed class Value { private readonly FilteredParent.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        LockFile lockFile = AssetsFileReader.Read(consumer.AssetsFilePath);
        LockFileTarget target = Assert.Single(lockFile.Targets);
        LockFileTargetLibrary parent = Assert.Single(target.Libraries,
            item => item.Name == ParentId);
        Assert.Contains(parent.Dependencies, dependency => dependency.Id == ChildId);
        Assert.DoesNotContain(target.Libraries, item => item.Name == ChildId);
        Assert.DoesNotContain(lockFile.Libraries, item => item.Name == ChildId);

        DependencyGraph graph = Assert.Single(DependencyGraphBuilder.Build(lockFile));
        Assert.DoesNotContain(graph.Edges, edge => edge.TargetId == ChildId);
        Assert.True(DependencyGraphIndex.TryCreate(graph, out DependencyGraphIndex? index,
            out string? error, TestContext.Current.CancellationToken), error);
        Assert.Equal("DotnetTidy.Classification.Project",
            index!.GetExclusiveDirectRoot(ParentId));

        ProjectDependencyClassificationAnalysis result = await AnalyzeAsync(
            consumer, TestContext.Current.CancellationToken);
        Assert.Equal(DependencyClassification.Used,
            Assert.Single(result.Declarations).Classification);
        Assert.DoesNotContain(result.Declarations, declaration =>
            declaration.Classification == DependencyClassification.SafeToRemove);
    }

    [Fact]
    public async Task Classify_WithUsedAndUnusedPackages_ProducesConservativeResults()
    {
        using TemporaryDotnetWorkspace workspace = new();
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Classification.Used",
            "ClassificationUsed",
            "namespace ClassificationUsed; public sealed class Marker { }");
        await CreatePackageAsync(
            workspace,
            "DotnetTidy.Classification.Unused",
            "ClassificationUnused",
            "namespace ClassificationUnused; public sealed class Marker { }");
        TemporaryProject consumer = CreateConsumer(
            workspace,
            "ClassificationConsumer",
            [
                "DotnetTidy.Classification.Used",
                "DotnetTidy.Classification.Unused"
            ],
            "namespace ClassificationConsumer; internal sealed class Value { private readonly ClassificationUsed.Marker _marker = new(); }");
        await RestoreAsync(workspace, consumer);

        ProjectDependencyClassificationAnalysis result = await AnalyzeAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(DependencyClassification.Used, Assert.Single(
            result.Declarations,
            declaration => declaration.Id ==
                "DotnetTidy.Classification.Used").Classification);
        DependencyDeclarationClassification unused = Assert.Single(
            result.Declarations,
            declaration => declaration.Id ==
                "DotnetTidy.Classification.Unused");
        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            unused.Classification);
        Assert.Contains(
            unused.Reasons,
            reason => reason.Code ==
                DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy);
        Assert.DoesNotContain(
            result.Declarations,
            declaration => declaration.Classification ==
                DependencyClassification.SafeToRemove);
    }

    [Fact]
    public async Task Analyze_WithLocalPackage_MapsRoslynAssemblyToPackageAsset()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Classification.Mapping";
        await CreatePackageAsync(
            workspace,
            PackageId,
            "ClassificationMapping",
            "namespace ClassificationMapping; public sealed class Marker { }");
        TemporaryProject consumer = CreateConsumer(
            workspace,
            "MappingConsumer",
            [PackageId],
            "namespace MappingConsumer; internal sealed class Value { private readonly ClassificationMapping.Marker _marker = new(); }");
        await RestoreAsync(workspace, consumer);

        (_, _, ProjectDependencyUsageAnalysis usage, _, _) = await AnalyzeInputsAsync(
            consumer,
            TestContext.Current.CancellationToken);
        FrameworkDependencyUsageAnalysis framework = Assert.Single(usage.Frameworks);
        DependencyUsage dependency = Assert.Single(
            framework.Dependencies,
            item => item.Id == PackageId);

        Assert.Equal(DependencyUsageStatus.Used, dependency.Status);
        Assert.Contains(
            dependency.Assemblies,
            mapping => mapping.Status == AssemblyMappingStatus.Mapped &&
                mapping.Candidates.Any(candidate => candidate.DependencyId == PackageId));
        Assert.DoesNotContain(
            framework.Diagnostics,
            diagnostic => diagnostic.Id is "DTU1001" or "DTU1002");
    }

    [Fact]
    public async Task Map_WithRealPackageAndRelocatedRoslynPath_UsesIdentityFallback()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Classification.Relocated";
        await CreatePackageAsync(
            workspace,
            PackageId,
            "ClassificationRelocated",
            "namespace ClassificationRelocated; public sealed class Marker { }");
        TemporaryProject consumer = CreateConsumer(
            workspace,
            "RelocatedConsumer",
            [PackageId],
            "namespace RelocatedConsumer; internal sealed class Value { private readonly ClassificationRelocated.Marker _marker = new(); }");
        await RestoreAsync(workspace, consumer);

        (EvaluatedProject evaluated,
            IReadOnlyList<DependencyGraph> graphs,
            ProjectDependencyUsageAnalysis usage,
            ProjectUsageAnalysis assemblyUsage,
            IReadOnlyList<ReferenceResolutionAnalysis> references) =
            await AnalyzeInputsAsync(consumer, TestContext.Current.CancellationToken);
        DependencyGraph graph = Assert.Single(graphs);
        FrameworkUsageAnalysis frameworkUsage = Assert.Single(assemblyUsage.Frameworks);
        ReferenceResolutionAnalysis referenceResolution = Assert.Single(references);
        DependencyNode dependency = graph.Nodes[PackageId];
        string compileAsset = Assert.Single(dependency.Assets.Compile);
        string packageAssetPath = PathUtilities.Normalize(
            Path.Combine(dependency.PackagePath!, compileAsset),
            graph.PackageFolders[0]);
        AssemblyUsage observedAssembly = Assert.Single(
            frameworkUsage.Assemblies,
            assembly => PathUtilities.Comparer.Equals(assembly.Path, packageAssetPath));
        string relocatedPath = Path.Combine(
            workspace.RootPath,
            "relocated",
            Path.GetFileName(packageAssetPath));
        Directory.CreateDirectory(Path.GetDirectoryName(relocatedPath)!);
        File.Copy(packageAssetPath, relocatedPath);
        FrameworkUsageAnalysis relocatedUsage = frameworkUsage with
        {
            Assemblies = frameworkUsage.Assemblies
                .Select(assembly => assembly == observedAssembly
                    ? assembly with
                    {
                        Path = relocatedPath
                    }
                    : assembly)
                .ToArray()
        };

        FrameworkAssemblyMappingAnalysis mapping = AssemblyDependencyMapper.Map(
            evaluated.TargetFrameworks[0],
            graph,
            relocatedUsage,
            referenceResolution,
            TestContext.Current.CancellationToken);
        AssemblyDependencyMapping relocatedMapping = Assert.Single(
            mapping.Assemblies,
            item => item.Assembly.Path == relocatedPath);

        Assert.Equal(AssemblyMappingStatus.Mapped, relocatedMapping.Status);
        Assert.Equal(PackageId, Assert.Single(
            relocatedMapping.Candidates).DependencyId);
        Assert.DoesNotContain(
            mapping.Diagnostics,
            diagnostic => diagnostic.Id is "DTU1001" or "DTU1002");
        Assert.NotEmpty(usage.Frameworks);
    }

    [Fact]
    public async Task Classify_WithAlternativePathsToUsedTransitivePackage_DoesNotMarkParentsUsed()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string ChildId = "DotnetTidy.Classification.SharedChild";
        await CreatePackageAsync(
            workspace,
            ChildId,
            "ClassificationSharedChild",
            "namespace ClassificationSharedChild; public sealed class Marker { }");
        await CreateParentPackageAsync(
            workspace,
            "DotnetTidy.Classification.FirstParent",
            "ClassificationFirstParent",
            ChildId);
        await CreateParentPackageAsync(
            workspace,
            "DotnetTidy.Classification.SecondParent",
            "ClassificationSecondParent",
            ChildId);
        TemporaryProject consumer = CreateConsumer(
            workspace,
            "AlternativePathConsumer",
            [
                "DotnetTidy.Classification.FirstParent",
                "DotnetTidy.Classification.SecondParent"
            ],
            "namespace AlternativePathConsumer; internal sealed class Value { private readonly ClassificationSharedChild.Marker _marker = new(); }");
        await RestoreAsync(workspace, consumer);

        string asset = Path.Combine(workspace.PackageCachePath, "dotnettidy.classification.firstparent",
            PackageVersion, "lib", "net10.0", "ClassificationFirstParent.dll");
        string backup = Path.Combine(workspace.RootPath, "ClassificationFirstParent.dll");
        File.Move(asset, backup);
        DependencyAnalysisResult missing = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: consumer.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        ProjectAnalysisResult project = Assert.Single(missing.Projects);
        Assert.Equal(AnalysisCompletion.Complete, project.Completion);
        Assert.NotNull(project.Classification);
        DependencyDeclarationClassification affected = Assert.Single(project.Classification.Declarations,
            declaration => declaration.Id == "DotnetTidy.Classification.FirstParent");
        Assert.Equal(DependencyClassification.Unknown, affected.Classification);
        Assert.Contains(affected.Reasons, reason =>
            reason.Code == DependencyClassificationReasonCode.UsedTransitiveDependencyHasAlternativePaths &&
            reason.Evidence.Any(item => item.Value == ChildId));
        DependencyClassificationReason incomplete = Assert.Single(affected.Reasons,
            reason => reason.Code == DependencyClassificationReasonCode.IncompleteAnalysis);
        DependencyClassificationEvidence diagnostic = Assert.Single(incomplete.Evidence);
        Assert.Equal("DTU2006", diagnostic.Value);
        Assert.Contains("ClassificationFirstParent.dll", diagnostic.Detail);
        Assert.Contains("dotnet restore", diagnostic.Detail);
        DependencyDeclarationClassification unaffected = Assert.Single(project.Classification.Declarations,
            declaration => declaration.Id == "DotnetTidy.Classification.SecondParent");
        Assert.Equal(DependencyClassification.PossiblyUnused, unaffected.Classification);

        File.Move(backup, asset);
        ProjectDependencyClassificationAnalysis result = await AnalyzeAsync(
            consumer,
            TestContext.Current.CancellationToken);

        DependencyDeclarationClassification[] parents = [.. result.Declarations
            .Where(declaration => declaration.Id.EndsWith(
                "Parent",
                StringComparison.Ordinal))];
        Assert.Equal(2, parents.Length);
        Assert.All(parents, parent =>
        {
            Assert.Equal(
                DependencyClassification.PossiblyUnused,
                parent.Classification);
            Assert.Contains(
                parent.Reasons,
                reason => reason.Code ==
                    DependencyClassificationReasonCode.UsedTransitiveDependencyHasAlternativePaths);
        });
    }

    [Fact]
    public async Task Classify_WithImportedDeclaration_SeparatesClassificationFromModification()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Classification.Imported";
        await CreatePackageAsync(
            workspace,
            PackageId,
            "ClassificationImported",
            "namespace ClassificationImported; public sealed class Marker { }");

        XDocument props = new(
            new XElement(
                "Project",
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", PackageId),
                        new XAttribute("Version", PackageVersion)))));
        props.Save(Path.Combine(workspace.RootPath, "Directory.Build.props"));
        TemporaryProject consumer = CreateConsumer(
            workspace,
            "ImportedDeclarationConsumer",
            packageIds: [],
            "namespace ImportedDeclarationConsumer; internal sealed class Value { }");
        await RestoreAsync(workspace, consumer);

        DependencyDeclarationClassification declaration = Assert.Single(
            (await AnalyzeAsync(
                consumer,
                TestContext.Current.CancellationToken)).Declarations);

        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            declaration.Classification);
        Assert.False(declaration.IsModificationAllowed);
        Assert.Contains(
            declaration.Reasons,
            reason => reason.Code ==
                DependencyClassificationReasonCode.ImportedDeclaration);
    }

    private static async Task<ProjectDependencyClassificationAnalysis> AnalyzeAsync(
        TemporaryProject project,
        CancellationToken ct)
    {
        (EvaluatedProject evaluated,
            IReadOnlyList<DependencyGraph> graphs,
            ProjectDependencyUsageAnalysis usage,
            _, _) =
            await AnalyzeInputsAsync(project, ct);

        return DependencySafetyClassifier.Classify(
            evaluated,
            graphs,
            usage,
            ignoredDeclarations: null,
            ct);
    }

    private static async Task<(
        EvaluatedProject Project,
        IReadOnlyList<DependencyGraph> Graphs,
        ProjectDependencyUsageAnalysis Usage,
        ProjectUsageAnalysis AssemblyUsage,
        IReadOnlyList<ReferenceResolutionAnalysis> References)> AnalyzeInputsAsync(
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
        List<ReferenceResolutionAnalysis> references = [];

        foreach (EvaluatedTargetFramework framework in evaluated.TargetFrameworks)
        {
            references.Add(await ResolvedAssemblyReferenceReader.ReadAsync(
                evaluated.Path,
                framework,
                ct));
        }

        ProjectDependencyUsageAnalysis usage = DependencyUsageAnalyzer.Analyze(
            evaluated,
            graphs,
            assemblyUsage,
            references,
            ct);

        return (evaluated, graphs, usage, assemblyUsage, references);
    }

    private static async Task CreatePackageAsync(
        TemporaryDotnetWorkspace workspace,
        string packageId,
        string assemblyName,
        string source)
    {
        TemporaryProject package = TemporaryProject.Create(
            workspace.RootPath,
            assemblyName,
            CreatePackageProject(packageId, assemblyName),
            new Dictionary<string, string> { ["Marker.cs"] = source });
        await workspace.CreatePackageAsync(
            package,
            TestContext.Current.CancellationToken);
    }

    private static async Task CreateParentPackageAsync(
        TemporaryDotnetWorkspace workspace,
        string packageId,
        string assemblyName,
        string childPackageId)
    {
        XDocument project = CreatePackageProject(packageId, assemblyName);
        project.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "PackageReference",
                new XAttribute("Include", childPackageId),
                new XAttribute("Version", PackageVersion))));
        TemporaryProject package = TemporaryProject.Create(
            workspace.RootPath,
            assemblyName,
            project,
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    $"namespace {assemblyName}; public sealed class Marker {{ }}"
            });
        await workspace.CreatePackageAsync(
            package,
            TestContext.Current.CancellationToken);
    }

    private static XDocument CreatePackageProject(
        string packageId,
        string assemblyName)
    {
        return new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("PackageId", packageId),
                    new XElement("PackageVersion", PackageVersion),
                    new XElement("AssemblyName", assemblyName),
                    new XElement("Authors", "DotnetTidy"),
                    new XElement("Description", "Classification integration fixture."),
                    new XElement("NuGetAudit", "false"))));
    }

    private static TemporaryProject CreateConsumer(
        TemporaryDotnetWorkspace workspace,
        string name,
        IReadOnlyList<string> packageIds,
        string source)
    {
        XElement root = new(
            "Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement(
                "PropertyGroup",
                new XElement("TargetFramework", "net10.0"),
                new XElement("NuGetAudit", "false")));

        if (packageIds.Count > 0)
        {
            root.Add(new XElement(
                "ItemGroup",
                packageIds.Select(packageId => new XElement(
                    "PackageReference",
                    new XAttribute("Include", packageId),
                    new XAttribute("Version", PackageVersion)))));
        }

        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            new XDocument(root),
            new Dictionary<string, string> { ["Consumer.cs"] = source });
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
}
