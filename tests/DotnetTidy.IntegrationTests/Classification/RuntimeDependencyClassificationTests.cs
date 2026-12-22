using System.Xml.Linq;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class RuntimeDependencyClassificationTests
{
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
        await workspace.RestoreSuccessfullyAsync(consumer);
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
        await workspace.RestoreSuccessfullyAsync(consumer);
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
        await workspace.RestoreSuccessfullyAsync(consumer);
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
}
