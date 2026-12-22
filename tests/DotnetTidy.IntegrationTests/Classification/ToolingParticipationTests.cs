using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using NuGet.ProjectModel;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class ToolingParticipationTests
{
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

        await workspace.RestoreSuccessfullyAsync(consumer);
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

        await workspace.RestoreSuccessfullyAsync(consumer);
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
        TemporarySolution.Write(Path.Combine(workspace.RootPath, Solution),
            projects.Select(project => project.ProjectPath).ToArray());
        await workspace.RestoreSuccessfullyAsync(Solution);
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

        await workspace.RestoreSuccessfullyAsync(consumer);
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

    private static byte[] CompileTool(string name, string source, byte[]? helper = null)
    {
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
        return TestAssemblyCompiler.Compile(name, [source, Recorder], helper);
    }
}
