using System.Xml.Linq;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;

namespace DotnetTidy.IntegrationTests.Analysis.Roslyn;

internal static class RoslynProjectData
{
    internal const string UsedPackageId = "DotnetTidy.Test.Used";
    internal const string UnusedPackageId = "DotnetTidy.Test.Unused";
    internal const string PackageVersion = "1.0.0";

    internal static async Task CreatePackageAsync(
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

    internal static XDocument CreateProject(
        string targetFramework,
        IReadOnlyList<(string Id, string Version)>? packageReferences = null,
        IReadOnlyList<TemporaryProject>? projectReferences = null)
    {
        XDocument document = TemporaryProject.CreateProjectDocument(targetFramework);
        XElement root = document.Root!;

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

        return document;
    }

    internal static async Task<FrameworkUsageAnalysis>
        AnalyzeSingleFrameworkAsync(
            string projectPath,
            CancellationToken ct)
    {
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(projectPath);
        ProjectUsageAnalysis analysis = await AssemblyUsageAnalyzer.AnalyzeAsync(
            evaluated,
            ct);

        return Assert.Single(analysis.Frameworks);
    }

    internal static EvaluatedTargetFramework CreateEvaluatedFramework(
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
}
