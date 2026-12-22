using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Tests.Analysis;

internal static class UsageTestData
{
    internal static DependencyNode CreatePackage(
        string id,
        string packagePath,
        IReadOnlyList<string> compile,
        bool isDirect = true)
    {
        return CreatePackageWithAssets(
            id,
            packagePath,
            compile,
            isDirect: isDirect);
    }

    internal static DependencyNode CreatePackageWithAssets(
        string id,
        string packagePath,
        IReadOnlyList<string> compile,
        IReadOnlyList<string>? build = null,
        IReadOnlyList<string>? analyzers = null,
        bool isDirect = true)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            isDirect,
            packagePath,
            ProjectPath: null,
            new DependencyAssets(
                compile,
                Runtime: [],
                Native: [],
                Build: build ?? [],
                BuildTransitive: [],
                BuildMultiTargeting: [],
                Analyzers: analyzers ?? [],
                ContentFiles: [],
                RuntimeTargets: [],
                Resources: [],
                Tools: [],
                HasLibraryInventory: true));
    }

    internal static DependencyNode CreateRuntimePackage(
        string id,
        IReadOnlyList<string> native)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            IsDirectDependency: true,
            PackagePath: id.ToLowerInvariant() + "/1.0.0",
            ProjectPath: null,
            new DependencyAssets(
                Compile: [],
                Runtime: native.Any(asset => asset.Contains("/native/", StringComparison.OrdinalIgnoreCase)) ? [] : native,
                Native: native.Any(asset => asset.Contains("/native/", StringComparison.OrdinalIgnoreCase)) ? native : [],
                Build: [],
                BuildTransitive: [],
                BuildMultiTargeting: [],
                Analyzers: [],
                ContentFiles: [],
                RuntimeTargets: [],
                Resources: [],
                Tools: [],
                HasLibraryInventory: true));
    }

    internal static AssemblyUsage CreateAssembly(
        string name,
        string path,
        bool isUsed)
    {
        return new AssemblyUsage(
            $"{name}, Version=1.0.0.0",
            name,
            "1.0.0.0",
            path,
            ReferencedProjectPath: null,
            isUsed);
    }

    internal static EvaluatedTargetFramework CreateEvaluation(
        IReadOnlyList<ProjectReference>? projectReferences = null)
    {
        return new EvaluatedTargetFramework(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences: [],
            projectReferences ?? [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }

    internal static FrameworkUsageAnalysis CreateUsage(
        IReadOnlyList<AssemblyUsage> assemblies,
        AnalysisStatus status = AnalysisStatus.Success)
    {
        return new FrameworkUsageAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            status,
            assemblies,
            Diagnostics: []);
    }

    internal static ReferenceResolutionAnalysis CreateReferences()
    {
        return new ReferenceResolutionAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AnalysisStatus.Success,
            References: [],
            Diagnostics: []);
    }

    internal static DependencyUsage Get(
        FrameworkDependencyUsageAnalysis result,
        string id)
    {
        return Assert.Single(result.Dependencies, dependency => dependency.Id == id);
    }
}
