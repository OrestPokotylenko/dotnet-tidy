using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Commands;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class TidyCommandEndToEndTests
{
    [Fact]
    public async Task CommandLine_WithAllProjectsUnrestored_ReportsRestoreAndSucceedsAfterRestore()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject first = TemporaryProject.CreateWithSource(workspace, "FirstUnrestored", "namespace FirstUnrestored; internal sealed class Value { }");
        TemporaryProject second = TemporaryProject.CreateWithSource(workspace, "SecondUnrestored", "namespace SecondUnrestored; internal sealed class Value { }");
        string solutionPath = Path.Combine(workspace.RootPath, "Unrestored.slnx");
        TemporarySolution.Write(solutionPath, first.ProjectPath, second.ProjectPath);

        DotnetCommandResult missing = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        Assert.Equal(3, missing.ExitCode);
        Assert.Contains("missing for all 2 projects", missing.StandardOutput);
        Assert.Contains("0/2 projects complete", missing.StandardOutput);
        Assert.DoesNotContain("DTA5004", missing.StandardOutput);
        Assert.DoesNotContain("\u001b[", missing.StandardOutput);
        Assert.Contains("DTA5004", verbose.StandardOutput);
        Assert.Equal(3, verbose.ExitCode);

        await workspace.RestoreSuccessfullyAsync(solutionPath);
        DotnetCommandResult restored = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        Assert.Equal(0, restored.ExitCode);
        Assert.Contains("Analysis complete", restored.StandardOutput);
    }

    [Fact]
    public async Task CommandLine_WithUnusedProjectReference_DisplaysPathsRelativeToInvocationDirectory()
    {
        using TemporaryDotnetWorkspace workspace = new();
        string source = Path.Combine(workspace.RootPath, "src");
        TemporaryProject domain = TemporaryProject.Create(source, "MyDomain", TemporaryProject.CreateProjectDocument());
        XDocument document = TemporaryProject.CreateProjectDocument();
        document.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "ProjectReference",
                new XAttribute("Include", "../MyDomain/MyDomain.csproj"))));
        TemporaryProject app = TemporaryProject.Create(source, "MyApp", document);
        const string SolutionName = "Example.slnx";
        TemporarySolution.Write(Path.Combine(source, SolutionName), app.ProjectPath, domain.ProjectPath);

        // Resolve the solution from each process's working directory even when the temp path is a symlink.
        DotnetCommandResult restore = await DotnetCommand.RunAsync(
            source,
            ["restore", SolutionName, "--configfile", workspace.NuGetConfigPath, "--packages", workspace.PackageCachePath],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        restore.EnsureSuccess();

        DotnetCommandResult concise = await DotnetCommand.RunAsync(
            source,
            [typeof(TidyCommand).Assembly.Location, "--solution", SolutionName, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", Path.Combine("src", SolutionName), "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        concise.EnsureSuccess();
        verbose.EnsureSuccess();
        string reference = Path.Combine("MyDomain", "MyDomain.csproj");
        Assert.Contains($"Possibly unused {reference}", concise.StandardOutput);
        Assert.Contains($"Possibly unused {Path.Combine("src", reference)}", verbose.StandardOutput);
        string declaration = Path.Combine("src", "MyApp", "MyApp.csproj");
        Assert.Contains($"Declared at: {declaration}:8", verbose.StandardOutput);
        Assert.Contains("MyDomain", verbose.StandardOutput.Split("Details")[0]);
        Assert.DoesNotContain("  MyDomain" + Environment.NewLine, verbose.StandardOutput.Split("Details")[1]);
    }

    [Fact]
    public async Task CommandLine_VerboseGroupsRestoredAnalyzerAndPackageResourcesDeterministically()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Integration.Localized";
        TemporaryProject package = TemporaryProject.CreatePackageProject(workspace.RootPath, PackageId, "1.2.3");
        XDocument document = XDocument.Load(package.ProjectPath);
        // Use the locally built assembly for both analyzer inventory and package resource paths.
        document.Root!.Add(new XElement("ItemGroup",
            new XElement("None",
                new XAttribute("Include", "bin/Release/net10.0/PackageSource.dll"),
                new XAttribute("Pack", "true"),
                new XAttribute("PackagePath", "analyzers/dotnet/cs/PackageSource.dll;" +
                    "analyzers/dotnet/cs/fr/PackageSource.resources.dll;" +
                    "analyzers/dotnet/cs/de/PackageSource.resources.dll;" +
                    "lib/net10.0/fr/PackageSource.resources.dll;" +
                    "lib/net10.0/de/PackageSource.resources.dll"))));
        document.Save(package.ProjectPath);
        await workspace.CreatePackageAsync(package, TestContext.Current.CancellationToken);
        TemporaryProject consumer = TemporaryProject.CreateConsumerProject(workspace.RootPath, PackageId, "1.2.3");
        await workspace.RestoreSuccessfullyAsync(consumer);

        async Task<string> RunAsync()
        {
            DotnetCommandResult result = await DotnetCommand.RunAsync(
                workspace.RootPath,
                [typeof(TidyCommand).Assembly.Location, "--project", consumer.ProjectPath, "--verbose"],
                workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
            result.EnsureSuccess();
            return result.StandardOutput;
        }

        string output = await RunAsync();
        Assert.Equal(output, await RunAsync());
        Assert.DoesNotContain('\u001b', output);
        Assert.Contains($"{PackageId} 1.2.3", output);
        Assert.Contains("Asset evidence (3)", output);
        Assert.Contains("analyzers/dotnet/cs/PackageSource.dll", output);
        Assert.Contains("Localized resources (2): analyzers/dotnet/cs/{de, fr}/PackageSource.resources.dll", output);
        Assert.Contains("ResourceAssetsPresent (Blocking)", output);
        Assert.Contains("Asset evidence (2)", output);
        Assert.Contains("Localized resources (2): lib/net10.0/{de, fr}/PackageSource.resources.dll", output);
    }

    [Fact]
    public async Task CommandLine_WithCheck_AnalyzesRestoredProjectEndToEnd()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = TemporaryProject.CreateWithSource(
            workspace,
            "CommandLine",
            "namespace CommandLine; internal sealed class Value { }");
        await workspace.RestoreSuccessfullyAsync(project);

        DotnetCommandResult result = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [
                typeof(TidyCommand).Assembly.Location,
                "--project",
                project.ProjectPath,
                "--check"
            ],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CommandLine.csproj - 1 project", result.StandardOutput);
        Assert.Contains("Analysis complete", result.StandardOutput);
        Assert.Contains("No dependency files modified.", result.StandardOutput);

        Dictionary<string, string> ciEnvironment = workspace.EnvironmentVariables.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        ciEnvironment["GITHUB_ACTIONS"] = "true";
        ciEnvironment["CI"] = "true";
        DotnetCommandResult ciResult = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath, "--check"],
            ciEnvironment,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, ciResult.ExitCode);
        Assert.Contains("CommandLine.csproj - 1 project", ciResult.StandardOutput);
        Assert.DoesNotContain("\u001b[", ciResult.StandardOutput);

        DotnetCommandResult version = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--version"],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, version.ExitCode);
        Assert.StartsWith($"DotnetTidy {version.StandardOutput.Trim()}", result.StandardOutput);
    }

    [Fact]
    public async Task CommandLine_WithPartialSolution_GroupsDiagnosticsAndKeepsSuccessfulResult()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject valid = TemporaryProject.CreateWithSource(
            workspace,
            "ValidCommandLine",
            "namespace ValidCommandLine; internal sealed class Value { }");
        await workspace.RestoreSuccessfullyAsync(valid);

        string firstMissing = Path.Combine(workspace.RootPath, "MissingOne", "MissingOne.csproj");
        string secondMissing = Path.Combine(workspace.RootPath, "MissingTwo", "MissingTwo.csproj");
        string solutionPath = Path.Combine(workspace.RootPath, "Partial.slnx");
        TemporarySolution.Write(solutionPath, valid.ProjectPath, firstMissing, secondMissing);

        DotnetCommandResult report = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, report.ExitCode);
        Assert.Contains("Partial.slnx - 3 projects", report.StandardOutput);
        Assert.Contains("ValidCommandLine  Complete", report.StandardOutput);
        Assert.Contains("MissingOne", report.StandardOutput);
        Assert.Contains("MissingTwo", report.StandardOutput);
        Assert.Contains("Errors", report.StandardOutput);
        Assert.DoesNotContain("Diagnostics", report.StandardOutput);
        Assert.Contains("Affects 2 projects.", report.StandardOutput);
        Assert.Equal(1, report.StandardOutput.Split("DTA5003").Length - 1);
        Assert.DoesNotContain("\u001b[", report.StandardOutput);

        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--verbose"],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, verbose.ExitCode);
        Assert.Contains("Details", verbose.StandardOutput);
        Assert.Contains("MissingOne, MissingTwo", verbose.StandardOutput);
    }
}
