using System.IO.Compression;
using System.Xml.Linq;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using NuGet.ProjectModel;

namespace DotnetTidy.IntegrationTests.Classification;

internal static class ClassificationTestProjects
{
    internal const string PackageVersion = "1.0.0";

    internal static void PackTool(
        TemporaryDotnetWorkspace workspace,
        string id,
        string? asset = null,
        string? child = null,
        IReadOnlyDictionary<string, byte[]>? files = null,
        string version = PackageVersion)
    {
        using ZipArchive package = ZipFile.Open(
            Path.Combine(workspace.FeedPath, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
        string dependencies = child is null ? "" :
            $"<dependencies><dependency id=\"{child}\" version=\"{PackageVersion}\" /></dependencies>";
        using (StreamWriter writer = new(package.CreateEntry($"{id}.nuspec").Open()))
        {
            writer.Write($"""
                <package><metadata>
                  <id>{id}</id><version>{version}</version><authors>Fixture</authors>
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

    internal static async Task<ProjectDependencyClassificationAnalysis> AnalyzeAsync(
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

    internal static async Task<(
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

    internal static async Task CreatePackageAsync(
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

    internal static async Task CreateParentPackageAsync(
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

    internal static XDocument CreatePackageProject(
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

    internal static TemporaryProject CreateConsumer(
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
}
