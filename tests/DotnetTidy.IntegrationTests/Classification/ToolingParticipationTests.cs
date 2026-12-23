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
        const string AnalyzerMembers = """
            public override System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.DiagnosticDescriptor>
                SupportedDiagnostics => [];
            public override void Initialize(Microsoft.CodeAnalysis.Diagnostics.AnalysisContext context) =>
                Observation.Record("analyzer-initialize");
            """;
        const string AnalyzerBase = $$"""
            public abstract class CheckerBase : Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer
            {
                {{AnalyzerMembers}}
            }
            """;
        byte[] helper = CompileTool("Support", """
            public static class Support { public static string Text => "public class Generated {}"; }
            """);
        byte[] generator = CompileTool("Producer", """
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.Diagnostics;
            [DiagnosticAnalyzer(LanguageNames.CSharp)]
            public sealed class Mixed : CheckerBase
            {
                public Mixed() => Observation.Record("mixed");
            }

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
            """ + Environment.NewLine + AnalyzerBase, helper);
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
        // Keep each package independently classifiable while sharing one restore and baseline.
        List<string> checkers = [];
        void PackChecker(string name, string languages = "LanguageNames.CSharp",
            string baseType = "CheckerBase", string constructor = "", byte[]? dependency = null)
        {
            string source = $$"""
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.Diagnostics;
                [DiagnosticAnalyzer({{languages}})]
                public sealed class Checker : {{baseType}}
                {
                    public Checker()
                    {
                        Observation.Record("{{name}}");
                        {{constructor}}
                    }
                    {{(baseType == "DiagnosticAnalyzer" ? AnalyzerMembers : "")}}
                }
                internal static class Startup
                {
                    [System.Runtime.CompilerServices.ModuleInitializer]
                    internal static void Start() => Observation.Record("{{name}}-module");
                }
                """;
            if (dependency is null && baseType == "CheckerBase")
            {
                source += Environment.NewLine + AnalyzerBase;
            }

            PackTool(workspace, name, files: new Dictionary<string, byte[]>
            {
                [Folder + name + ".dll"] = CompileTool(name, source, dependency)
            });
            checkers.Add(name);
        }

        PackChecker("Checker", baseType: "DiagnosticAnalyzer");
        PackChecker("Throwing", constructor: "throw new System.InvalidOperationException();");
        PackChecker("Ordinary", baseType: "object");
        PackChecker("ForeignChecker", "LanguageNames.VisualBasic");
        PackChecker("Bilingual", "LanguageNames.VisualBasic, LanguageNames.CSharp");
        // Only the fixture compiler gets this base assembly. Resolving the analyzer type would fail.
        PackChecker("MissingBase", dependency: CompileTool("UnshippedBase", AnalyzerBase));

        string[] packages = ["Bundle", "Other", .. checkers];
        XDocument project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
            </Project>
            """);
        project.Root!.Add(new XElement("ItemGroup", packages.Select(id =>
            new XElement("PackageReference", new XAttribute("Include", id),
                new XAttribute("Version", "1.0.0"), new XAttribute("PrivateAssets", "all")))));
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project,
            new Dictionary<string, string> { ["Consumer.cs"] = "public class Consumer : Generated {}" });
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
        string hook = CreateLoadObserver(workspace, ["Producer", "Support", "Plain", "Foreign", .. checkers]);
        // Load the actual restored image without resolving its missing base or executing its code.
        // Keep this positive control out of both compilation processes.
        string control = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "control")).FullName;
        var controlResult = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--help"],
            new Dictionary<string, string>(workspace.EnvironmentVariables)
            {
                ["DOTNET_STARTUP_HOOKS"] = hook,
                ["TIDY_TEST_OBSERVATIONS"] = control,
                ["TIDY_TEST_LOAD_CONTROL"] = Path.Combine(workspace.PackageCachePath,
                    "missingbase", "1.0.0", Folder, "MissingBase.dll")
            }, TestContext.Current.CancellationToken);
        controlResult.EnsureSuccess();
        Assert.Equal(["load-MissingBase"], Events(control));

        string baseline = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "baseline")).FullName;
        string inspected = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "inspected")).FullName;
        (await AnalyzeToolingAsync(workspace, wrapper, baseline, hook)).EnsureSuccess();
        var result = await AnalyzeToolingAsync(workspace, consumer, inspected, hook);
        result.EnsureSuccess();
        string output = result.StandardOutput;
        string[] expected = Events(baseline);
        Assert.Contains("constructor", expected);
        Assert.Contains("initialize", expected);
        Assert.Contains("output", expected);
        Assert.Contains("load-Producer", expected);
        Assert.Contains("load-Support", expected);
        Assert.All(expected, name => Assert.True(name is "constructor" or "initialize" or "output" or
            "load-Producer" or "load-Support", name));
        string[] actual = Events(inspected);
        Assert.True(expected.SequenceEqual(actual),
            $"Compilation [{string.Join(", ", expected)}], analysis [{string.Join(", ", actual)}]");
        Assert.Contains("Used Bundle", output);
        string[] details = [.. output.Split('\n').SkipWhile(line => line.Trim() != "Details").Skip(1)];
        foreach (string package in checkers)
        {
            int header = Array.FindIndex(details, line =>
                line.TrimEnd().EndsWith($"Possibly unused {package} 1.0.0", StringComparison.Ordinal));
            Assert.True(header >= 0, $"Missing verbose declaration for {package}.");
            string reasons = string.Join(" ", details.Skip(header + 1)
                .TakeWhile(line => line.StartsWith("      ", StringComparison.Ordinal) && line.Trim() != "Contexts")
                .Select(line => line.Trim()));
            Assert.Contains("AnalyzerReferenceRegistered (Informational): " +
                "The file was registered as a Roslyn analyzer reference. " +
                $"Asset evidence (1): {Folder}{package}.dll", reasons);
        }
        Assert.DoesNotContain("DTU2014", output);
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

    private static string CreateLoadObserver(TemporaryDotnetWorkspace workspace, string[] fixtures)
    {
        // A runtime startup hook subscribes before the CLI enters Main, including in the wrapper run.
        string path = Path.Combine(workspace.RootPath, "ToolingLoadObserver.dll");
        File.WriteAllBytes(path, CompileTool("ToolingLoadObserver", $$"""
            using System;
            using System.IO;
            using System.Reflection;
            public static class StartupHook
            {
                public static void Initialize()
                {
                    // Do not instrument SDK or build host processes launched by the CLI.
                    Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
                    AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
                    {
                        string name = args.LoadedAssembly.GetName().Name;
                        if (name is {{string.Join(" or ", fixtures.Select(name => $"\"{name}\""))}})
                            Observation.Record("load-" + name);
                    };
                    string control = Environment.GetEnvironmentVariable("TIDY_TEST_LOAD_CONTROL");
                    if (!string.IsNullOrEmpty(control))
                        Assembly.Load(File.ReadAllBytes(control));
                }
            }
            """));
        return path;
    }

    // Roslyn can keep generator DLLs mapped until process exit on Windows.
    private static Task<DotnetCommandResult> AnalyzeToolingAsync(
        TemporaryDotnetWorkspace workspace, TemporaryProject consumer,
        string? observationDirectory = null, string? hook = null, string option = "--verbose")
    {
        Dictionary<string, string> environment = new(workspace.EnvironmentVariables)
        {
            ["TIDY_TEST_OBSERVATIONS"] = observationDirectory ?? string.Empty,
            ["TIDY_TEST_LOAD_CONTROL"] = string.Empty
        };
        if (hook is not null)
        {
            environment["DOTNET_STARTUP_HOOKS"] = hook;
        }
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
