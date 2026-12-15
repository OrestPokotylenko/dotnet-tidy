using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Tests.Evaluation;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Versioning;

namespace DotnetTidy.Core.Tests.Dependencies;

[Collection(MSBuildEvaluationCollectionDefinition.Name)]
public sealed class DependencyGraphBuilderTests
{
    [Fact]
    public void Build_WithValidLockFile_BuildsNodesEdgesAndDirectness()
    {
        string projectPath = CreateProjectPath();
        LockFile lockFile =
            DependencyTestData.CreateGraphLockFile(projectPath);

        DependencyGraph graph =
            Assert.Single(DependencyGraphBuilder.Build(lockFile));

        Assert.Equal(DependencyTestData.Framework, graph.TargetFramework);
        Assert.Equal("win-x64", graph.RuntimeIdentifier);
        Assert.Single(graph.PackageFolders);
        Assert.Equal(3, graph.Nodes.Count);

        DependencyNode direct =
            graph.Nodes[DependencyTestData.DirectPackage];
        Assert.Equal(DependencyType.Package, direct.Type);
        Assert.Equal("1.0.0", direct.Version);
        Assert.True(direct.IsDirectDependency);
        Assert.Equal("direct.package/1.0.0", direct.PackagePath);
        Assert.True(direct.Assets.HasLibraryInventory);
        Assert.Single(direct.Assets.Compile);
        Assert.Single(direct.Assets.Analyzers);

        DependencyNode transitive =
            graph.Nodes[DependencyTestData.TransitivePackage];
        Assert.Equal(DependencyType.Package, transitive.Type);
        Assert.False(transitive.IsDirectDependency);

        DependencyNode project =
            graph.Nodes[DependencyTestData.ProjectDependency];
        Assert.Equal(DependencyType.Project, project.Type);
        Assert.True(project.IsDirectDependency);
        Assert.EndsWith(
            Path.Combine("Referenced", "Referenced.csproj"),
            project.ProjectPath);

        DependencyEdge edge = Assert.Single(graph.Edges);
        Assert.Equal(DependencyTestData.DirectPackage, edge.SourceId);
        Assert.Equal(DependencyTestData.TransitivePackage, edge.TargetId);
        Assert.Equal("[2.0.0, 3.0.0)", edge.RequestedVersionRange);
    }

    [Fact]
    public void Build_WithUnknownDependencyType_PreservesUnknownNode()
    {
        LockFile lockFile = DependencyTestData.CreateGraphLockFile(
            CreateProjectPath());
        LockFileTarget target = Assert.Single(lockFile.Targets);
        target.Libraries.Add(new LockFileTargetLibrary
        {
            Name = "Unknown.Dependency",
            Version = NuGetVersion.Parse("3.0.0"),
            Type = "framework"
        });
        lockFile.Libraries.Add(new LockFileLibrary
        {
            Name = "Unknown.Dependency",
            Version = NuGetVersion.Parse("3.0.0"),
            Type = "framework"
        });

        DependencyGraph graph =
            Assert.Single(DependencyGraphBuilder.Build(lockFile));

        DependencyNode node = graph.Nodes["Unknown.Dependency"];
        Assert.Equal(DependencyType.Unknown, node.Type);
        Assert.False(node.IsDirectDependency);
    }

    [Fact]
    public void Build_WithMissingDependencyTarget_ThrowsInvalidDataException()
    {
        LockFile lockFile = DependencyTestData.CreateGraphLockFile(
            CreateProjectPath());
        LockFileTarget target = Assert.Single(lockFile.Targets);
        LockFileTargetLibrary direct = target.Libraries.Single(
            library => library.Name == DependencyTestData.DirectPackage);
        direct.Dependencies.Add(new PackageDependency(
            "Missing.Package",
            VersionRange.Parse("1.0.0")));
        lockFile.Libraries.Add(new LockFileLibrary
        {
            Name = "Missing.Package",
            Version = NuGetVersion.Parse("1.0.0"),
            Type = "package"
        });

        InvalidDataException exception =
            Assert.Throws<InvalidDataException>(() =>
                DependencyGraphBuilder.Build(lockFile));

        Assert.Contains("missing dependency 'Missing.Package'", exception.Message);
    }

    [Fact]
    public void Build_WithFilteredTransitiveDependency_OmitsUnresolvedEdge()
    {
        LockFile lockFile = DependencyTestData.CreateGraphLockFile(
            CreateProjectPath());
        LockFileTarget target = Assert.Single(lockFile.Targets);
        LockFileTargetLibrary direct = target.Libraries.Single(
            library => library.Name == DependencyTestData.DirectPackage);
        direct.Dependencies.Add(new PackageDependency(
            "Filtered.Package",
            VersionRange.Parse("1.0.0")));

        DependencyGraph graph = Assert.Single(
            DependencyGraphBuilder.Build(lockFile));

        Assert.DoesNotContain(graph.Edges, edge =>
            edge.TargetId == "Filtered.Package");
    }

    [Fact]
    public void Build_WithoutPackageSpec_ThrowsInvalidDataException()
    {
        LockFile lockFile = DependencyTestData.CreateGraphLockFile(
            CreateProjectPath());
        lockFile.PackageSpec = null;

        InvalidDataException exception =
            Assert.Throws<InvalidDataException>(() =>
                DependencyGraphBuilder.Build(lockFile));

        Assert.Equal("Package specification is missing.", exception.Message);
    }

    [Fact]
    public void Build_WithProjectMissingMsBuildPath_ThrowsInvalidDataException()
    {
        LockFile lockFile = DependencyTestData.CreateGraphLockFile(
            CreateProjectPath());
        int projectLibraryIndex = lockFile.Libraries
            .Select((library, index) => (library, index))
            .Single(item =>
                item.library.Name == DependencyTestData.ProjectDependency)
            .index;
        lockFile.Libraries[projectLibraryIndex] = new LockFileLibrary
        {
            Name = DependencyTestData.ProjectDependency,
            Version = NuGetVersion.Parse("1.0.0"),
            Type = "project"
        };

        InvalidDataException exception =
            Assert.Throws<InvalidDataException>(() =>
                DependencyGraphBuilder.Build(lockFile));

        Assert.Equal(
            "Referenced project path is missing.",
            exception.Message);
    }

    private static string CreateProjectPath()
    {
        return Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"),
            "Root.csproj");
    }
}
