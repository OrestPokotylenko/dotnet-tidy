using System.Text;
using System.Text.Json;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Tests.Evaluation;
using NuGet.Common;
using NuGet.LibraryModel;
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

    [Theory]
    [InlineData(null, LibraryIncludeFlags.All)]
    [InlineData("All", LibraryIncludeFlags.All)]
    [InlineData("None", LibraryIncludeFlags.None)]
    [InlineData("BuildTransitive", LibraryIncludeFlags.BuildTransitive)]
    [InlineData("Compile, BuildTransitive", LibraryIncludeFlags.Compile | LibraryIncludeFlags.BuildTransitive)]
    public void Read_PreservesEffectiveInclusions(string? include, LibraryIncludeFlags expected)
    {
        string path = WriteDependency(include is null ? "" : $"\"include\":\"{include}\",");
        var framework = Assert.Single(AssetsFileReader.Read(path).PackageSpec!.TargetFrameworks);
        Assert.Equal(expected, Assert.Single(framework.Dependencies).IncludeType);
    }

    [Theory]
    [InlineData("\"include\":null,")]
    [InlineData("\"include\":1,")]
    [InlineData("\"include\":\"1\",")]
    [InlineData("\"include\":\"\",")]
    [InlineData("\"include\":\"Compile,\",")]
    [InlineData("\"include\":\"Compile;Build\",")]
    [InlineData("\"include\":\"BuildMultitargeting\",")]
    [InlineData("\"include\":\"None, Compile\",")]
    [InlineData("\"include\":\"Compile, compile\",")]
    [InlineData("\"include\":\"All\",\"include\":\"None\",")]
    [InlineData("\"include\":\"All\",\"Include\":\"None\",")]
    [InlineData("\"suppressParent\":\"Unknown\",")]
    [InlineData("\"exclude\":\"Unknown\",")]
    [InlineData("\"exclude\":\"1\",")]
    [InlineData("\"exclude\":1,")]
    [InlineData("\"exclude\":\"build;buildTransitive\",")]
    [InlineData("\"exclude\":\"None\",\"exclude\":\"All\",")]
    [InlineData("\"exclude\":\"None\",\"Exclude\":\"Build\",")]
    [InlineData("\"include\":\"BuildTransitive\",\"exclude\":\"Build\",")]
    [InlineData("\"include\":\"BuildTransitive\",\"exclude\":\"BuildTransitive\",")]
    public void Read_RejectsAmbiguousOrUnsupportedMetadata(string fields)
    {
        string path = WriteDependency(fields);
        Assert.Throws<InvalidDataException>(() => AssetsFileReader.Read(path));
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("NET10.0")]
    [InlineData("Direct.Package")]
    [InlineData("direct.package")]
    public void Read_RejectsDuplicateIdentities(string duplicate)
    {
        string path = WriteDependency("", duplicate);
        Assert.Throws<InvalidDataException>(() => AssetsFileReader.Read(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_PreservesEffectiveInclusionsWithOptionalUtf8Bom(bool emitBom)
    {
        string path = WriteDependency("\"include\":\"BuildTransitive\",");
        File.WriteAllText(path, File.ReadAllText(path), new UTF8Encoding(emitBom));

        var framework = Assert.Single(AssetsFileReader.Read(path).PackageSpec!.TargetFrameworks);
        Assert.Equal(LibraryIncludeFlags.BuildTransitive, Assert.Single(framework.Dependencies).IncludeType);
    }

    [Theory]
    [InlineData("NET10.0", "net10.0", "net10.0")]
    [InlineData("net10.0", "net10.0", ".NETCoreApp,Version=v10.0")]
    [InlineData("netcoreapp5.0", "net5.0", "netcoreapp5.0")]
    [InlineData("net10.0-windows7.0", "net10.0-windows7.0", "net10.0-windows")]
    [InlineData("net10.0-windows", "net10.0-windows7.0", "net10.0-windows")]
    [InlineData("custom", "net10.0", "custom")]
    public void Read_ReconcilesFrameworkAliases(string key, string identity, string alias)
    {
        string path = WriteFrameworks($$"""
            "{{key}}": {
              "framework": "{{identity}}", "targetAlias": "{{alias}}",
              "dependencies": {
                "Direct.Package": { "include": "BuildTransitive", "target": "Package", "version": "[1.0.0, )" }
              }
            }
            """);

        var framework = Assert.Single(AssetsFileReader.Read(path).PackageSpec!.TargetFrameworks);
        Assert.Equal(identity, framework.FrameworkName.GetShortFolderName());
        Assert.Equal(LibraryIncludeFlags.BuildTransitive, Assert.Single(framework.Dependencies).IncludeType);
    }

    [Theory]
    [InlineData("\"net10.0\":{\"targetAlias\":\"net9.0\"}")]
    [InlineData("\"net10.0\":{\"targetAlias\":\".NETCoreApp,Version=v9.0\"}")]
    [InlineData("\"net10.0\":{\"targetAlias\":\".NETCoreApp,Version=Nope\"}")]
    [InlineData("\"net10.0-windows\":{\"targetAlias\":\"custom\"},\"NET10.0-WINDOWS\":{\"framework\":\"net10.0-windows7.0\",\"targetAlias\":\"net10.0-windows\"}")]
    [InlineData("\"net10.0\":{\"framework\":\"net10.0\",\"Framework\":\"net9.0\"}")]
    [InlineData("\"net10.0\":{\"targetAlias\":\"common\"},\"net9.0\":{\"targetAlias\":\"COMMON\"}")]
    [InlineData("\"net10.0\":{},\"other\":{\"framework\":\"net10.0\",\"targetAlias\":\"other\"}")]
    public void Read_RejectsAmbiguousFrameworkMappings(string frameworks)
    {
        string path = WriteFrameworks(frameworks);
        Assert.Throws<InvalidDataException>(() => AssetsFileReader.Read(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Validate_MatchingPackagesCannotExchangeFrameworkMetadata(bool swap)
    {
        string projectPath = Path.Combine(_testRoot, "Root.csproj");
        var project = DependencyTestData.CreateValidationScenario(projectPath).Project;
        var framework = Assert.Single(project.TargetFrameworks);
        var package = Assert.Single(framework.PackageReferences) with { IncludeAssets = "buildTransitive" };
        project = project with
        {
            TargetFrameworks =
            [
                framework with { PackageReferences = [package with { ExcludeAssets = "build" }], ProjectReferences = [] },
                framework with { TargetFramework = "net9.0", PackageReferences = [package], ProjectReferences = [] }
            ]
        };
        string path = WriteFrameworks($$"""
            "net10.0": {
              "framework": "{{(swap ? "net9.0" : "net10.0")}}", "targetAlias": "net10.0",
              "dependencies": {
                "Direct.Package": { "include": "BuildTransitive", "target": "Package", "version": "[1.0.0, )" }
              }
            },
            "net9.0": {
              "framework": "{{(swap ? "net10.0" : "net9.0")}}", "targetAlias": "net9.0",
              "dependencies": {
                "Direct.Package": { "include": "Build, BuildTransitive", "target": "Package", "version": "[1.0.0, )" }
              }
            }
            """);

        void Validate() => AssetsFileValidator.Validate(AssetsFileReader.Read(path), project);
        if (swap)
        {
            Assert.Throws<InvalidDataException>(Validate);
        }
        else
        {
            Validate();
        }
    }

    private string WriteFrameworks(string frameworks)
    {
        string path = Path.Combine(_testRoot, "project.assets.json");
        string projectPath = Path.Combine(_testRoot, "Root.csproj");
        File.WriteAllText(path, $$"""
            {
              "version": 3,
              "targets": { "net10.0": {}, "net9.0": {} },
              "project": {
                "restore": {
                  "projectPath": {{JsonSerializer.Serialize(projectPath)}},
                  "frameworks": { "net10.0": { "projectReferences": {} }, "net9.0": { "projectReferences": {} } }
                },
                "frameworks": { {{frameworks}} }
              }
            }
            """);
        return path;
    }

    private string WriteDependency(string fields, string? duplicate = null)
    {
        string path = Path.Combine(_testRoot, "project.assets.json");
        string package = $"{{{fields}\"target\":\"Package\",\"version\":\"[1.0.0, )\"}}";
        string packages = $"\"Direct.Package\":{package}";
        if (string.Equals(duplicate, "Direct.Package", StringComparison.OrdinalIgnoreCase))
        {
            packages += $",\"{duplicate}\":{package}";
        }

        string framework = $"{{\"dependencies\":{{{packages}}}}}";
        string frameworks = $"\"net10.0\":{framework}";
        if (string.Equals(duplicate, "net10.0", StringComparison.OrdinalIgnoreCase))
        {
            frameworks += $",\"{duplicate}\":{framework}";
        }

        File.WriteAllText(path, $$"""
            {
              "version": 3,
              "targets": { "net10.0": {} },
              "project": { "frameworks": { {{frameworks}} } }
            }
            """);
        return path;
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
