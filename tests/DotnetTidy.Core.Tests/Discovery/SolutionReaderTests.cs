using System.Diagnostics.CodeAnalysis;
using System.Xml;
using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Discovery;

namespace DotnetTidy.Core.Tests.Discovery;

public sealed class SolutionReaderTests
{
    [Theory]
    [InlineData("MixedProjects.sln")]
    [InlineData("MixedProjects.slnx")]
    public async Task ReadProjectEntriesAsync_WithMixedProjects_PreservesUnsupportedProjects(
        string fileName)
    {
        IReadOnlyList<SolutionProjectEntry> entries =
            await SolutionReader.ReadProjectEntriesAsync(
                GetTestDataPath(fileName),
                TestContext.Current.CancellationToken);

        Assert.Equal(4, entries.Count);
        Assert.Equal(2, entries.Count(entry => entry.IsSupported));
        Assert.Contains(entries, entry =>
            !entry.IsSupported && entry.Path.EndsWith(
                "VisualBasic.vbproj",
                StringComparison.Ordinal));
        Assert.Contains(entries, entry =>
            !entry.IsSupported && entry.Path.EndsWith(
                "FSharp.fsproj",
                StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MixedProjects.sln")]
    [InlineData("MixedProjects.slnx")]
    public async Task ReadProjectsAsync_WithSupportedSolution_ReturnsOnlyCSharpProjects(
        string fileName)
    {
        string solutionPath = GetTestDataPath(fileName);
        string solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        string[] expectedProjects =
        [
            Path.Combine(solutionDirectory, "src", "App", "App.csproj"),
            Path.Combine(
                solutionDirectory,
                "src",
                "Library",
                "Library.CSPROJ")
        ];

        IReadOnlyList<string> projects =
            await SolutionReader.ReadProjectsAsync(
                solutionPath,
                TestContext.Current.CancellationToken);

        Assert.Equal(expectedProjects, projects);
    }

    [Fact]
    public async Task ReadProjectsAsync_WithEmptySolution_ReturnsEmptyList()
    {
        string solutionPath = GetTestDataPath("Empty.slnx");

        IReadOnlyList<string> projects =
            await SolutionReader.ReadProjectsAsync(
                solutionPath,
                TestContext.Current.CancellationToken);

        Assert.Empty(projects);
    }

    [Fact]
    public async Task ReadProjectsAsync_WithMissingReferencedProjects_ReturnsTheirPaths()
    {
        string solutionPath = GetTestDataPath("MixedProjects.slnx");
        string expectedProject = Path.Combine(
            Path.GetDirectoryName(solutionPath)!,
            "src",
            "App",
            "App.csproj");

        Assert.False(File.Exists(expectedProject));

        IReadOnlyList<string> projects =
            await SolutionReader.ReadProjectsAsync(
                solutionPath,
                TestContext.Current.CancellationToken);

        Assert.Contains(expectedProject, projects);
    }

    [Fact]
    public async Task ReadProjectsAsync_WithUnsupportedFormat_ThrowsNotSupportedException()
    {
        string solutionPath = GetTestDataPath("Unsupported.txt");

        NotSupportedException exception =
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                SolutionReader.ReadProjectsAsync(
                    solutionPath,
                    TestContext.Current.CancellationToken));

        Assert.Contains(
            $"Unsupported solution format: {solutionPath}",
            exception.Message);
    }

    [Fact]
    public async Task ReadProjectsAsync_WithMissingSolution_ThrowsFileNotFoundException()
    {
        string solutionPath = GetTestDataPath("Missing.slnx");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            SolutionReader.ReadProjectsAsync(
                solutionPath,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadProjectsAsync_WithMalformedSolution_ThrowsXmlException()
    {
        string solutionPath = GetTestDataPath("Malformed.slnx");

        await Assert.ThrowsAsync<XmlException>(() =>
            SolutionReader.ReadProjectsAsync(
                solutionPath,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    [SuppressMessage(
        "xUnit",
        "xUnit1051",
        Justification = "This test requires an already-cancelled token.")]
    public async Task ReadProjectsAsync_WithCancelledToken_ThrowsOperationCanceledException()
    {
        string solutionPath = GetTestDataPath("MixedProjects.slnx");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SolutionReader.ReadProjectsAsync(
                solutionPath,
                cancellation.Token));
    }

    private static string GetTestDataPath(string fileName)
    {
        return Path.Combine(
            AppContext.BaseDirectory,
            "Discovery",
            "TestData",
            fileName);
    }
}
