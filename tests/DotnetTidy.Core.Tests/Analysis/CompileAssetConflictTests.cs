using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Analysis.UsageTestData;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class CompileAssetConflictTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("CopyLocal")]
    [InlineData("unsupported")]
    [InlineData("wrongPackage")]
    [InlineData("wrongVersion")]
    [InlineData("wrongPath")]
    [InlineData("contradiction")]
    [InlineData("missingFile")]
    [InlineData("differentRid")]
    [InlineData("differentFramework")]
    public void Aggregate_RequiresInstalledAssetAndExactRejection(string scenario)
    {
        DependencyUsage result = Analyze(scenario);
        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.DoesNotContain("MSBuild rejected", diagnostic.Message);
        Assert.Contains(scenario == "missingFile" ? "not found" : "without a matching", diagnostic.Message);
    }

    [Theory]
    [InlineData("noSelectionUsed")]
    [InlineData("noSelectionUnused")]
    [InlineData("selectedRejectedPath")]
    [InlineData("relativeInclude")]
    [InlineData("absoluteInclude")]
    [InlineData("hintPath")]
    [InlineData("incompleteCompetitor")]
    [InlineData("roslynMismatch")]
    [InlineData("otherInput")]
    [InlineData("otherConflict")]
    [InlineData("otherSelection")]
    [InlineData("noInputs")]
    [InlineData("noFramework")]
    [InlineData("malformedVersion")]
    [InlineData("explicitReference")]
    [InlineData("mismatchedIdentity")]
    [InlineData("packageWinner")]
    public void Aggregate_ExplainsRejectionWithoutClaimingSubstitution(string scenario)
    {
        DependencyUsage result = Analyze(scenario);
        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.Contains("MSBuild rejected", diagnostic.Message);
    }

    [Fact]
    public void Aggregate_PreservesAmbiguousIdentityFallback()
    {
        var result = Analyze("ambiguousWithoutRejection");
        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        Assert.Equal("DTU2005", Assert.Single(result.Diagnostics).Id);
    }

    [Fact]
    public void Aggregate_RejectionDoesNotBlockAnotherRelocatedAssembly()
    {
        var result = Analyze("relocated");
        Assert.Equal(DependencyUsageStatus.Used, result.Status);
        var mapping = Assert.Single(result.Assemblies);
        var candidate = Assert.Single(mapping.Candidates);
        Assert.Equal("Fixture", candidate.DependencyId);
        Assert.NotEqual(mapping.Assembly.Path, candidate.AssetPath);
    }

    [Fact]
    public void Aggregate_PreservesMixedEvidenceAndPositiveUsage()
    {
        var mixed = Analyze("mixed");
        Assert.Equal(DependencyUsageStatus.Unknown, mixed.Status);
        Assert.Contains(mixed.Diagnostics, item => item.Id == "DTU2018");
        var incomplete = Assert.Single(mixed.Diagnostics, item => item.Id == "DTU2006");
        Assert.Contains("Missing.dll", incomplete.Message);
        Assert.Contains("Other.dll", incomplete.Message);
        Assert.Equal(DependencyUsageStatus.Used, Analyze("used").Status);
    }

    private static DependencyUsage Analyze(string scenario)
    {
        using PackageTestDirectory packages = new();
        var assembly = typeof(CompileAssetConflictTests).Assembly;
        string file = Path.GetFileName(assembly.Location);
        string path = packages.CreateAsset("fixture", file);
        File.Copy(assembly.Location, path, overwrite: true);
        if (scenario == "missingFile")
        {
            File.Delete(path);
        }

        string other = Path.Combine("other", file);
        List<string> assets = ["ref/net10.0/" + file];
        List<AssemblyUsage> assemblies = [new(assembly.FullName!, assembly.GetName().Name!,
            assembly.GetName().Version!.ToString(), scenario is "roslynMismatch" or "ambiguousWithoutRejection" ? other : assembly.Location,
            null, scenario != "noSelectionUnused")];
        if (scenario == "selectedRejectedPath")
        {
            assemblies[0] = assemblies[0] with { Path = path };
        }

        if (scenario == "mismatchedIdentity")
        {
            File.Copy(typeof(object).Assembly.Location, path, overwrite: true);
        }

        if (scenario is "mixed" or "used")
        {
            assets.Add("ref/net10.0/Other.dll");
            assets.Add("ref/net10.0/Missing.dll");
            string additional = packages.CreateAsset("fixture", "Other.dll");
            if (scenario == "used")
            {
                assemblies.Add(CreateAssembly("Other", additional, true));
            }
        }

        if (scenario == "relocated")
        {
            var additional = typeof(DependencyUsage).Assembly;
            string name = Path.GetFileName(additional.Location);
            assets.Add("ref/net10.0/" + name);
            File.Copy(additional.Location, packages.CreateAsset("fixture", name), overwrite: true);
            assemblies.Add(new AssemblyUsage(additional.FullName!, additional.GetName().Name!,
                additional.GetName().Version!.ToString(), additional.Location, null, true));
        }

        var fixture = CreatePackage("Fixture", "fixture/1.0.0", assets);
        var graph = packages.CreateGraph([fixture]);
        string selectedPath = assembly.Location;
        if (scenario == "packageWinner")
        {
            selectedPath = packages.CreateAsset("winner", file);
            File.Copy(assembly.Location, selectedPath, overwrite: true);
            assemblies[0] = assemblies[0] with { Path = selectedPath };
            graph = packages.CreateGraph([fixture, CreatePackage("Winner", "winner/1.0.0", assets)]);
        }
        var rejection = new ReferenceConflict(path, "Fixture", "1.0.0", "Reference");
        var framework = new ResolvedAssemblyReference(selectedPath,
            ResolvedAssemblyReferenceKind.Framework, null, null, "Example.Framework");
        var references = CreateReferences() with
        {
            Conflicts = scenario switch
            {
                "missing" or "ambiguousWithoutRejection" => null,
                "incompleteCompetitor" => [rejection, new ReferenceConflict(other, null, null, "")],
                "CopyLocal" or "unsupported" => [rejection with { ItemType = scenario }],
                "wrongPackage" => [rejection with { PackageId = "Other" }],
                "wrongVersion" => [rejection with { PackageVersion = "1.1.0" }],
                "wrongPath" => [rejection with { Path = other }],
                "contradiction" => [rejection, rejection with { PackageId = "Other" }],
                "otherConflict" => [rejection, rejection with { Path = other }],
                _ => [rejection, rejection with { ItemType = "CopyLocal" }]
            },
            CompileInputs = scenario switch
            {
                "otherInput" => [path, other],
                "noInputs" => null,
                _ => [path]
            },
            References = scenario switch
            {
                "noSelectionUsed" or "noSelectionUnused" or "selectedRejectedPath" => [],
                "otherSelection" => [framework, framework with { Path = other }],
                "malformedVersion" => [framework with { FrameworkReferenceVersion = "bad-version" }],
                "noFramework" => [framework with { FrameworkReferenceName = null }],
                "packageWinner" => [framework with { Kind = ResolvedAssemblyReferenceKind.Unknown }],
                _ => [framework]
            }
        };
        var evaluation = CreateEvaluation();
        AssemblyReference? declared = scenario switch
        {
            "explicitReference" => new(assembly.FullName!, null, "Fixture.csproj"),
            "relativeInclude" => new(other, null, "Fixture.csproj"),
            "absoluteInclude" => new(Path.Combine(packages.PackageFolder, other), null, "Fixture.csproj"),
            "hintPath" => new("Alias", other, "Fixture.csproj"),
            _ => null
        };
        if (declared is not null)
        {
            evaluation = evaluation with { AssemblyReferences = [declared] };
        }

        var usage = CreateUsage(assemblies);
        var ct = TestContext.Current.CancellationToken;
        references = scenario switch
        {
            "differentRid" => references with { RuntimeIdentifier = "linux-x64" },
            "differentFramework" => references with { TargetFramework = "net9.0" },
            _ => references
        };
        ReferenceResolutionAnalysis[] contexts = scenario is "differentRid" or "differentFramework"
            ? [references, CreateReferences() with { References = [framework] }]
            : [references];
        var result = DependencyUsageAnalyzer.Analyze(new EvaluatedProject("Fixture.csproj", [evaluation]),
            [graph], new ProjectUsageAnalysis("Fixture.csproj", [usage]), contexts, ct);
        var frameworkUsage = Assert.Single(result.Frameworks);
        if (scenario == "selectedRejectedPath")
        {
            Assert.Equal("Fixture", Assert.Single(Assert.Single(frameworkUsage.AssemblyMappings).Candidates).DependencyId);
        }

        if (scenario == "packageWinner")
        {
            Assert.Equal(DependencyUsageStatus.Used, Get(frameworkUsage, "Winner").Status);
        }

        return Get(frameworkUsage, "Fixture");
    }
}
