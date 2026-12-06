using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Discovery;

namespace DotnetTidy.Core.Tests.Discovery;

public sealed class TargetResolverTests : IDisposable
{
    private readonly string _workingDirectory;

    public TargetResolverTests()
    {
        _workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(_workingDirectory);
    }

    [Fact]
    public void Resolve_WithExplicitProject_ReturnsProjectWithFullPath()
    {
        string relativePath = Path.Combine("src", "Application.CSPROJ");
        string projectPath = CreateFile(relativePath);

        ResolvedTarget target = TargetResolver.Resolve(
            _workingDirectory,
            projectPath: relativePath);

        Assert.Equal(projectPath, target.Path);
        Assert.Equal(TargetType.Project, target.Type);
    }

    [Theory]
    [InlineData("Application.sln")]
    [InlineData("Application.SLNX")]
    public void Resolve_WithExplicitSolution_ReturnsSolutionWithFullPath(
        string fileName)
    {
        string solutionPath = CreateFile(fileName);

        ResolvedTarget target = TargetResolver.Resolve(
            _workingDirectory,
            solutionPath: fileName);

        Assert.Equal(solutionPath, target.Path);
        Assert.Equal(TargetType.Solution, target.Type);
    }

    [Fact]
    public void Resolve_WithProjectAndSolution_ThrowsArgumentException()
    {
        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            TargetResolver.Resolve(
                _workingDirectory,
                projectPath: "Application.csproj",
                solutionPath: "Application.slnx"));

        Assert.Equal(
            "Project and solution cannot be specified together.",
            exception.Message);
    }

    [Fact]
    public void Resolve_WithMissingExplicitProject_ThrowsFileNotFoundException()
    {
        string expectedPath = Path.Combine(
            _workingDirectory,
            "Missing.csproj");

        FileNotFoundException exception =
            Assert.Throws<FileNotFoundException>(() =>
                TargetResolver.Resolve(
                    _workingDirectory,
                    projectPath: "Missing.csproj"));

        Assert.Equal(expectedPath, exception.FileName);
        Assert.Contains("Target file was not found.", exception.Message);
    }

    [Fact]
    public void Resolve_WithMissingExplicitSolution_ThrowsFileNotFoundException()
    {
        string expectedPath = Path.Combine(
            _workingDirectory,
            "Missing.slnx");

        FileNotFoundException exception =
            Assert.Throws<FileNotFoundException>(() =>
                TargetResolver.Resolve(
                    _workingDirectory,
                    solutionPath: "Missing.slnx"));

        Assert.Equal(expectedPath, exception.FileName);
        Assert.Contains("Target file was not found.", exception.Message);
    }

    [Fact]
    public void Resolve_WithNonProjectFileAsProject_ThrowsArgumentException()
    {
        CreateFile("Application.sln");

        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            TargetResolver.Resolve(
                _workingDirectory,
                projectPath: "Application.sln"));

        Assert.Equal("Unsupported file extension: .sln", exception.Message);
    }

    [Fact]
    public void Resolve_WithNonSolutionFileAsSolution_ThrowsArgumentException()
    {
        CreateFile("Application.csproj");

        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            TargetResolver.Resolve(
                _workingDirectory,
                solutionPath: "Application.csproj"));

        Assert.Equal(
            "Unsupported file extension: .csproj",
            exception.Message);
    }

    [Fact]
    public void Resolve_WithSingleDiscoveredProject_ReturnsProject()
    {
        string projectPath = CreateFile("Application.csproj");
        CreateFile("notes.txt");

        ResolvedTarget target = TargetResolver.Resolve(_workingDirectory);

        Assert.Equal(projectPath, target.Path);
        Assert.Equal(TargetType.Project, target.Type);
    }

    [Theory]
    [InlineData("Application.sln")]
    [InlineData("Application.SLNX")]
    public void Resolve_WithSingleDiscoveredSolution_ReturnsSolution(
        string fileName)
    {
        string solutionPath = CreateFile(fileName);

        ResolvedTarget target = TargetResolver.Resolve(_workingDirectory);

        Assert.Equal(solutionPath, target.Path);
        Assert.Equal(TargetType.Solution, target.Type);
    }

    [Fact]
    public void Resolve_WithSolutionAndProjects_PrefersSolution()
    {
        CreateFile("First.csproj");
        CreateFile("Second.csproj");
        string solutionPath = CreateFile("Application.slnx");

        ResolvedTarget target = TargetResolver.Resolve(_workingDirectory);

        Assert.Equal(solutionPath, target.Path);
        Assert.Equal(TargetType.Solution, target.Type);
    }

    [Fact]
    public void Resolve_WithMultipleProjectsAndNoSolution_ThrowsInvalidOperationException()
    {
        CreateFile("First.csproj");
        CreateFile("Second.csproj");

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() =>
                TargetResolver.Resolve(_workingDirectory));

        Assert.Equal(
            "Multiple projects found. Specify one using --project.",
            exception.Message);
    }

    [Fact]
    public void Resolve_WithMultipleSolutions_ThrowsInvalidOperationException()
    {
        CreateFile("First.sln");
        CreateFile("Second.slnx");

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() =>
                TargetResolver.Resolve(_workingDirectory));

        Assert.Equal(
            "Multiple solutions found. Specify one using --solution.",
            exception.Message);
    }

    [Fact]
    public void Resolve_WithoutProjectOrSolution_ThrowsInvalidOperationException()
    {
        CreateFile("notes.txt");

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() =>
                TargetResolver.Resolve(_workingDirectory));

        Assert.Equal("No project or solution was found.", exception.Message);
    }

    [Fact]
    public void Resolve_WithTargetOnlyInNestedDirectory_DoesNotDiscoverTarget()
    {
        CreateFile(Path.Combine("src", "Application.csproj"));

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() =>
                TargetResolver.Resolve(_workingDirectory));

        Assert.Equal("No project or solution was found.", exception.Message);
    }

    [Fact]
    public void Resolve_WithMissingWorkingDirectory_ThrowsDirectoryNotFoundException()
    {
        string missingDirectory = Path.Combine(
            _workingDirectory,
            "missing");

        Assert.Throws<DirectoryNotFoundException>(() =>
            TargetResolver.Resolve(missingDirectory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }

    private string CreateFile(string relativePath)
    {
        string fullPath = Path.Combine(_workingDirectory, relativePath);
        string? directory = Path.GetDirectoryName(fullPath);

        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, string.Empty);
        return fullPath;
    }
}
