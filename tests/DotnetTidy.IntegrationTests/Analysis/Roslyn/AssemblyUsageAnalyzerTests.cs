using System.Xml.Linq;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace DotnetTidy.IntegrationTests.Analysis.Roslyn;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class AssemblyUsageAnalyzerTests
{
    private const string UsedPackageId = "DotnetTidy.Test.Used";
    private const string UnusedPackageId = "DotnetTidy.Test.Unused";
    private const string PackageVersion = "1.0.0";

    [Fact]
    public async Task AnalyzeAsync_WithUsedAndUnusedPackages_ReturnsSuccessEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();

        await CreatePackageAsync(
            workspace,
            UsedPackageId,
            "UsedPackage",
            "namespace UsedPackage; public sealed class Marker { }");
        await CreatePackageAsync(
            workspace,
            UnusedPackageId,
            "UnusedPackage",
            "namespace UnusedPackage; public sealed class Marker { }");

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "Consumer",
            CreateProject(
                targetFramework: "net10.0",
                packageReferences:
                [
                    (UsedPackageId, PackageVersion),
                    (UnusedPackageId, PackageVersion)
                ]),
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace Consumer; internal sealed class Value { private readonly UsedPackage.Marker _marker = new(); }"
            });

        await RestoreAsync(workspace, consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);

        AssemblyUsage used = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "UsedPackage");
        AssemblyUsage unused = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "UnusedPackage");

        Assert.True(used.IsUsed);
        Assert.False(unused.IsUsed);
        Assert.Equal("1.0.0.0", used.Version);
        Assert.Contains("UsedPackage, Version=1.0.0.0", used.Identity);
        Assert.NotNull(used.Path);
        Assert.True(File.Exists(used.Path));
        Assert.Null(used.ReferencedProjectPath);
    }

    [Fact]
    public async Task AnalyzeAsync_WithProjectReferences_PreservesProjectIdentity()
    {
        using TemporaryDotnetWorkspace workspace = new();

        TemporaryProject usedProject = CreateClassLibrary(
            workspace,
            "UsedProject",
            "namespace UsedProject; public sealed class Marker { }");
        TemporaryProject unusedProject = CreateClassLibrary(
            workspace,
            "UnusedProject",
            "namespace UnusedProject; public sealed class Marker { }");
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "ProjectConsumer",
            CreateProject(
                targetFramework: "net10.0",
                projectReferences: [usedProject, unusedProject]),
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace ProjectConsumer; internal sealed class Value { private readonly UsedProject.Marker _marker = new(); }"
            });

        await RestoreAsync(workspace, consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);

        AssemblyUsage used = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "UsedProject");
        AssemblyUsage unused = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "UnusedProject");

        Assert.True(used.IsUsed);
        Assert.False(unused.IsUsed);
        Assert.Equal(usedProject.ProjectPath, used.ReferencedProjectPath);
        Assert.Equal(unusedProject.ProjectPath, unused.ReferencedProjectPath);
        Assert.Null(used.Path);
        Assert.Null(unused.Path);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AnalyzeAsync_WithCompatibleLibrary_SelectsRequestedContextBeforeAndAfterBuild(
        bool multiTarget, bool generateConfig)
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject library = CreateClassLibrary(
            workspace, "Lower", "namespace Lower; public sealed class Marker { }", "net9.0");
        XDocument document = CreateProject("net10.0", projectReferences: [library]);
        XElement properties = document.Root!.Element("PropertyGroup")!;
        properties.Add(new XElement("GenerateMSBuildEditorConfigFile", generateConfig));
        if (multiTarget)
        {
            properties.Element("TargetFramework")!.ReplaceWith(
                new XElement("TargetFrameworks", "net9.0;net10.0"));
        }

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath, "Consumer", document,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] = """
                    public class Consumer
                    {
                    #if NET10_0
                        public Lower.Marker Create() => new();
                    #endif
                    }
                    """
            });

        await RestoreAsync(workspace, consumer);
        Assert.False(Directory.Exists(Path.Combine(library.DirectoryPath, "bin")));
        await VerifyAsync();
        DotnetCommandResult build = await DotnetCommand.RunAsync(
            workspace.RootPath, ["build", consumer.ProjectPath, "-c", "Debug", "--no-restore"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        build.EnsureSuccess();
        await VerifyAsync();

        async Task VerifyAsync()
        {
            ProjectUsageAnalysis result = await AssemblyUsageAnalyzer.AnalyzeAsync(
                ProjectEvaluator.Evaluate(consumer.ProjectPath), TestContext.Current.CancellationToken);
            Assert.Equal<string>(multiTarget ? ["net9.0", "net10.0"] : ["net10.0"],
                result.Frameworks.Select(context => context.TargetFramework));
            Assert.All(result.Frameworks, context =>
            {
                Assert.Equal(AnalysisStatus.Success, context.Status);
                AssemblyUsage reference = Assert.Single(context.Assemblies, item => item.Name == "Lower");
                Assert.Equal(library.ProjectPath, reference.ReferencedProjectPath);
                Assert.Equal(context.TargetFramework == "net10.0", reference.IsUsed);
            });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnalyzeAsync_WithUnidentifiableContext_FailsConservatively(bool sharedOutput)
    {
        using TemporaryDotnetWorkspace workspace = new();
        XDocument document = CreateProject("net10.0");
        XElement properties = document.Root!.Element("PropertyGroup")!;
        properties.Add(new XElement("GenerateMSBuildEditorConfigFile", false));
        if (sharedOutput)
        {
            properties.Element("TargetFramework")!.ReplaceWith(
                new XElement("TargetFrameworks", "net9.0;net10.0"));
            properties.Add(new XElement("AppendTargetFrameworkToOutputPath", false));
        }
        else
        {
            document.Root.Add(new XElement("ItemGroup",
                new XElement("GlobalAnalyzerConfigFiles", new XAttribute("Include", "override.globalconfig"))));
        }

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath, "Consumer", document,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] = "public class Consumer { }",
                ["override.globalconfig"] = "is_global = true\nbuild_property.TargetFramework = net8.0"
            });
        await RestoreAsync(workspace, consumer);
        ProjectUsageAnalysis result = await AssemblyUsageAnalyzer.AnalyzeAsync(
            ProjectEvaluator.Evaluate(consumer.ProjectPath), TestContext.Current.CancellationToken);
        Assert.NotEmpty(result.Frameworks);
        Assert.All(result.Frameworks, context =>
        {
            Assert.Equal(AnalysisStatus.Failed, context.Status);
            Assert.Empty(context.Assemblies);
            Assert.Contains(context.Diagnostics, diagnostic =>
                diagnostic.Source == "MSBuildWorkspace" &&
                diagnostic.Message.Contains(sharedOutput ? "Multiple Roslyn projects" : "net8.0", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task AnalyzeAsync_WithMissingTargetPath_DoesNotGuessContext()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = CreateClassLibrary(workspace, "Library", "public class Marker { }");
        await RestoreAsync(workspace, project);
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(project.ProjectPath);
        EvaluatedTargetFramework context = Assert.Single(evaluated.TargetFrameworks);
        ProjectUsageAnalysis result = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated with
            {
                TargetFrameworks = [context with { TargetPath = null }]
            },
            TestContext.Current.CancellationToken);

        FrameworkUsageAnalysis failed = Assert.Single(result.Frameworks);
        Assert.Equal(AnalysisStatus.Failed, failed.Status);
        Assert.Empty(failed.Assemblies);
        Assert.Contains(failed.Diagnostics, diagnostic =>
            diagnostic.Message.Contains("TargetPath", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    public async Task AnalyzeAsync_WithCrossFrameworkExtension_BindsContractInConsumer(string version)
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string Contract = "DotnetTidy.Test.Contracts";
        const string Source = "namespace Contracts; public interface IService { }";
        await CreatePackageAsync(workspace, Contract, "Contracts", Source, "net9.0");
        if (version != PackageVersion)
        {
            await CreatePackageAsync(workspace, Contract, "Contracts", Source, "net9.0", version);
        }

        TemporaryProject extensions = TemporaryProject.Create(
            workspace.RootPath, "Extensions", CreateProject("net9.0", [(Contract, PackageVersion)]),
            new Dictionary<string, string>
            {
                ["Extensions.cs"] = "public static class Methods { public static void Run(this Contracts.IService service) { } }"
            });
        XDocument document = CreateProject("net10.0", [(Contract, version)], [extensions]);
        document.Root!.Element("PropertyGroup")!.Element("TargetFramework")!.ReplaceWith(
            new XElement("TargetFrameworks", "net9.0;net10.0"));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath, "Consumer", document,
            new Dictionary<string, string>
            {
                ["Service.cs"] = "public class Service : Contracts.IService { public void Invoke() => this.Run(); }"
            });

        await RestoreAsync(workspace, consumer);
        ProjectUsageAnalysis result = await AssemblyUsageAnalyzer.AnalyzeAsync(
            ProjectEvaluator.Evaluate(consumer.ProjectPath), TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Frameworks.Count);
        Assert.All(result.Frameworks, context =>
        {
            Assert.Equal(AnalysisStatus.Success, context.Status);
            AssemblyUsage contract = Assert.Single(context.Assemblies, item => item.Name == "Contracts");
            Assert.True(contract.IsUsed);
            Assert.Equal(version + ".0", contract.Version);
            AssemblyUsage extension = Assert.Single(context.Assemblies, item => item.Name == "Extensions");
            Assert.Equal(extensions.ProjectPath, extension.ReferencedProjectPath);
            Assert.True(extension.IsUsed);
        });
    }

    [Fact]
    public async Task AnalyzeAsync_WithConditionalMultiTargetReferences_AnalyzesFrameworksIndependently()
    {
        using TemporaryDotnetWorkspace workspace = new();

        TemporaryProject netNineProject = CreateClassLibrary(
            workspace,
            "NetNineDependency",
            "namespace NetNineDependency; public sealed class Marker { }",
            "net9.0");
        TemporaryProject netTenProject = CreateClassLibrary(
            workspace,
            "NetTenDependency",
            "namespace NetTenDependency; public sealed class Marker { }");

        XDocument project = new(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFrameworks", "net9.0;net10.0"),
                    new XElement("NuGetAudit", "false")),
                CreateConditionalProjectReference(
                    "net9.0",
                    netNineProject.ProjectPath),
                CreateConditionalProjectReference(
                    "net10.0",
                    netTenProject.ProjectPath)));

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "MultiTargetConsumer",
            project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] = """
                    namespace MultiTargetConsumer;
                    internal sealed class Value
                    {
                    #if NET9_0
                        private readonly NetNineDependency.Marker _marker = new();
                    #else
                        private readonly NetTenDependency.Marker _marker = new();
                    #endif
                    }
                    """
            });

        await RestoreAsync(workspace, consumer);

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            consumer.ProjectPath);
        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            TestContext.Current.CancellationToken);

        Assert.Collection(
            analysis.Frameworks,
            netNine =>
            {
                Assert.Equal("net9.0", netNine.TargetFramework);
                Assert.Equal(AnalysisStatus.Success, netNine.Status);
                Assert.True(Assert.Single(
                    netNine.Assemblies,
                    assembly => assembly.Name == "NetNineDependency").IsUsed);
                Assert.DoesNotContain(
                    netNine.Assemblies,
                    assembly => assembly.Name == "NetTenDependency");
            },
            netTen =>
            {
                Assert.Equal("net10.0", netTen.TargetFramework);
                Assert.Equal(AnalysisStatus.Success, netTen.Status);
                Assert.True(Assert.Single(
                    netTen.Assemblies,
                    assembly => assembly.Name == "NetTenDependency").IsUsed);
                Assert.DoesNotContain(
                    netTen.Assemblies,
                    assembly => assembly.Name == "NetNineDependency");
            });
    }

    [Fact]
    public async Task AnalyzeAsync_WithFrameworkSpecificError_AssignsStatusPerFramework()
    {
        using TemporaryDotnetWorkspace workspace = new();
        XDocument projectDocument = new(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFrameworks", "net9.0;net10.0"),
                    new XElement("NuGetAudit", "false"))));
        TemporaryProject project = TemporaryProject.Create(
            workspace.RootPath,
            "MixedStatus",
            projectDocument,
            new Dictionary<string, string>
            {
                ["Marker.cs"] = """
                    namespace MixedStatus;
                    internal sealed class Marker
                    {
                    #if NET9_0
                        private MissingType _value;
                    #else
                        private object _value = new();
                    #endif
                    }
                    """
            });

        await RestoreAsync(workspace, project);

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            project.ProjectPath);
        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            TestContext.Current.CancellationToken);

        Assert.Collection(
            analysis.Frameworks,
            netNine =>
            {
                Assert.Equal("net9.0", netNine.TargetFramework);
                Assert.Equal(AnalysisStatus.Incomplete, netNine.Status);
                Assert.All(
                    netNine.Assemblies,
                    assembly => Assert.Null(assembly.IsUsed));
            },
            netTen =>
            {
                Assert.Equal("net10.0", netTen.TargetFramework);
                Assert.Equal(AnalysisStatus.Success, netTen.Status);
                Assert.Contains(
                    netTen.Assemblies,
                    assembly => assembly.IsUsed == false);
            });
    }

    [Fact]
    public async Task AnalyzeAsync_WithCompilationErrors_ReturnsIncompleteWithoutNegativeEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();

        TemporaryProject project = TemporaryProject.Create(
            workspace.RootPath,
            "BrokenCompilation",
            CreateProject("net10.0"),
            new Dictionary<string, string>
            {
                ["Broken.cs"] =
                    "namespace BrokenCompilation; internal sealed class Broken { MissingType Value; }"
            });

        await RestoreAsync(workspace, project);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            project,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.Contains(
            result.Diagnostics,
            diagnostic =>
                diagnostic.Source == "Compiler" &&
                diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
        Assert.All(result.Assemblies, assembly => Assert.Null(assembly.IsUsed));
    }

    [Fact]
    public async Task AnalyzeAsync_WithWorkspaceDiagnostics_ReturnsIncompleteWithoutNegativeEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = TemporaryProject.Create(
            workspace.RootPath,
            "MissingProjectReference",
            CreateProject("net10.0"),
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    "namespace MissingProjectReference; internal sealed class Marker { }"
            });

        await RestoreAsync(workspace, project);

        XDocument projectDocument = XDocument.Load(project.ProjectPath);
        projectDocument.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "ProjectReference",
                new XAttribute(
                    "Include",
                    Path.Combine(
                        workspace.RootPath,
                        "Missing",
                        "Missing.csproj")))));
        projectDocument.Save(project.ProjectPath);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            project,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Source == "MSBuildWorkspace");
        Assert.Contains(result.Assemblies, assembly => assembly.IsUsed == true);
        Assert.All(result.Assemblies, assembly => Assert.NotEqual(false, assembly.IsUsed));
    }

    [Fact]
    public async Task AnalyzeAsync_WithPackageContainingMultipleAssemblies_TracksEachAssembly()
    {
        using TemporaryDotnetWorkspace workspace = new();

        TemporaryProject auxiliary = CreateClassLibrary(
            workspace,
            "MultiPackageAuxiliary",
            "namespace MultiPackageAuxiliary; public sealed class Marker { }");
        await RestoreAsync(workspace, auxiliary);
        DotnetCommandResult build = await workspace.BuildAsync(
            auxiliary,
            TestContext.Current.CancellationToken);
        build.EnsureSuccess();

        string auxiliaryAssemblyPath = Path.Combine(
            auxiliary.DirectoryPath,
            "bin",
            "Release",
            "net10.0",
            "MultiPackageAuxiliary.dll");
        XDocument packageDocument = CreateProject("net10.0");
        XElement properties = packageDocument.Root!.Element("PropertyGroup")!;
        properties.Add(
            new XElement("PackageId", "DotnetTidy.Test.MultiAssembly"),
            new XElement("PackageVersion", PackageVersion),
            new XElement("AssemblyName", "MultiPackageMain"),
            new XElement("Authors", "DotnetTidy"),
            new XElement("Description", "Multi-assembly integration test package."));
        packageDocument.Root.Add(new XElement(
            "ItemGroup",
            new XElement(
                "None",
                new XAttribute("Include", auxiliaryAssemblyPath),
                new XAttribute("Pack", "true"),
                new XAttribute("PackagePath", "lib/net10.0"))));

        TemporaryProject package = TemporaryProject.Create(
            workspace.RootPath,
            "MultiPackageMain",
            packageDocument,
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    "namespace MultiPackageMain; public sealed class Marker { }"
            });
        await workspace.CreatePackageAsync(
            package,
            TestContext.Current.CancellationToken);

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "MultiAssemblyConsumer",
            CreateProject(
                "net10.0",
                packageReferences:
                [("DotnetTidy.Test.MultiAssembly", PackageVersion)]),
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace MultiAssemblyConsumer; internal sealed class Value { private readonly MultiPackageAuxiliary.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);
        Assert.True(Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "MultiPackageAuxiliary").IsUsed);
        Assert.False(Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "MultiPackageMain").IsUsed);
    }

    [Fact]
    public async Task AnalyzeAsync_WithSourceGeneratedUsage_ReportsGeneratedReferenceAsUsed()
    {
        using TemporaryDotnetWorkspace workspace = new();

        await CreatePackageAsync(
            workspace,
            UsedPackageId,
            "GeneratedDependency",
            "namespace GeneratedDependency; public sealed class Marker { }");

        string generatorPath = CreateSourceGenerator();
        XDocument projectDocument = CreateProject(
            "net10.0",
            packageReferences: [(UsedPackageId, PackageVersion)]);
        projectDocument.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "Analyzer",
                new XAttribute("Include", generatorPath))));

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "GeneratedConsumer",
            projectDocument,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace GeneratedConsumer; internal sealed class ConsumerMarker { }"
            });
        await RestoreAsync(workspace, consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer,
            TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);
        AssemblyUsage generatedDependency = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "GeneratedDependency");
        Assert.True(generatedDependency.IsUsed);
    }

    [Fact]
    public async Task AnalyzeAsync_WhenProjectCannotBeLoaded_ReturnsFailedWithoutAssemblies()
    {
        using TemporaryDotnetWorkspace workspace = new();
        string missingPath = Path.Combine(
            workspace.RootPath,
            "Missing",
            "Missing.csproj");
        var evaluated = new EvaluatedProject(
            missingPath,
            [CreateEvaluatedFramework("net10.0")]);

        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            TestContext.Current.CancellationToken);

        FrameworkUsageAnalysis result = Assert.Single(analysis.Frameworks);
        Assert.Equal(AnalysisStatus.Failed, result.Status);
        Assert.Empty(result.Assemblies);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
    }

    [Fact]
    public async Task AnalyzeAsync_WithCancellation_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var evaluated = new EvaluatedProject(
            "unused.csproj",
            [CreateEvaluatedFramework("net10.0")]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AssemblyUsageAnalyzer.AnalyzeAsync(evaluated, cancellation.Token));
    }

    private static async Task CreatePackageAsync(
        TemporaryDotnetWorkspace workspace,
        string packageId,
        string assemblyName,
        string source,
        string targetFramework = "net10.0",
        string version = PackageVersion)
    {
        XDocument project = CreateProject(targetFramework);
        XElement properties = project.Root!.Element("PropertyGroup")!;
        properties.Add(
            new XElement("PackageId", packageId),
            new XElement("Version", version),
            new XElement("AssemblyName", assemblyName),
            new XElement("Authors", "DotnetTidy"),
            new XElement("Description", "Integration test package."));

        TemporaryProject package = TemporaryProject.Create(
            workspace.RootPath,
            version == PackageVersion ? assemblyName : assemblyName + version,
            project,
            new Dictionary<string, string> { ["Marker.cs"] = source });

        await workspace.CreatePackageAsync(
            package,
            TestContext.Current.CancellationToken);
    }

    private static TemporaryProject CreateClassLibrary(
        TemporaryDotnetWorkspace workspace,
        string name,
        string source,
        string targetFramework = "net10.0")
    {
        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            CreateProject(targetFramework),
            new Dictionary<string, string> { ["Marker.cs"] = source });
    }

    private static XDocument CreateProject(
        string targetFramework,
        IReadOnlyList<(string Id, string Version)>? packageReferences = null,
        IReadOnlyList<TemporaryProject>? projectReferences = null)
    {
        var root = new XElement(
            "Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement(
                "PropertyGroup",
                new XElement("TargetFramework", targetFramework),
                new XElement("NuGetAudit", "false")));

        if (packageReferences is not null)
        {
            root.Add(new XElement(
                "ItemGroup",
                packageReferences.Select(reference =>
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", reference.Id),
                        new XAttribute("Version", reference.Version)))));
        }

        if (projectReferences is not null)
        {
            root.Add(new XElement(
                "ItemGroup",
                projectReferences.Select(reference =>
                    new XElement(
                        "ProjectReference",
                        new XAttribute("Include", reference.ProjectPath)))));
        }

        return new XDocument(root);
    }

    private static XElement CreateConditionalProjectReference(
        string targetFramework,
        string projectPath)
    {
        return new XElement(
            "ItemGroup",
            new XAttribute(
                "Condition",
                $"'$(TargetFramework)' == '{targetFramework}'"),
            new XElement(
                "ProjectReference",
                new XAttribute("Include", projectPath)));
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

    private static async Task<FrameworkUsageAnalysis>
        AnalyzeSingleFrameworkAsync(
            TemporaryProject project,
            CancellationToken ct)
    {
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            project.ProjectPath);
        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            ct);

        return Assert.Single(analysis.Frameworks);
    }

    private static EvaluatedTargetFramework CreateEvaluatedFramework(
        string targetFramework)
    {
        return new EvaluatedTargetFramework(
            TargetFramework: targetFramework,
            Configuration: "Debug",
            Platform: "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences: [],
            ProjectReferences: [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }

    private static string CreateSourceGenerator()
    {
        const string GeneratorSource = """
            using Microsoft.CodeAnalysis;

            [Generator]
            public sealed class ExternalUsageGenerator : IIncrementalGenerator
            {
                public void Initialize(IncrementalGeneratorInitializationContext context)
                {
                    context.RegisterPostInitializationOutput(static output =>
                        output.AddSource(
                            "GeneratedUsage.g.cs",
                            "namespace GeneratedConsumer; internal sealed class GeneratedValue { private readonly GeneratedDependency.Marker _marker = new(); }"));
                }
            }
            """;

        string generatorPath = Path.Combine(
            AppContext.BaseDirectory,
            "ExternalUsageGenerator.dll");

        string[] platformAssemblies = ((string?)AppContext.GetData(
            "TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        MetadataReference[] references = [.. platformAssemblies
            .Append(typeof(IIncrementalGenerator).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))];

        CSharpCompilation compilation = CSharpCompilation.Create(
            "ExternalUsageGenerator",
            [CSharpSyntaxTree.ParseText(GeneratorSource)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        EmitResult emitResult = compilation.Emit(generatorPath);

        if (!emitResult.Success)
        {
            throw new InvalidOperationException(string.Join(
                Environment.NewLine,
                emitResult.Diagnostics));
        }

        return generatorPath;
    }
}
