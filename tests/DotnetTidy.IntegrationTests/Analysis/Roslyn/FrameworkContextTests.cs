using System.Xml.Linq;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using static DotnetTidy.IntegrationTests.Analysis.Roslyn.RoslynProjectData;

namespace DotnetTidy.IntegrationTests.Analysis.Roslyn;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class FrameworkContextTests(ContractPackageFixture fixture) : IClassFixture<ContractPackageFixture>
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AnalyzeAsync_WithCompatibleLibrary_SelectsRequestedContextBeforeAndAfterBuild(
        bool multiTarget, bool generateConfig)
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject library = TemporaryProject.CreateClassLibrary(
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

        await workspace.RestoreSuccessfullyAsync(consumer);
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
        await workspace.RestoreSuccessfullyAsync(consumer);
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
        TemporaryProject project = TemporaryProject.CreateClassLibrary(workspace, "Library", "public class Marker { }");
        await workspace.RestoreSuccessfullyAsync(project);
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
        await fixture.Package.CopyToAsync(workspace);
        if (version != PackageVersion)
        {
            await ContractPackageFixture.CreateAsync(workspace, version);
        }

        TemporaryProject extensions = TemporaryProject.Create(
            workspace.RootPath, "Extensions", CreateProject("net9.0", [(ContractPackageFixture.Id, PackageVersion)]),
            new Dictionary<string, string>
            {
                ["Extensions.cs"] = "public static class Methods { public static void Run(this Contracts.IService service) { } }"
            });
        XDocument document = CreateProject("net10.0", [(ContractPackageFixture.Id, version)], [extensions]);
        document.Root!.Element("PropertyGroup")!.Element("TargetFramework")!.ReplaceWith(
            new XElement("TargetFrameworks", "net9.0;net10.0"));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath, "Consumer", document,
            new Dictionary<string, string>
            {
                ["Service.cs"] = "public class Service : Contracts.IService { public void Invoke() => this.Run(); }"
            });

        await workspace.RestoreSuccessfullyAsync(consumer);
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

        TemporaryProject netNineProject = TemporaryProject.CreateClassLibrary(
            workspace,
            "NetNineDependency",
            "namespace NetNineDependency; public sealed class Marker { }",
            "net9.0");
        TemporaryProject netTenProject = TemporaryProject.CreateClassLibrary(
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
                    #warning shared
                    namespace MultiTargetConsumer;
                    internal sealed class Value
                    {
                    #if NET9_0
                    #warning older
                        private readonly NetNineDependency.Marker _marker = new();
                    #else
                        private readonly NetTenDependency.Marker _marker = new();
                    #endif
                    }
                    """
            });

        await workspace.RestoreSuccessfullyAsync(consumer);

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(
            consumer.ProjectPath);
        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            TestContext.Current.CancellationToken);

        Assert.All(analysis.Frameworks, framework =>
        {
            AnalysisDiagnostic shared = Assert.Single(framework.Diagnostics,
                item => item.Id == "CS1030" && item.Message.Contains("shared", StringComparison.Ordinal));
            Assert.Equal(framework.TargetFramework, shared.TargetFramework);
            Assert.EndsWith("Consumer.cs(1,10)", shared.Location);
        });
        AnalysisDiagnostic older = Assert.Single(analysis.Frameworks.SelectMany(item => item.Diagnostics),
            item => item.Id == "CS1030" && item.Message.Contains("older", StringComparison.Ordinal));
        Assert.Equal("net9.0", older.TargetFramework);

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

        await workspace.RestoreSuccessfullyAsync(project);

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
}

public sealed class ContractPackageFixture
{
    internal const string Id = "DotnetTidy.Test.Contracts";

    internal PackageArtifact Package
    {
        get;
    } = new(workspace => CreateAsync(workspace, PackageVersion));

    internal static Task CreateAsync(TemporaryDotnetWorkspace workspace, string version) =>
        CreatePackageAsync(workspace, Id, "Contracts", "namespace Contracts; public interface IService { }",
            "net9.0", version);
}
