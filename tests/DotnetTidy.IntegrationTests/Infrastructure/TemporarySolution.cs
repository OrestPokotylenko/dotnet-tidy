using System.Xml.Linq;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class TemporarySolution
{
    internal static void Write(
        string solutionPath,
        params string[] projectPaths)
    {
        string solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        var solution = new XDocument(new XElement(
            "Solution",
            projectPaths.Select(path => new XElement(
                "Project",
                new XAttribute(
                    "Path",
                    Path.GetRelativePath(solutionDirectory, path))))));

        solution.Save(solutionPath);
    }
}
