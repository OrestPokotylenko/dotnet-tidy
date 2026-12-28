using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Discovery;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class ContextCoverageTests
{
    [Fact]
    public void SolutionAliasesMustBeUnambiguous()
    {
        Assert.Equal("Any CPU", SolutionReader.ResolveName(["Any CPU"], "AnyCPU", true));
        Assert.Null(SolutionReader.ResolveName(["Any CPU", "AnyCPU"], "AnyCPU", true));
        Assert.Null(SolutionReader.ResolveName(["Production"], "Debug", false));
        Assert.Null(SolutionReader.ResolveName(["Any CPU"], "AnyCPU", false));
    }

    [Fact]
    public void UnresolvedMappingsCannotDischargeRequests()
    {
        string file = Path.GetFullPath("A.csproj");
        string solution = Path.GetFullPath("App.slnx");
        BuildContext debug = new("Debug", "AnyCPU");
        var unrelated = ProjectMapping.Candidate(solution, file, new("Bogus", "abc"), debug, debug);
        Assert.Null(unrelated.Effective);
        var candidate = ProjectMapping.Candidate(solution, file, debug, debug, debug);
        Assert.False(candidate.AppliesTo(new(solution, TargetType.Solution), file));
        Assert.False(ProjectMapping.SamePlatform("Custom", "custom"));
        Assert.False(ProjectMapping.SamePlatform("Any CPU", "x64"));
        Assert.False(ProjectMapping.Standalone(file, debug).AppliesTo(new(solution, TargetType.Solution), file));
    }
}
