using System.Security.Cryptography;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Discovery;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class EvidenceIntegrityTests
{
    private static readonly BuildContext _debug = new("Debug", "AnyCPU");
    private static readonly BuildContext _release = new("Release", "AnyCPU");

    private static TemporaryProject Create(TemporaryDotnetWorkspace workspace, string name = "App",
        string body = "", string? source = null) =>
        TemporaryProject.Create(workspace.RootPath, name, XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              {body}
            </Project>
            """), new Dictionary<string, string> { ["Code.cs"] = source ?? $"public class {name} {{}}" });

    private static DependencyAnalysisResult Result(ProjectMapping mapping, ContextVerifier verifier)
    {
        ContextOutcome outcome = verifier.Evidence is { } evidence
            ? ContextOutcome.Satisfied(mapping, evidence) : new(mapping, ContextStatus.Satisfied);
        ProjectAnalysisResult project = new(mapping.ProjectPath, true, AnalysisCompletion.Complete, null, [])
        {
            Outcomes = [outcome]
        };
        return new(new(mapping.ProjectPath, TargetType.Project), null, AnalysisCompletion.Complete, [project], [])
        {
            Requests = [mapping.Requested]
        };
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("unprepared")]
    [InlineData("missing")]
    [InlineData("skipped")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("other")]
    [InlineData("artifact")]
    [InlineData("valid")]
    public async Task CompletionRequiresSuccessfulParticipationAndStableInputs(string scenario)
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace);
        await workspace.RestoreSuccessfullyAsync(app);
        MSBuildInitializer.EnsureInitialized();
        var mapping = ProjectMapping.Standalone(app.ProjectPath, _debug);
        var verifier = new ContextVerifier(mapping, null);
        var root = verifier.Prepare(() => { }, ct);
        verifier.ReadRoot(root, app.AssetsFilePath, ct);
        void Complete() => verifier.Complete(root, mapping, ct);
        if (scenario == "restore")
        {
            Assert.Contains("Verified", Assert.Throws<InvalidDataException>(Complete).Message);
        }
        else if (scenario == "unprepared")
        {
            Assert.Contains("Compiling", Assert.Throws<InvalidDataException>(() => verifier.VerifyReferences([])).Message);
        }
        else
        {
            await verifier.PrepareCompilationsAsync(root, ct);
            if (scenario == "missing")
            {
                Assert.Contains("Compilation evidence unavailable",
                    Assert.Throws<NotSupportedException>(() => verifier.VerifyReferences([])).Message);
            }
            else
            {
                await AssemblyUsageAnalyzer.AnalyzeAsync(root, verifier, ct);
                var reference = await ResolvedAssemblyReferenceReader.ReadAsync(app.ProjectPath,
                    Assert.Single(root.TargetFrameworks), ct);
                if (scenario == "failed")
                {
                    Assert.Contains("Reference resolution context differs", Assert.Throws<NotSupportedException>(() =>
                        verifier.VerifyReferences([reference with { Configuration = "Release" }])).Message);
                    Assert.Throws<InvalidDataException>(() => verifier.VerifyReferences([reference]));
                }
                else if (scenario != "skipped")
                {
                    verifier.VerifyReferences([reference]);
                }
            }
        }

        switch (scenario)
        {
            case "cancelled":
                using (var cancellation = new CancellationTokenSource())
                {
                    cancellation.Cancel();
                    Assert.Throws<OperationCanceledException>(() => verifier.Complete(root, mapping, cancellation.Token));
                }
                break;
            case "other":
                var other = ProjectMapping.Standalone(app.ProjectPath, _release);
                Assert.Contains("project mapping", Assert.Throws<InvalidDataException>(() =>
                    verifier.Complete(root, other, ct)).Message);
                break;
            case "artifact":
                string file = Path.Combine(app.DirectoryPath, "obj", "App.csproj.nuget.g.targets");
                var original = await File.ReadAllBytesAsync(file, ct);
                await File.AppendAllTextAsync(file, "<!-- replaced -->", ct);
                Assert.Contains("changed during analysis", Assert.Throws<InvalidDataException>(Complete).Message);
                await File.WriteAllBytesAsync(file, original, ct);
                break;
            case "valid":
                Complete();
                var evidence = Assert.IsType<StructuralEvidence>(verifier.Evidence);
                var separateScope = ProjectMapping.Standalone(app.ProjectPath, _debug);
                Assert.Throws<InvalidDataException>(() => ContextOutcome.Satisfied(separateScope, evidence));
                foreach (var (path, hash) in evidence.Artifacts)
                {
                    Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, ct))), hash);
                }
                Assert.Equal(RemovalCoverage.Complete, Result(mapping, verifier).StructuralCoverage);
                Assert.Equal(RemovalCoverage.Incomplete, Result(mapping, verifier).Coverage);
                return;
        }

        Assert.Contains("Verified", Assert.Throws<InvalidDataException>(Complete).Message);
        Assert.Null(verifier.Evidence);
        Assert.Equal(RemovalCoverage.Incomplete, Result(mapping, verifier).StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, Result(mapping, verifier).Coverage);
    }

    [Fact]
    public async Task RestoreIdentityCannotBeRewrittenOrTransferred()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace);
        await workspace.RestoreSuccessfullyAsync(app);
        MSBuildInitializer.EnsureInitialized();
        var mapping = ProjectMapping.Standalone(app.ProjectPath, _debug);
        var verifier = new ContextVerifier(mapping, null);
        var root = verifier.Prepare(() => { }, ct);
        verifier.ReadRoot(root, app.AssetsFilePath, ct);
        var frameworks = Assert.IsAssignableFrom<IList<EvaluatedTargetFramework>>(root.TargetFrameworks);
        var original = Assert.Single(frameworks);
        Assert.Equal("net10.0", original.TargetFramework);
        Assert.Null(original.RuntimeIdentifier);
        foreach (var changed in new[]
        {
            original with { TargetFramework = "net8.0", RuntimeIdentifier = "linux-arm64" },
            original with { RuntimeIdentifier = "linux-arm64" },
            original with { Configuration = "Release" },
            original with { Platform = "x64" },
            original with { AssetsFilePath = "unrelated.json" }
        })
        {
            Assert.Throws<NotSupportedException>(() => frameworks[0] = changed);
        }

        var imports = Assert.IsAssignableFrom<IList<string>>(original.ImportedFiles);
        var targets = Assert.Single(imports, path => path.EndsWith(".nuget.g.targets", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => imports.Remove(targets));
        Assert.Same(original, Assert.Single(root.TargetFrameworks));
        var replacement = root with { TargetFrameworks = [original with { RuntimeIdentifier = "linux-arm64" }] };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => verifier.PrepareCompilationsAsync(replacement, ct));
        Assert.Contains("verification scope", error.Message);
        Assert.Throws<InvalidDataException>(() => verifier.Complete(root, mapping, ct));
        Assert.Equal(RemovalCoverage.Incomplete, Result(mapping, verifier).StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, Result(mapping, verifier).Coverage);
    }

    [Fact]
    public async Task ExclusionsRequireDiscoveryAndAnotherParticipantInEachSelection()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace);
        var other = Create(workspace, "Other");
        await workspace.RestoreSuccessfullyAsync(app);
        var solution = Path.Combine(workspace.RootPath, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Project Path="App/App.csproj"><Build Solution="Release|*" Project="false"/></Project>
              <Project Path="Other/Other.csproj"><Build Project="false"/></Project>
            </Solution>
            """, ct);

        var request = new DependencyAnalysisRequest(workspace.RootPath, SolutionPath: solution, Contexts: [_debug]);
        var mixed = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var included = Assert.Single(mixed.Projects, project => project.ProjectPath == app.ProjectPath);
        var excluded = Assert.Single(mixed.Projects, project => project.ProjectPath == other.ProjectPath);
        var genuine = Assert.Single(excluded.Outcomes);
        Assert.Equal(ContextStatus.Excluded, genuine.Status);
        Assert.False(genuine.Mapping.Build);
        Assert.Null(genuine.Evidence);
        Assert.False(File.Exists(other.AssetsFilePath));
        Assert.Equal(RemovalCoverage.Complete, mixed.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, mixed.Coverage);

        var only = await DependencyAnalysisCoordinator.AnalyzeAsync(request with { Contexts = [_release] }, ct: ct);
        Assert.All(only.Projects, project => Assert.Equal(ContextStatus.Excluded, Assert.Single(project.Outcomes).Status));
        Assert.Equal(RemovalCoverage.Incomplete, only.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, only.Coverage);
        var wrongSelection = Assert.Single(only.Projects, project => project.ProjectPath == other.ProjectPath).Outcomes[0];
        var invented = ProjectMapping.Candidate(solution, other.ProjectPath, _debug,
            genuine.Mapping.Selection!, new("NoSuch", "Platform"));
        foreach (var invalid in new[] { wrongSelection, genuine with { Mapping = invented },
                     genuine with { Mapping = included.Outcomes[0].Mapping } })
        {
            var changed = mixed with { Projects = [included, excluded with { Outcomes = [invalid] }] };
            Assert.Equal(RemovalCoverage.Incomplete, changed.StructuralCoverage);
            Assert.Equal(RemovalCoverage.Incomplete, changed.Coverage);
        }
    }

    [Fact]
    public async Task VerboseExplicitReasonsDescribeObservationsWithoutClaimingAuthority()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Leaf");
        var app = Create(workspace, body: """
            <ItemGroup><ProjectReference Include="../Leaf/Leaf.csproj"/></ItemGroup>
            <Import Project="Probe.targets"/>
            """, source: "public class App {\n#if REAL_USE\npublic Leaf Data;\n#endif\n}");
        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, "Probe.targets"), """
            <Project>
              <Target Name="Change" BeforeTargets="CoreCompile">
                <PropertyGroup Condition="'$(SkipCompilerExecution)' != 'true'">
                  <DefineConstants>$(DefineConstants);REAL_USE</DefineConstants>
                </PropertyGroup>
              </Target>
            </Project>
            """, ct);
        await workspace.RestoreSuccessfullyAsync(app);
        string[] command = [typeof(TidyCommand).Assembly.Location, "--project", app.ProjectPath, "--verbose"];
        var observed = await DotnetCommand.RunAsync(workspace.RootPath,
            [.. command, "--context", "Debug|AnyCPU"], workspace.EnvironmentVariables, ct);
        Assert.Equal(0, observed.ExitCode);
        string report = string.Join(' ', observed.StandardOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Analysis complete", report);
        Assert.Contains("PossiblyUnused", report);
        Assert.Contains("No compile-time assembly usage was observed in the analyzed compilation.", report);
        Assert.DoesNotContain("authoritative analysis", report);
        Assert.Contains("Structural coverage: Complete", report);
        Assert.Contains("Independent compiler authority is unavailable", report);
        Assert.Contains("Removal coverage: Incomplete", report);
        Assert.Contains("Removal is not authorized", report);
        Assert.DoesNotContain("SafeToRemove", report);

        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, "Code.cs"), "public class App { public Leaf Data; }", ct);
        var used = await DotnetCommand.RunAsync(workspace.RootPath,
            [.. command, "--context", "Debug|AnyCPU"], workspace.EnvironmentVariables, ct);
        Assert.Equal(0, used.ExitCode);
        Assert.Contains("CompileTimeAssemblyUsed", used.StandardOutput);
        Assert.Contains("Structural coverage: Complete", used.StandardOutput);
        Assert.Contains("Independent compiler authority is unavailable", used.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", used.StandardOutput);
        var ordinary = await DotnetCommand.RunAsync(workspace.RootPath, command, workspace.EnvironmentVariables, ct);
        Assert.Equal(0, ordinary.ExitCode);
        Assert.Contains("CompileTimeAssemblyUsed", ordinary.StandardOutput);
        Assert.DoesNotContain("Structural coverage:", ordinary.StandardOutput);
        Assert.DoesNotContain("Independent compiler authority", ordinary.StandardOutput);
    }

    [Fact]
    public async Task GeneratedSourceReplacementCanSupplyAnObservationButCannotAuthorizeRemoval()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Leaf");
        var app = Create(workspace, body: """
            <ItemGroup><ProjectReference Include="../Leaf/Leaf.csproj"/></ItemGroup>
            <Target Name="Replace" BeforeTargets="CoreCompile" Condition="'$(SkipCompilerExecution)'=='true'">
              <WriteLinesToFile File="$(GeneratedAssemblyInfoFile)" Overwrite="true"
                Lines="public class Added { public Leaf Injected%3B }"/>
            </Target>
            """);
        await workspace.RestoreSuccessfullyAsync(app);
        var result = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", app.ProjectPath, "--check",
                "--context", "Debug|AnyCPU", "--verbose"], workspace.EnvironmentVariables, ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CompileTimeAssemblyUsed", result.StandardOutput);
        Assert.Contains("Structural coverage: Complete", result.StandardOutput);
        Assert.Contains("Independent compiler authority is unavailable", result.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", result.StandardOutput);
        Assert.Contains("Removal is not authorized", result.StandardOutput);
        Assert.DoesNotContain("SafeToRemove", result.StandardOutput);
    }

    [Theory]
    [InlineData(true, "Missing", ".nuget.g.targets")]
    [InlineData(false, "Failed", "generated NuGet import")]
    public async Task UnavailableOrInvalidRestoreInputsFailExplicitAnalysis(bool missing, string status, string reason)
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace);
        await workspace.RestoreSuccessfullyAsync(app);
        string file = Path.Combine(app.DirectoryPath, "obj", "App.csproj.nuget.g.targets");
        if (missing)
        {
            File.Delete(file);
        }
        else
        {
            await File.WriteAllTextAsync(file, "<Project><PropertyGroup><Extra>true</Extra></PropertyGroup></Project>", ct);
        }

        var result = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", app.ProjectPath, "--context", "Debug|AnyCPU"],
            workspace.EnvironmentVariables, ct);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains($"Debug|AnyCPU: {status}", result.StandardOutput);
        Assert.Contains(reason, result.StandardOutput);
        Assert.Contains("Structural coverage: Incomplete", result.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", result.StandardOutput);
    }
}
