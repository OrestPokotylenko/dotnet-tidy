using System.Text.Json.Nodes;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class RemovalEvidenceTests
{
    private const string CompilePath = "ref/net10.0/Probe.dll";

    internal static byte[] CompileReferenceAssembly()
    {
        var compilation = CSharpCompilation.Create("Probe",
            [CSharpSyntaxTree.ParseText("namespace Probe; public sealed class Marker { }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        var result = compilation.Emit(stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        return stream.ToArray();
    }

    [Fact]
    public async Task Restore_DistinguishesTargetAssetsFromPackageFiles()
    {
        using TemporaryDotnetWorkspace workspace = new();
        byte[] bytes = CompileReferenceAssembly();
        var xml = TemporaryProject.CreateProjectDocument();
        var group = new XElement("ItemGroup");
        xml.Root!.Add(group);
        Dictionary<string, string> extras = new()
        {
            ["Only"] = "",
            ["Managed"] = "lib/net10.0/Probe.dll",
            ["Suppressed"] = "lib/net10.0/Probe.dll",
            ["Other"] = "lib/netstandard2.1/Probe.dll",
            ["Future"] = "lib/net11.0/Probe.dll",
            ["Native"] = "runtimes/win-x64/native/probe.dll",
            ["Analyzer"] = "analyzers/dotnet/cs/Probe.dll",
            ["Build"] = "build/Build.targets",
            ["Content"] = "contentFiles/any/any/notes.txt",
            ["Unknown"] = "custom/optional.dat",
            ["Tool"] = "tools/net10.0/any/Probe.dll"
        };
        foreach (var (id, asset) in extras)
        {
            Dictionary<string, byte[]> files = new() { [CompilePath] = bytes };
            if (asset.Length > 0)
            {
                files.Add(asset, id == "Build" ? "<Project/>"u8.ToArray() : bytes);
            }
            PackTool(workspace, id, files: files);
            var item = new XElement("PackageReference", new XAttribute("Include", id), new XAttribute("Version", PackageVersion));
            if (id == "Suppressed")
            {
                item.Add(new XAttribute("ExcludeAssets", "runtime"));
            }
            group.Add(item);
        }
        var projectFile = TemporaryProject.Create(workspace.RootPath, "Comparison", xml);
        await workspace.RestoreSuccessfullyAsync(projectFile);
        var restored = AssetsFileReader.Read(projectFile.AssetsFilePath);
        var graph = Assert.Single(DependencyGraphBuilder.Build(restored));
        foreach (var (id, asset) in extras)
        {
            var lib = Assert.Single(restored.Libraries, l => l.Name == id);
            var assets = graph.Nodes[id].Assets;
            Assert.True(assets.HasLibraryInventory);
            Assert.Contains(CompilePath, assets.Compile);
            Assert.Equal(lib.Files, assets.RestoredPackageFiles);
            if (asset.Length > 0)
            {
                Assert.Contains(asset, lib.Files);
            }
        }
        Assert.NotEmpty(graph.Nodes["Managed"].Assets.Runtime);
        Assert.NotEmpty(graph.Nodes["Other"].Assets.Runtime);
        Assert.Equal("native", Assert.Single(graph.Nodes["Native"].Assets.RuntimeTargets).AssetType);
        Assert.Single(graph.Nodes["Analyzer"].Assets.Analyzers);
        Assert.Single(graph.Nodes["Build"].Assets.Build);
        Assert.Single(graph.Nodes["Content"].Assets.ContentFiles);

        // These packages look alike in the target projection despite different restored files.
        foreach (string id in new[] { "Only", "Suppressed", "Future", "Unknown", "Tool" })
        {
            var node = graph.Nodes[id];
            Assert.Equal([CompilePath], node.Assets.Compile);
            List<DependencyClassificationReason> reasons = [];
            DependencyClassificationReasonFactory.AddAssetReasons(node.Assets, reasons);
            Assert.Empty(reasons);
            DependencyClassificationReasonFactory.AddRestoreEvidence(node, reasons);
            if (id == "Only")
            {
                Assert.Empty(reasons);
            }
            else
            {
                var reason = Assert.Single(reasons);
                Assert.Equal(DependencyClassificationReasonCode.AdditionalPackageFiles, reason.Code);
                Assert.Equal(extras[id], Assert.Single(reason.Evidence).Value);
            }
        }
    }

    [Fact]
    public async Task CommandLine_MalformedInventoryPreservesAnalysisAndEscapesVerboseEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        PackTool(workspace, "Probe", files: new Dictionary<string, byte[]> { [CompilePath] = CompileReferenceAssembly() });
        var project = CreateConsumer(workspace, "Inventory", ["Probe"], "public class A {}");
        await workspace.RestoreSuccessfullyAsync(project);

        // Alter only the restored file list. The installed reference and selected assets stay valid.
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(project.AssetsFilePath, ct))!;
        var files = snapshot["libraries"]!["Probe/1.0.0"]!["files"]!.AsArray();
        files.Add("/bad\0file[red]\u001b");
        files.Add("tools/[extra].dat");
        await File.WriteAllTextAsync(project.AssetsFilePath, snapshot.ToJsonString(), ct);

        var command = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath, "--verbose", "--check"],
            workspace.EnvironmentVariables, ct);
        command.EnsureSuccess();
        Assert.Contains("Possibly unused Probe", command.StandardOutput);
        Assert.Contains("UnsupportedPackageFilePath (Blocking)", command.StandardOutput);
        Assert.Contains(@"/bad\u0000file[red]\u001B", command.StandardOutput);
        Assert.Contains("tools/[extra].dat", command.StandardOutput);
        Assert.DoesNotContain('\0', command.StandardOutput);
        Assert.DoesNotContain('\u001b', command.StandardOutput);
    }

    [Fact]
    public async Task Analyze_LocalNonUsePreservesDownstreamTransitiveUsage()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        PackTool(workspace, "Probe", files: new Dictionary<string, byte[]> { [CompilePath] = CompileReferenceAssembly() });
        var library = CreateConsumer(workspace, "LibraryA", ["Probe"], "public class A {}");
        var consumerProject = TemporaryProject.CreateProjectDocument();
        consumerProject.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", library.ProjectPath))));
        var consumerB = TemporaryProject.Create(workspace.RootPath, "ConsumerB", consumerProject,
            new Dictionary<string, string> { ["Value.cs"] = "public class B { public Probe.Marker Value => null; }" });
        string solution = Path.Combine(workspace.RootPath, "Probe.slnx");
        TemporarySolution.Write(solution, library.ProjectPath, consumerB.ProjectPath);
        await workspace.RestoreSuccessfullyAsync(solution);
        var (project, graphs, usage, assembly, references) = await AnalyzeInputsAsync(library, ct);
        var evaluation = Assert.Single(project.TargetFrameworks);
        var declaration = Assert.Single(evaluation.PackageReferences);
        var location = declaration.DeclarationLocation;
        Assert.NotNull(location);
        Assert.False(declaration.IsImplicitlyDefined);
        Assert.False(location.IsImported);
        Assert.Equal(library.ProjectPath, location.FilePath);
        Assert.Equal("Probe", location.UnevaluatedInclude);
        Assert.True(location.Line > 0 && location.Column > 0);
        var graph = Assert.Single(graphs);
        Assert.Empty(graph.Edges);
        var omitted = graph.Nodes["Probe"].OmittedDependencyIds;
        Assert.NotNull(omitted);
        Assert.Empty(omitted);
        Assert.True(graph.Nodes["Probe"].IsDirectDependency);
        var restored = AssetsFileReader.Read(library.AssetsFilePath);
        Assert.Empty(Assert.Single(Assert.Single(restored.Targets).Libraries, l => l.Name == "Probe").Dependencies);
        Assert.Equal(AnalysisStatus.Success, Assert.Single(assembly.Frameworks).Status);
        Assert.Equal(AnalysisStatus.Success, Assert.Single(references).Status);
        var framework = Assert.Single(usage.Frameworks);
        Assert.Equal(AnalysisStatus.Success, framework.Status);
        var dependency = Assert.Single(framework.Dependencies, d => d.Id == "Probe");
        Assert.Equal(DependencyUsageStatus.NotUsed, dependency.Status);
        var mapping = Assert.Single(dependency.Assemblies);
        Assert.Equal(AssemblyMappingStatus.Mapped, mapping.Status);
        Assert.False(mapping.Assembly.IsUsed);
        Assert.Equal("Probe", mapping.Assembly.Name);
        Assert.True(File.Exists(mapping.Assembly.Path));
        var owner = Assert.Single(mapping.Candidates);
        Assert.Equal("Probe", owner.DependencyId);
        Assert.Equal(mapping.Assembly.Path, owner.AssetPath);

        DependencyAnalysisRequest[] requests =
        [
            new(workspace.RootPath, ProjectPath: library.ProjectPath),
            new(workspace.RootPath, SolutionPath: solution)
        ];
        foreach (var request in requests)
        {
            var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
            Assert.Equal(AnalysisCompletion.Complete, result.Completion);
            var source = Assert.Single(result.Projects, projectFile => projectFile.ProjectPath == library.ProjectPath);
            var local = Assert.Single(source.Classification!.Declarations, d => d.Id == "Probe");
            Assert.True(local.IsModificationAllowed);
            Assert.Equal(DependencyClassification.PossiblyUnused, local.Classification);
            Assert.Contains(local.Reasons, reason => reason.Code == DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed);
            if (request.SolutionPath is null)
            {
                Assert.Single(result.Projects);
            }
            else
            {
                var consumer = Assert.Single(result.Projects, projectFile => projectFile.ProjectPath == consumerB.ProjectPath);
                var transitive = Assert.Single(consumer.Classification!.Contexts, c => c.Id == "Probe");
                Assert.False(transitive.IsDirectDependency);
                Assert.Equal(DependencyClassification.Used, transitive.Classification);
                Assert.Equal(DependencyClassification.Used, Assert.Single(consumer.Classification.Declarations).Classification);
            }
        }
    }

    [Fact]
    public async Task Analyze_UnconditionalReferenceUsageDependsOnConfigurationAndPlatform()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        PackTool(workspace, "Probe", files: new Dictionary<string, byte[]> { [CompilePath] = CompileReferenceAssembly() });
        var xml = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit>
                <OutputType>Exe</OutputType><IsPackable>false</IsPackable>
                <DefineConstants Condition="'$(Configuration)'=='Release'">$(DefineConstants);USE_PROBE</DefineConstants>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Probe" Version="1.0.0" />
                <Compile Include="Extra.src" Condition="'$(Configuration)'=='Release'" />
              </ItemGroup>
              <Import Project="Extra.props" Condition="'$(Platform)'=='x64'" />
            </Project>
            """);
        var projectFile = TemporaryProject.Create(workspace.RootPath, "Config", xml, new Dictionary<string, string>
        {
            ["Program.cs"] = "class Program { static void Main() {}\n#if USE_PROBE\npublic Probe.Marker Value => null;\n#endif\n}",
            ["Extra.src"] = "class Extra { public Probe.Marker Value => null; }",
            ["Extra.props"] = "<Project><ItemGroup><Compile Include=\"Platform.src\" /></ItemGroup></Project>",
            ["Platform.src"] = "class PlatformOnly { public Probe.Marker Value => null; }"
        });
        await workspace.RestoreSuccessfullyAsync(projectFile);
        // Only compilation inputs vary. Reuse the restore and validate it in each context.
        foreach (var (config, platform) in new[] { ("Debug", "AnyCPU"), ("Release", "AnyCPU"), ("Debug", "x64") })
        {
            await File.WriteAllTextAsync(Path.Combine(projectFile.DirectoryPath, "Directory.Build.props"),
                $"<Project><PropertyGroup><Configuration>{config}</Configuration><Platform>{platform}</Platform></PropertyGroup></Project>", ct);
            var (project, graphs, usage, _, _) = await AnalyzeInputsAsync(projectFile, ct);
            var evaluation = Assert.Single(project.TargetFrameworks);
            Assert.Equal(config, evaluation.Configuration);
            Assert.Equal(platform, evaluation.Platform);
            Assert.Empty(Assert.Single(graphs).Edges);
            var framework = Assert.Single(usage.Frameworks);
            Assert.True(framework.Status == AnalysisStatus.Success, string.Join(" ", framework.Diagnostics));
            var dependency = Assert.Single(framework.Dependencies, item => item.Id == "Probe");
            bool used = config == "Release" || platform == "x64";
            Assert.Equal(used ? DependencyUsageStatus.Used : DependencyUsageStatus.NotUsed, dependency.Status);
            var result = DependencySafetyClassifier.Classify(project, graphs, usage, ct: ct);
            Assert.Equal(used ? DependencyClassification.Used : DependencyClassification.PossiblyUnused,
                Assert.Single(result.Declarations, item => item.Id == "Probe").Classification);
        }
    }
}
