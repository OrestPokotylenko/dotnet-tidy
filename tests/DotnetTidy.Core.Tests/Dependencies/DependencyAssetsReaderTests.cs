using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Tests.Classification;
using DotnetTidy.Core.Tests.Evaluation;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Tests.Dependencies;

[Collection(MSBuildEvaluationCollectionDefinition.Name)]
public sealed class DependencyAssetsReaderTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("tools/Example.tlb")]
    [InlineData("tools/.signature.p7s")]
    [InlineData("custom.p7s")]
    [InlineData(".SIGNATURE.p7s")]
    [InlineData("ref/net10.0/example.dll")]
    public void Read_SignedInventoryPreservesExactPackagePaths(string? extra)
    {
        const string Compile = "ref/net10.0/Example.dll";
        string[] files = extra is null ? [Compile, ".signature.p7s"] : [Compile, ".signature.p7s", extra, extra];
        foreach (string[] order in new[] { files, files.Reverse().ToArray() })
        {
            var library = new LockFileLibrary { Files = [.. order] };
            var target = new LockFileTargetLibrary { Type = "package", CompileTimeAssemblies = [new LockFileItem(Compile)] };
            var assets = DependencyAssetsReader.Read(target, library);
            library.Files.Clear();
            Assert.Equal(order, assets.RestoredPackageFiles);

            var node = ClassificationTestData.CreateNode("Example", true) with { Assets = assets };
            List<DependencyClassificationReason> reasons = [];
            DependencyClassificationReasonFactory.AddRestoreEvidence(node, reasons);
            if (extra is null)
            {
                Assert.Empty(reasons);
            }
            else
            {
                var reason = Assert.Single(reasons);
                Assert.Equal(DependencyClassificationReasonCode.AdditionalPackageFiles, reason.Code);
                Assert.Equal(extra, Assert.Single(reason.Evidence).Value);
            }
        }
    }

    [Fact]
    public void Read_WithAllAssetKinds_ClassifiesAssetsAndSkipsPlaceholders()
    {
        var target = new LockFileTargetLibrary
        {
            CompileTimeAssemblies =
            [
                new LockFileItem("ref/net10.0/Example.dll"),
                new LockFileItem("ref/net10.0/_._")
            ],
            RuntimeAssemblies =
            [
                new LockFileItem("lib/net10.0/Example.dll")
            ],
            NativeLibraries =
            [
                new LockFileItem("runtimes/win-x64/native/example.dll")
            ],
            Build =
            [
                new LockFileItem("build/Example.props"),
                new LockFileItem("buildTransitive/Example.targets"),
                new LockFileItem("build/_._")
            ],
            BuildMultiTargeting =
            [
                new LockFileItem("buildMultiTargeting/Example.targets")
            ],
            ContentFiles =
            [
                new LockFileContentFile("contentFiles/any/any/settings.json")
            ],
            RuntimeTargets =
            [
                new LockFileRuntimeTarget(
                    "runtimes/win-x64/lib/net10.0/Example.dll",
                    "win-x64",
                    "runtime"),
                new LockFileRuntimeTarget("runtimes/linux-x64/native/libexample.so", "linux-x64", "native"),
                new LockFileRuntimeTarget("runtimes/linux-x64/native/_._", "linux-x64", "native")
            ],
            ResourceAssemblies =
            [
                new LockFileItem("lib/net10.0/fr/Example.resources.dll")
            ],
            ToolsAssemblies =
            [
                new LockFileItem("tools/net10.0/Example.Tool.dll")
            ]
        };

        var library = new LockFileLibrary
        {
            Files =
            [
                "analyzers/dotnet/cs/Example.Analyzer.dll",
                "ANALYZERS/dotnet/cs/Upper.Analyzer.DLL",
                "analyzers/readme.txt",
                "lib/net10.0/Not.Analyzer.dll"
            ]
        };

        DependencyAssets assets =
            DependencyAssetsReader.Read(target, library);

        Assert.Equal(["ref/net10.0/Example.dll"], assets.Compile);
        Assert.Equal(["lib/net10.0/Example.dll"], assets.Runtime);
        Assert.Empty(assets.SyntheticRuntimeAssets ?? []);
        Assert.Equal(
            ["runtimes/win-x64/native/example.dll"],
            assets.Native);
        Assert.Equal(["build/Example.props"], assets.Build);
        Assert.Equal(
            ["buildTransitive/Example.targets"],
            assets.BuildTransitive);
        Assert.Equal(
            ["buildMultiTargeting/Example.targets"],
            assets.BuildMultiTargeting);
        Assert.Equal(
            [
                "analyzers/dotnet/cs/Example.Analyzer.dll",
                "ANALYZERS/dotnet/cs/Upper.Analyzer.DLL"
            ],
            assets.Analyzers);
        Assert.Single(assets.ContentFiles);
        Assert.Equal([
            new RuntimeTargetAsset("runtimes/win-x64/lib/net10.0/Example.dll", "win-x64", "runtime"),
            new RuntimeTargetAsset("runtimes/linux-x64/native/libexample.so", "linux-x64", "native")
        ], assets.RuntimeTargets);
        Assert.Single(assets.Resources);
        Assert.Single(assets.Tools);
        Assert.True(assets.HasLibraryInventory);
    }

    [Fact]
    public void Read_WithoutLibraryInventory_ReturnsNoAnalyzers()
    {
        DependencyAssets assets = DependencyAssetsReader.Read(
            new LockFileTargetLibrary(),
            library: null);

        Assert.Empty(assets.Analyzers);
        Assert.False(assets.HasLibraryInventory);
    }

    [Fact]
    public void Read_ProjectReference_IdentifiesSyntheticRuntimeAssetsWithoutRemovingThem()
    {
        var target = new LockFileTargetLibrary
        {
            Type = "project",
            RuntimeAssemblies =
            [
                new LockFileItem("bin/placeholder/Referenced.dll"),
                new LockFileItem("lib/net10.0/Physical.dll"),
                new LockFileItem("BIN\\PLACEHOLDER\\Other.dll")
            ]
        };

        DependencyAssets assets = DependencyAssetsReader.Read(target, library: null);

        Assert.Equal(
            [
                "bin/placeholder/Referenced.dll",
                "lib/net10.0/Physical.dll",
                "BIN\\PLACEHOLDER\\Other.dll"
            ],
            assets.Runtime);
        Assert.Equal(
            [
                "bin/placeholder/Referenced.dll",
                "BIN\\PLACEHOLDER\\Other.dll"
            ],
            assets.SyntheticRuntimeAssets);
    }

    [Fact]
    public void Read_PackageWithPlaceholderPath_DoesNotClassifyItAsSynthetic()
    {
        var target = new LockFileTargetLibrary
        {
            Type = "package",
            RuntimeAssemblies =
            [new LockFileItem("bin/placeholder/Package.dll")]
        };

        DependencyAssets assets = DependencyAssetsReader.Read(target, library: null);

        Assert.Equal(["bin/placeholder/Package.dll"], assets.Runtime);
        Assert.Empty(assets.SyntheticRuntimeAssets ?? []);
    }
}
