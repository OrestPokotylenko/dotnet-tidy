using System.IO.Compression;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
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
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolingPaths_RequireExclusiveRoot(bool alternative)
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Leaf", "buildTransitive/Leaf.targets");
        PackTool(workspace, "First", child: "Leaf");
        PackTool(workspace, "Second", child: "Leaf");
        TemporaryProject consumer = CreateConsumer(
            workspace, "Consumer", alternative ? ["First", "Second"] : ["First"], "");

        await RestoreAsync(workspace, consumer);
        var result = await AnalyzeAsync(consumer, TestContext.Current.CancellationToken);

        Assert.Contains(result.Contexts, item =>
            item.Id == "Leaf" && item.Classification == DependencyClassification.Used);
        Assert.All(result.Declarations, item => Assert.Equal(
            alternative ? DependencyClassification.PossiblyUnused : DependencyClassification.Used,
            item.Classification));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolingOuterImport_IsReportedOnceOutsideInnerContexts(bool transitive)
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Outer", "buildMultiTargeting/Outer.props");
        PackTool(workspace, "Bundle", child: "Outer");
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="{(transitive ? "Bundle" : "Outer")}" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """));

        await RestoreAsync(workspace, consumer);
        var result = await AnalyzeAsync(consumer, TestContext.Current.CancellationToken);
        var declaration = Assert.Single(result.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        Assert.Equal(2, declaration.Contexts.Count);
        Assert.All(declaration.Contexts, context =>
            Assert.Equal(DependencyClassification.PossiblyUnused, context.Classification));
        var import = Assert.Single(declaration.Reasons, reason =>
            reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
        Assert.Contains(import.Evidence, item => item.Kind == "Dependency" && item.Value == "Outer");
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task ToolingDiscovery_SeparatesGeneratorFromRegisteredLibraries()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string Folder = "analyzers/dotnet/cs/";
        byte[] helper = CompileTool("Support", """
            public static class Support { public static string Text => "public class Generated {}"; }
            """);
        byte[] generator = CompileTool("Producer", """
            using Microsoft.CodeAnalysis;
            [Generator(LanguageNames.CSharp)]
            public sealed class Producer : IIncrementalGenerator
            {
                public Producer() => Observation.Record("constructor");
                public void Initialize(IncrementalGeneratorInitializationContext context)
                {
                    Observation.Record("initialize");
                    context.RegisterPostInitializationOutput(ctx =>
                    {
                        Observation.Record("output");
                        ctx.AddSource("Value.g.cs", Support.Text);
                    });
                }
            }
            """, helper);
        PackTool(workspace, "Bundle", files: new Dictionary<string, byte[]>
        {
            [Folder + "Producer.dll"] = generator,
            [Folder + "Support.dll"] = helper
        });
        PackTool(workspace, "Other", files: new Dictionary<string, byte[]>
        {
            [Folder + "Plain.dll"] = CompileTool("Plain", "public class Plain {}"),
            [Folder + "Foreign.dll"] = CompileTool("Foreign", """
                using Microsoft.CodeAnalysis;
                [Generator(LanguageNames.VisualBasic)]
                public sealed class Foreign : IIncrementalGenerator
                {
                    public Foreign() => Observation.Record("foreign");
                    public void Initialize(IncrementalGeneratorInitializationContext context) { }
                }
                """)
        });
        PackTool(workspace, "Checker", files: new Dictionary<string, byte[]>
        {
            [Folder + "Checker.dll"] = CompileTool("Checker", """
                using System.Collections.Immutable;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.Diagnostics;
                [DiagnosticAnalyzer(LanguageNames.CSharp)]
                public sealed class Checker : DiagnosticAnalyzer
                {
                    public Checker() => Observation.Record("analyzer");
                    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
                        ImmutableArray<DiagnosticDescriptor>.Empty;
                    public override void Initialize(AnalysisContext context) { }
                }
                """)
        });

        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Bundle" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Other" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Checker" Version="1.0.0" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """), new Dictionary<string, string> { ["Consumer.cs"] = "public class Consumer : Generated {}" });
        // The reference-only run asks Roslyn for the consumer compilation, without
        // running DotnetTidy's discovery pass on the consumer's analyzer references.
        TemporaryProject wrapper = TemporaryProject.Create(workspace.RootPath, "Wrapper", XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Consumer/Consumer.csproj" /></ItemGroup>
            </Project>
            """), new Dictionary<string, string> { ["Wrapper.cs"] = "public class Wrapper : Consumer {}" });
        await RestoreToolingAsync(workspace, consumer, wrapper);
        AssertWrapperReference(wrapper, consumer);
        string baseline = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "baseline")).FullName;
        string inspected = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "inspected")).FullName;
        (await AnalyzeToolingAsync(workspace, wrapper, baseline)).EnsureSuccess();
        var result = await AnalyzeToolingAsync(workspace, consumer, inspected);
        result.EnsureSuccess();
        string output = result.StandardOutput;
        string[] expected = Events(baseline);
        Assert.Contains("constructor", expected);
        Assert.Contains("initialize", expected);
        Assert.Contains("output", expected);
        Assert.DoesNotContain("foreign", expected);
        Assert.DoesNotContain("analyzer", expected);
        string[] actual = Events(inspected);
        Assert.True(expected.SequenceEqual(actual),
            $"Compilation [{string.Join(", ", expected)}], analysis [{string.Join(", ", actual)}]");
        Assert.Contains("Used Bundle", output);
        Assert.Contains("Possibly unused Checker", output);
        Assert.Contains("Possibly unused Other", output);
        Assert.Contains("AnalyzerReferenceRegistered (Informational)", output);
        Assert.Contains(Folder + "Support.dll", output);
        Assert.Contains(Folder + "Plain.dll", output);
        Assert.Contains(Folder + "Foreign.dll", output);
        string discovery = Assert.Single(output.Split("SourceGeneratorDiscovered (Supporting)").Skip(1))
            .Split("Contexts")[0];
        Assert.Contains("Asset evidence (1)", discovery);
        Assert.Contains(Folder + "Producer.dll", discovery);
        Assert.DoesNotContain("loaded by Roslyn", output);

        var normal = await AnalyzeToolingAsync(workspace, consumer, option: "--check");
        normal.EnsureSuccess();
        Assert.Contains("Possibly unused Checker", normal.StandardOutput);
        Assert.Contains("Diagnostic analyzer participation was not independently verified.", normal.StandardOutput);

        static string[] Events(string directory) => [.. Directory.EnumerateFiles(directory)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)];
    }

    private static void AssertWrapperReference(TemporaryProject wrapper, TemporaryProject consumer)
    {
        var metadata = Assert.IsType<ProjectRestoreMetadata>(
            AssetsFileReader.Read(wrapper.AssetsFilePath).PackageSpec?.RestoreMetadata);
        string[] restored = [.. Assert.Single(metadata.TargetFrameworks).ProjectReferences
            .Select(item => Path.GetFullPath(item.ProjectPath))];
        var project = ProjectEvaluator.Evaluate(metadata.ProjectPath);
        string[] evaluated = [.. Assert.Single(project.TargetFrameworks).ProjectReferences
            .Where(item => item.ReferenceOutputAssembly)
            .Select(item => Path.GetFullPath(item.Path))];
        string expected = Path.GetRelativePath(wrapper.DirectoryPath, consumer.ProjectPath);
        Assert.True(restored.Length == 1 && evaluated.Length == 1 &&
            PathUtilities.Comparer.Equals(restored[0], evaluated[0]) &&
            PathUtilities.Comparer.Equals(expected,
                Path.GetRelativePath(Path.GetDirectoryName(metadata.ProjectPath)!, restored[0])),
            $"Expected {expected} from {metadata.ProjectPath}. Restored ({restored.Length}): " +
            $"[{string.Join(", ", restored)}], evaluated ({evaluated.Length}): [{string.Join(", ", evaluated)}].");
    }

    [Fact]
    public async Task ToolingDiscovery_BrokenGeneratorPreservesFailure()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Fault", files: new Dictionary<string, byte[]>
        {
            ["analyzers/dotnet/cs/Fault.dll"] = CompileTool("Fault", """
                using Microsoft.CodeAnalysis;
                [Generator]
                public sealed class Fault : IIncrementalGenerator
                {
                    public Fault() => throw new System.InvalidOperationException();
                    public void Initialize(IncrementalGeneratorInitializationContext context) { }
                }
                """)
        });
        TemporaryProject consumer = CreateConsumer(workspace, "Consumer", ["Fault"], "");
        await RestoreToolingAsync(workspace, consumer);
        var result = await AnalyzeToolingAsync(workspace, consumer);
        string output = result.StandardOutput + Environment.NewLine + result.StandardError;
        Assert.True(result.ExitCode == 3 && output.Contains("Analyzer discovery failed", StringComparison.Ordinal),
            $"Expected analyzer discovery failure with exit code 3. Actual exit code {result.ExitCode}.{Environment.NewLine}{output}");
        Assert.Contains("Unknown Fault", result.StandardOutput);
    }

    private static async Task RestoreToolingAsync(
        TemporaryDotnetWorkspace workspace, params TemporaryProject[] projects)
    {
        // Resolve restore and CLI inputs from the same working directory even
        // when the macOS temporary directory has a symlinked parent.
        const string Solution = "Tooling.slnx";
        new XDocument(new XElement("Solution", projects.Select(project =>
            new XElement("Project", new XAttribute("Path",
                Path.GetRelativePath(workspace.RootPath, project.ProjectPath))))))
            .Save(Path.Combine(workspace.RootPath, Solution));
        var restore = await DotnetCommand.RunAsync(workspace.RootPath,
            ["restore", Solution, "--configfile", workspace.NuGetConfigPath,
                "--packages", workspace.PackageCachePath, "--no-cache", "--force-evaluate"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        restore.EnsureSuccess();
    }

    // Roslyn can keep generator DLLs mapped until process exit on Windows.
    private static Task<DotnetCommandResult> AnalyzeToolingAsync(
        TemporaryDotnetWorkspace workspace, TemporaryProject consumer,
        string? observationDirectory = null, string option = "--verbose")
    {
        Dictionary<string, string> environment = new(workspace.EnvironmentVariables)
        {
            ["TIDY_TEST_OBSERVATIONS"] = observationDirectory ?? string.Empty
        };
        return DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project",
                Path.GetRelativePath(workspace.RootPath, consumer.ProjectPath), option],
            environment, TestContext.Current.CancellationToken);
    }

    private static byte[] CompileTool(string name, string source, byte[]? helper = null)
    {
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        List<MetadataReference> references = [.. paths
            .Append(typeof(IIncrementalGenerator).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))];
        if (helper is not null)
        {
            references.Add(MetadataReference.CreateFromImage(helper));
        }

        const string Recorder = """
            internal static class Observation
            {
                internal static void Record(string name)
                {
                    string directory = System.Environment.GetEnvironmentVariable("TIDY_TEST_OBSERVATIONS");
                    if (!string.IsNullOrEmpty(directory))
                        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, name + "." + System.Guid.NewGuid()), "");
                }
            }
            """;
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(Recorder)],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        var result = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }

    [Fact]
    public async Task Analyze_RestoredRuntimeGroupsSeparateCandidatesAndConcreteSelections()
    {
        using TemporaryDotnetWorkspace workspace = new();
        await CreatePackageAsync(workspace, "Probe", "Probe", "public class ProbeType { }");
        string assembly = Path.Combine(workspace.RootPath, "Probe", "bin", "Release", "net10.0", "Probe.dll");
        PackTool(workspace, "RuntimeOnly", files: new Dictionary<string, byte[]>
        {
            ["lib/net10.0/_._"] = [],
            ["runtimes/win/lib/net10.0/Probe.dll"] = await File.ReadAllBytesAsync(assembly, TestContext.Current.CancellationToken),
            ["runtimes/win/native/fallback.dll"] = [0],
            ["runtimes/win-x64/native/specific.dll"] = [0],
            ["runtimes/linux-x64/native/liblinuxprobe.so"] = [0],
            ["runtimes/linux-x64/native/libdirectonly.so"] = [0],
            ["runtimes/osx-x64/native/libmacprobe.dylib"] = [0]
        });
        var shared = new Dictionary<string, byte[]> { ["runtimes/win-x64/native/shared.dll"] = [0] };
        PackTool(workspace, "Second", files: shared);
        shared.Add("runtimes/linux-x64/native/libshared.so", [0]);
        PackTool(workspace, "First", files: shared);
        PackTool(workspace, "Parent", child: "RuntimeOnly");

        var project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RuntimeIdentifiers>win-x64;win-arm64;linux-x64;osx-x64</RuntimeIdentifiers>
                <EnableAppHostPackDownload>false</EnableAppHostPackDownload>
                <EnableRuntimePackDownload>false</EnableRuntimePackDownload>
                <UseAppHost>false</UseAppHost>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="First" Version="1.0.0" />
                <PackageReference Include="Second" Version="1.0.0" />
                <PackageReference Include="Parent" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var consumer = TemporaryProject.Create(workspace.RootPath, "RuntimeConsumer", project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] = """
                    using System.Runtime.InteropServices;
                    using System.Reflection;
                    public class Consumer
                    {
                        [DllImport("specific")] public static extern void Probe();
                        public static void Requests()
                        {
                            Assembly.Load("Probe");
                            Assembly.Load("Probe.Other");
                            NativeLibrary.Load("shared", typeof(Consumer).Assembly, null);
                            NativeLibrary.Load("fallback.dll");
                            NativeLibrary.Load("linuxprobe", typeof(Consumer).Assembly, null);
                            NativeLibrary.Load("linuxprobe");
                            NativeLibrary.Load("directonly");
                            NativeLibrary.TryLoad("directonly", out _);
                            NativeLibrary.TryLoad("macprobe", typeof(Consumer).Assembly, null, out _);
                            NativeLibrary.TryLoad("macprobe", out _);
                        }
                    }
                    """
            });
        await RestoreAsync(workspace, consumer);
        var ct = TestContext.Current.CancellationToken;
        var (evaluated, graphs, result, _, _) = await AnalyzeInputsAsync(consumer, ct);
        var classification = DependencySafetyClassifier.Classify(evaluated, graphs, result, ct: ct);
        var parent = Assert.Single(classification.Declarations, item => item.Id == "Parent");
        Assert.Equal(DependencyClassification.PossiblyUnused, parent.Classification);
        Assert.All(parent.Contexts, context => Assert.Contains(context.Reasons,
            reason => reason.Code == DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched));
        Assert.Equal(5, result.Frameworks.Count);
        foreach (var framework in result.Frameworks)
        {
            Assert.Equal(AnalysisStatus.Success, framework.Status);
            var child = Assert.Single(framework.Dependencies, dependency => dependency.Id == "RuntimeOnly");
            Assert.False(child.IsDirectDependency);
            Assert.Equal(DependencyUsageStatus.NotApplicable, child.Status);
            var requests = child.RuntimeUsage ?? [];
            Assert.DoesNotContain(requests, item => item.Name is "Probe.Other" or "directonly");
            Assert.All(requests.Where(item => item.Name is "linuxprobe" or "macprobe"),
                item => Assert.Equal(RuntimeUsageKind.AssemblyAwareNativeLibraryLoad, item.Kind));
            Assert.All(requests, item => Assert.Equal(framework.RuntimeIdentifier is null, item.Match!.IsCandidate));
            string[] expected = framework.RuntimeIdentifier switch
            {
                null => ["Probe", "fallback.dll", "linuxprobe", "macprobe", "specific"],
                "win-x64" => ["Probe", "specific"],
                "win-arm64" => ["Probe", "fallback.dll"],
                "linux-x64" => ["linuxprobe"],
                "osx-x64" => ["macprobe"],
                _ => throw new InvalidOperationException()
            };
            Assert.Equal(expected, requests.Select(request => request.Name).Order(StringComparer.Ordinal));
            Assert.Equal(framework.RuntimeIdentifier is null or "win-x64",
                framework.Diagnostics.Any(diagnostic => diagnostic.Id == "DTU2017"));
            var sharedOwner = Assert.Single(framework.Dependencies, item => item.Id == "First");
            if (framework.RuntimeIdentifier == "linux-x64")
            {
                Assert.Equal("shared", Assert.Single(sharedOwner.RuntimeUsage ?? []).Name);
            }
            else
            {
                Assert.Empty(sharedOwner.RuntimeUsage ?? []);
            }
            Assert.All(framework.Dependencies.Where(item => item.Id is "Parent" or "Second"),
                item => Assert.Empty(item.RuntimeUsage ?? []));
        }
    }

    [Theory]
    [InlineData("win-x64", "WindowsProbe", "probe.dll")]
    [InlineData("linux-x64", "LinuxProbe", "libprobe.so")]
    public async Task Classify_RestoredRidConditionalReferencePreservesBothPaths(string rid, string id, string file)
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, id, files: new Dictionary<string, byte[]> { [$"runtimes/{rid}/native/{file}"] = [0] });
        PackTool(workspace, "Parent", child: id);
        var project = XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RuntimeIdentifier>{rid}</RuntimeIdentifier>
                <EnableAppHostPackDownload>false</EnableAppHostPackDownload>
                <EnableRuntimePackDownload>false</EnableRuntimePackDownload>
                <UseAppHost>false</UseAppHost>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="WindowsProbe" Version="1.0.0" Condition="'$(RuntimeIdentifier)' == 'win-x64'" />
                <PackageReference Include="LinuxProbe" Version="1.0.0" Condition="'$(RuntimeIdentifier)' == 'linux-x64'" />
                <PackageReference Include="Parent" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project, new Dictionary<string, string>
        {
            ["Consumer.cs"] = """
                using System.Runtime.InteropServices;
                public class Consumer
                {
                    [DllImport("probe")] public static extern void Probe();
                }
                """
        });
        await RestoreAsync(workspace, consumer);
        var result = await AnalyzeAsync(consumer, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Declarations.Count);
        Assert.All(result.Declarations, declaration =>
        {
            Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
            Assert.Equal(rid, Assert.Single(declaration.Contexts).Context.RuntimeIdentifier);
        });
        var child = Assert.Single(result.Declarations, declaration => declaration.Id == id);
        Assert.Contains(child.Reasons, reason => reason.Code == DependencyClassificationReasonCode.RuntimeLoadRequestMatched);
        var parent = Assert.Single(result.Declarations, declaration => declaration.Id == "Parent");
        var path = Assert.Single(parent.Reasons, reason =>
            reason.Code == DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched);
        Assert.Contains($"Alternative direct paths to '{id}'", path.Message);
    }

    [Fact]
    public async Task Classify_ConditionalNativeImportPreservesToolingParticipationAndAlternativePaths()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var files = new Dictionary<string, byte[]> { ["runtimes/win-x64/native/probe.dll"] = [0] };
        PackTool(workspace, "NativeChild", files: files);
        PackTool(workspace, "Left", child: "NativeChild");
        PackTool(workspace, "Right", child: "NativeChild");
        PackTool(workspace, "Tool", "build/Tool.targets", files: new Dictionary<string, byte[]>
        {
            ["runtimes/win-x64/native/tool.dll"] = [0]
        });
        var project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="Left" Version="1.0.0" />
                <PackageReference Include="Right" Version="1.0.0" />
                <PackageReference Include="Tool" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project, new Dictionary<string, string>
        {
            ["Consumer.cs"] = """
                using System.Runtime.InteropServices;
                public class Consumer
                {
                    [DllImport("probe")] public static extern void Probe();
                    [DllImport("tool")] public static extern void Tool();
                }
                """
        });
        await RestoreAsync(workspace, consumer);
        var result = await AnalyzeAsync(consumer, TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Declarations.Count);
        Assert.All(result.Declarations, declaration =>
        {
            var absent = Assert.Single(declaration.Contexts, context => context.Context.TargetFramework == "netstandard2.1");
            Assert.Equal(DependencyPresence.Absent, absent.Presence);
            if (declaration.Id == "Tool")
            {
                Assert.Equal(DependencyClassification.Used, declaration.Classification);
                Assert.Contains(declaration.Reasons, reason => reason.Code == DependencyClassificationReasonCode.RuntimeLoadRequestMatched);
            }
            else
            {
                Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
                var reason = Assert.Single(declaration.Reasons, reason =>
                    reason.Code == DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched);
                Assert.Contains("Alternative direct paths", reason.Message);
            }
        });
    }

    [Fact]
    public async Task ToolingImports_RespectConditionsAndExclusions()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Conditional", "build/Conditional.targets");
        PackTool(workspace, "Excluded", "build/Excluded.props");
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Conditional" Version="1.0.0" />
                <PackageReference Include="Excluded" Version="1.0.0" ExcludeAssets="build;buildTransitive" />
              </ItemGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'netstandard2.1'">
                <ExcludeRestorePackageImports>true</ExcludeRestorePackageImports>
              </PropertyGroup>
            </Project>
            """));

        await RestoreAsync(workspace, consumer);
        var result = await AnalyzeAsync(consumer, TestContext.Current.CancellationToken);
        var conditional = Assert.Single(result.Declarations, item => item.Id == "Conditional");
        Assert.Equal(DependencyClassification.Used, conditional.Classification);
        Assert.Contains(conditional.Contexts, item => item.Context.TargetFramework == "netstandard2.1" &&
            item.Classification == DependencyClassification.PossiblyUnused);
        Assert.Contains(conditional.Contexts, item => item.Context.TargetFramework == "net10.0" &&
            item.Classification == DependencyClassification.Used);
        Assert.Equal(DependencyClassification.PossiblyUnused,
            Assert.Single(result.Declarations, item => item.Id == "Excluded").Classification);
    }

    [Theory]
    [InlineData("ExcludeAssets='build'", "ExcludeAssets='build'", true)]
    [InlineData("ExcludeAssets='build'", "", false)]
    [InlineData("", "ExcludeAssets='build'", false)]
    [InlineData("ExcludeAssets='build'", "ExcludeAssets='build;buildTransitive'", false)]
    [InlineData("ExcludeAssets='build;buildTransitive'", "ExcludeAssets='build'", false)]
    [InlineData("ExcludeAssets='build;buildTransitive'", "ExcludeAssets='build;buildTransitive'", true)]
    [InlineData("ExcludeAssets='buildTransitive'", "ExcludeAssets='buildTransitive'", true)]
    [InlineData("IncludeAssets='buildTransitive' ExcludeAssets='build'", "IncludeAssets='buildTransitive' ExcludeAssets='build'", true)]
    [InlineData("ExcludeAssets='build;runtime'", "ExcludeAssets='Runtime;BUILD;build'", true)]
    [InlineData("", "IncludeAssets='all' ExcludeAssets='none'", true)]
    [InlineData("IncludeAssets='none'", "ExcludeAssets='all'", true)]
    [InlineData("", "ExcludeAssets='compile'", false)]
    [InlineData("", "ExcludeAssets='runtime'", false)]
    [InlineData("", "ExcludeAssets='native'", false)]
    [InlineData("", "PrivateAssets='all'", false)]
    public async Task RestoredPackageAssets_MatchEffectiveFlags(string restored, string current, bool valid)
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        static XDocument Project(string metadata) => XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Version="1.0.0" {metadata} />
              </ItemGroup>
            </Project>
            """);

        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", Project(restored));
        await RestoreAsync(workspace, consumer);
        if (restored != current)
        {
            Project(current).Save(consumer.ProjectPath);
        }

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(consumer.ProjectPath);
        LockFile assets = AssetsFileReader.Read(consumer.AssetsFilePath);
        if (valid)
        {
            AssetsFileValidator.Validate(assets, evaluated);
        }
        else
        {
            InvalidDataException error = Assert.Throws<InvalidDataException>(
                () => AssetsFileValidator.Validate(assets, evaluated));
            Assert.Contains("Asset metadata of 'Tool' changed", error.Message);
        }
    }

    [Fact]
    public async Task Check_BuildExclusionOnlyReportsStaleAfterRemoval()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        XDocument project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Version="1.0.0" ExcludeAssets="build" />
              </ItemGroup>
            </Project>
            """);
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project);
        await RestoreAsync(workspace, consumer);
        Task<DotnetCommandResult> CheckAsync() => DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", consumer.ProjectPath, "--check", "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        var fresh = await CheckAsync();
        fresh.EnsureSuccess();
        Assert.DoesNotContain("DTA5002", fresh.StandardOutput);

        project.Descendants("PackageReference").Single().SetAttributeValue("ExcludeAssets", null);
        project.Save(consumer.ProjectPath);
        var stale = await CheckAsync();
        Assert.Equal(3, stale.ExitCode);
        Assert.Contains("DTA5002", stale.StandardOutput);
        Assert.Contains("Asset metadata of 'Tool' changed", stale.StandardOutput);
    }

    [Fact]
    public async Task RestoredPackageAssets_ValidateCentralVersionsAndConditionalFrameworksAcrossRids()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        string central = Path.Combine(workspace.RootPath, "Directory.Packages.props");
        static XDocument Versions(string version) => XDocument.Parse($"""
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Tool" Version="{version}" /></ItemGroup>
            </Project>
            """);
        Versions("1.0.0").Save(central);
        XDocument project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
                <RuntimeIdentifiers Condition="'$(TargetFramework)' == 'net10.0'">win-x64;linux-x64</RuntimeIdentifiers>
                <EnableAppHostPackDownload>false</EnableAppHostPackDownload>
                <EnableRuntimePackDownload>false</EnableRuntimePackDownload>
                <UseAppHost>false</UseAppHost>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Condition="'$(TargetFramework)' == 'net10.0'" ExcludeAssets="build" />
                <PackageReference Include="Tool" Condition="'$(TargetFramework)' == 'netstandard2.1'" ExcludeAssets="build;buildTransitive" />
              </ItemGroup>
            </Project>
            """);
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project);
        await RestoreAsync(workspace, consumer);
        LockFile assets = AssetsFileReader.Read(consumer.AssetsFilePath);
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(consumer.ProjectPath);
        foreach (string rid in new[] { "win-x64", "linux-x64" })
        {
            Assert.Contains(assets.Targets, target => target.RuntimeIdentifier == rid);
            Assert.Contains(evaluated.TargetFrameworks, framework => framework.RuntimeIdentifier == rid);
        }

        AssetsFileValidator.Validate(assets, evaluated);
        Versions("2.0.0").Save(central);
        var staleVersion = Assert.Throws<InvalidDataException>(() =>
            AssetsFileValidator.Validate(assets, ProjectEvaluator.Evaluate(consumer.ProjectPath)));
        Assert.Contains("version", staleVersion.Message, StringComparison.OrdinalIgnoreCase);

        Versions("1.0.0").Save(central);
        project.Descendants("PackageReference").First().SetAttributeValue("ExcludeAssets",
            "$(ExcludedAssets)");
        project.Descendants("PropertyGroup").Single().Add(
            new XElement("ExcludedAssets", new XAttribute("Condition", "'$(RuntimeIdentifier)' != 'win-x64'"), "build"));
        project.Save(consumer.ProjectPath);
        var staleRid = Assert.Throws<InvalidDataException>(() =>
            AssetsFileValidator.Validate(assets, ProjectEvaluator.Evaluate(consumer.ProjectPath)));
        Assert.Contains("Asset metadata of 'Tool' changed", staleRid.Message);
    }

    private static void PackTool(
        TemporaryDotnetWorkspace workspace,
        string id,
        string? asset = null,
        string? child = null,
        IReadOnlyDictionary<string, byte[]>? files = null)
    {
        using ZipArchive package = ZipFile.Open(
            Path.Combine(workspace.FeedPath, $"{id}.{PackageVersion}.nupkg"), ZipArchiveMode.Create);
        string dependencies = child is null ? "" :
            $"<dependencies><dependency id=\"{child}\" version=\"{PackageVersion}\" /></dependencies>";
        using (StreamWriter writer = new(package.CreateEntry($"{id}.nuspec").Open()))
        {
            writer.Write($"""
                <package><metadata>
                  <id>{id}</id><version>{PackageVersion}</version><authors>Fixture</authors>
                  <description>Tooling fixture</description>{dependencies}
                </metadata></package>
                """);
        }

        if (asset is not null)
        {
            using StreamWriter writer = new(package.CreateEntry(asset).Open());
            writer.Write("<Project />");
        }

        if (files is not null)
        {
            foreach (var (path, bytes) in files)
            {
                using Stream stream = package.CreateEntry(path).Open();
                stream.Write(bytes);
            }
        }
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
