using System.Xml.Linq;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using static DotnetTidy.IntegrationTests.Analysis.Roslyn.RoslynProjectData;

namespace DotnetTidy.IntegrationTests.Analysis.Roslyn;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class AssemblyUsageAnalyzerTests
{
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

        await workspace.RestoreSuccessfullyAsync(consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer.ProjectPath,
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

        TemporaryProject usedProject = TemporaryProject.CreateClassLibrary(
            workspace,
            "UsedProject",
            "namespace UsedProject; public sealed class Marker { }");
        TemporaryProject unusedProject = TemporaryProject.CreateClassLibrary(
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

        await workspace.RestoreSuccessfullyAsync(consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer.ProjectPath,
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

        await workspace.RestoreSuccessfullyAsync(project);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            project.ProjectPath,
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

        await workspace.RestoreSuccessfullyAsync(project);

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
            project.ProjectPath,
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

        TemporaryProject auxiliary = TemporaryProject.CreateClassLibrary(
            workspace,
            "MultiPackageAuxiliary",
            "namespace MultiPackageAuxiliary; public sealed class Marker { }");
        await workspace.RestoreAndBuildAsync(auxiliary, TestContext.Current.CancellationToken);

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
        await workspace.RestoreSuccessfullyAsync(consumer);

        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            consumer.ProjectPath,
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
        const string ChildProject = "DOTNET_TIDY_GENERATOR_TEST_PROJECT";
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(ChildProject) is string path)
        {
            await VerifyGeneratedUsageAsync(path);
            return;
        }

        using TemporaryDotnetWorkspace workspace = new();

        await CreatePackageAsync(
            workspace,
            UsedPackageId,
            "GeneratedDependency",
            "namespace GeneratedDependency; public sealed class Marker { }");

        string generatorPath = CreateSourceGenerator(workspace);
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
        await workspace.RestoreSuccessfullyAsync(consumer);

        if (!OperatingSystem.IsWindows())
        {
            await VerifyGeneratedUsageAsync(consumer.ProjectPath);
            return;
        }

        // Roslyn keeps the generator mapped until process exit on Windows. The parent
        // owns the workspace and deletes it only after the analyzer process exits.
        Type testClass = typeof(AssemblyUsageAnalyzerTests);
        string method = $"{testClass.FullName}.{nameof(AnalyzeAsync_WithSourceGeneratedUsage_ReportsGeneratedReferenceAsUsed)}";
        string report = Path.Combine(workspace.RootPath, "generator-result.xml");
        Dictionary<string, string> environment = new(workspace.EnvironmentVariables)
        {
            [ChildProject] = consumer.ProjectPath
        };
        DotnetCommandResult child = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [testClass.Assembly.Location, "-method", method, "-failSkips", "-result-xml", report],
            environment,
            TestContext.Current.CancellationToken);
        child.EnsureSuccess();
        XElement test = Assert.Single(XDocument.Load(report).Descendants("test"));
        Assert.Equal("Pass", test.Attribute("result")?.Value);
    }

    private static async Task VerifyGeneratedUsageAsync(string projectPath)
    {
        FrameworkUsageAnalysis result = await AnalyzeSingleFrameworkAsync(
            projectPath,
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

    private static string CreateSourceGenerator(TemporaryDotnetWorkspace workspace)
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

        string generatorPath = Path.Combine(workspace.RootPath, "ExternalUsageGenerator.dll");
        File.WriteAllBytes(generatorPath, TestAssemblyCompiler.Compile("ExternalUsageGenerator", [GeneratorSource]));
        return generatorPath;
    }
}
