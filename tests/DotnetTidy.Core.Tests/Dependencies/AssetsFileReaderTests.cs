using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Tests.Evaluation;
using NuGet.Common;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Tests.Dependencies;

[Collection(MSBuildEvaluationCollectionDefinition.Name)]
public sealed class AssetsFileReaderTests : IDisposable
{
    private readonly string _testRoot;

    public AssetsFileReaderTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "DotnetTidy.Tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(_testRoot);
    }

    [Fact]
    public void Read_WithValidAssetsFile_ReturnsLockFile()
    {
        string projectPath = Path.Combine(_testRoot, "Root.csproj");
        LockFile expected =
            DependencyTestData.CreateGraphLockFile(projectPath);
        string assetsPath = WriteAssetsFile(expected);

        LockFile actual = AssetsFileReader.Read(assetsPath);

        Assert.Single(actual.Targets);
        Assert.Equal(3, Assert.Single(actual.Targets).Libraries.Count);
        Assert.Equal(projectPath, actual.PackageSpec!.RestoreMetadata!.ProjectPath);
    }

    [Fact]
    public void Read_WithMissingFile_ThrowsFileNotFoundException()
    {
        string assetsPath = Path.Combine(
            _testRoot,
            "missing.project.assets.json");

        FileNotFoundException exception =
            Assert.Throws<FileNotFoundException>(() =>
                AssetsFileReader.Read(assetsPath));

        Assert.Equal(assetsPath, exception.FileName);
        Assert.Contains("Run 'dotnet restore'.", exception.Message);
    }

    [Fact]
    public void Read_WithoutTargets_ThrowsInvalidDataException()
    {
        string assetsPath = WriteAssetsFile(new LockFile
        {
            Version = 3,
            Targets = []
        });

        InvalidDataException exception =
            Assert.Throws<InvalidDataException>(() =>
                AssetsFileReader.Read(assetsPath));

        Assert.Contains("No dependency targets found", exception.Message);
    }

    [Fact]
    public void Read_WithRestoreError_ThrowsInvalidDataException()
    {
        string projectPath = Path.Combine(_testRoot, "Root.csproj");
        LockFile lockFile =
            DependencyTestData.CreateGraphLockFile(projectPath);
        lockFile.LogMessages =
        [
            new AssetsLogMessage(
                LogLevel.Error,
                NuGetLogCode.NU1101,
                "Unable to find package Missing.Package")
        ];
        string assetsPath = WriteAssetsFile(lockFile);

        InvalidDataException exception =
            Assert.Throws<InvalidDataException>(() =>
                AssetsFileReader.Read(assetsPath));

        Assert.Contains("Restore failed (NU1101)", exception.Message);
        Assert.Contains("Missing.Package", exception.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private string WriteAssetsFile(LockFile lockFile)
    {
        string path = Path.Combine(
            _testRoot,
            $"{Guid.NewGuid():N}.project.assets.json");

        new LockFileFormat().Write(path, lockFile);
        return path;
    }
}
