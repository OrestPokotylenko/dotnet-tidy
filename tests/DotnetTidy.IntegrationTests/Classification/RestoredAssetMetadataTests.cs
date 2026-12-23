using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using NuGet.ProjectModel;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class RestoredAssetMetadataTests
{
    [Theory]
    [InlineData("ExcludeAssets='build'", "ExcludeAssets='build'", true)]
    [InlineData("ExcludeAssets='build'", "", false)]
    [InlineData("", "ExcludeAssets='build'", false)]
    [InlineData("ExcludeAssets='build'", "ExcludeAssets='build;buildTransitive'", false)]
    [InlineData("ExcludeAssets='build;buildTransitive'", "ExcludeAssets='build'", false)]
    [InlineData("ExcludeAssets='build;buildTransitive'", "ExcludeAssets='build;buildTransitive'", true)]
    [InlineData("ExcludeAssets='buildTransitive'", "ExcludeAssets='buildTransitive'", true)]
    [InlineData("IncludeAssets='buildTransitive' ExcludeAssets='build'", "IncludeAssets='buildTransitive' ExcludeAssets='build'", true)]
    [InlineData("ExcludeAssets='build;runtime'", "ExcludeAssets='Runtime;BUILD;build'", true)]
    [InlineData("", "IncludeAssets='all' ExcludeAssets='none'", true)]
    [InlineData("IncludeAssets='none'", "ExcludeAssets='all'", true)]
    [InlineData("", "ExcludeAssets='compile'", false)]
    [InlineData("", "ExcludeAssets='runtime'", false)]
    [InlineData("", "ExcludeAssets='native'", false)]
    [InlineData("", "PrivateAssets='all'", false)]
    public async Task RestoredPackageAssets_MatchEffectiveFlags(string restored, string current, bool valid)
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        static XDocument Project(string metadata) => XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Version="1.0.0" {metadata} />
              </ItemGroup>
            </Project>
            """);

        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", Project(restored));
        await workspace.RestoreSuccessfullyAsync(consumer);
        if (restored != current)
        {
            Project(current).Save(consumer.ProjectPath);
        }

        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(consumer.ProjectPath);
        LockFile assets = AssetsFileReader.Read(consumer.AssetsFilePath);
        if (valid)
        {
            AssetsFileValidator.Validate(assets, evaluated);
        }
        else
        {
            InvalidDataException error = Assert.Throws<InvalidDataException>(
                () => AssetsFileValidator.Validate(assets, evaluated));
            Assert.Contains("Asset metadata of 'Tool' changed", error.Message);
        }
    }

    [Fact]
    public async Task Check_BuildExclusionOnlyReportsStaleAfterRemoval()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        XDocument project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Version="1.0.0" ExcludeAssets="build" />
              </ItemGroup>
            </Project>
            """);
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project);
        await workspace.RestoreSuccessfullyAsync(consumer);
        Task<DotnetCommandResult> CheckAsync() => DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", consumer.ProjectPath, "--check", "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        var fresh = await CheckAsync();
        fresh.EnsureSuccess();
        Assert.DoesNotContain("DTA5002", fresh.StandardOutput);

        project.Descendants("PackageReference").Single().SetAttributeValue("ExcludeAssets", null);
        project.Save(consumer.ProjectPath);
        var stale = await CheckAsync();
        Assert.Equal(3, stale.ExitCode);
        Assert.Contains("DTA5002", stale.StandardOutput);
        Assert.Contains("Asset metadata of 'Tool' changed", stale.StandardOutput);
    }

    [Fact]
    public async Task RestoredPackageAssets_ValidateCentralVersionsAndConditionalFrameworksAcrossRids()
    {
        using TemporaryDotnetWorkspace workspace = new();
        PackTool(workspace, "Tool", "build/Tool.targets");
        string central = Path.Combine(workspace.RootPath, "Directory.Packages.props");
        static XDocument Versions(string version) => XDocument.Parse($"""
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Tool" Version="{version}" /></ItemGroup>
            </Project>
            """);
        Versions("1.0.0").Save(central);
        XDocument project = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
                <RuntimeIdentifiers Condition="'$(TargetFramework)' == 'net10.0'">win-x64;linux-x64</RuntimeIdentifiers>
                <EnableAppHostPackDownload>false</EnableAppHostPackDownload>
                <EnableRuntimePackDownload>false</EnableRuntimePackDownload>
                <UseAppHost>false</UseAppHost>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Tool" Condition="'$(TargetFramework)' == 'net10.0'" ExcludeAssets="build" />
                <PackageReference Include="Tool" Condition="'$(TargetFramework)' == 'netstandard2.1'" ExcludeAssets="build;buildTransitive" />
              </ItemGroup>
            </Project>
            """);
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project);
        await workspace.RestoreSuccessfullyAsync(consumer);
        LockFile assets = AssetsFileReader.Read(consumer.AssetsFilePath);
        EvaluatedProject evaluated = ProjectEvaluator.Evaluate(consumer.ProjectPath);
        foreach (string rid in new[] { "win-x64", "linux-x64" })
        {
            Assert.Contains(assets.Targets, target => target.RuntimeIdentifier == rid);
            Assert.Contains(evaluated.TargetFrameworks, framework => framework.RuntimeIdentifier == rid);
        }

        AssetsFileValidator.Validate(assets, evaluated);
        Versions("2.0.0").Save(central);
        var staleVersion = Assert.Throws<InvalidDataException>(() =>
            AssetsFileValidator.Validate(assets, ProjectEvaluator.Evaluate(consumer.ProjectPath)));
        Assert.Contains("version", staleVersion.Message, StringComparison.OrdinalIgnoreCase);

        Versions("1.0.0").Save(central);
        project.Descendants("PackageReference").First().SetAttributeValue("ExcludeAssets",
            "$(ExcludedAssets)");
        project.Descendants("PropertyGroup").Single().Add(
            new XElement("ExcludedAssets", new XAttribute("Condition", "'$(RuntimeIdentifier)' != 'win-x64'"), "build"));
        project.Save(consumer.ProjectPath);
        var staleRid = Assert.Throws<InvalidDataException>(() =>
            AssetsFileValidator.Validate(assets, ProjectEvaluator.Evaluate(consumer.ProjectPath)));
        Assert.Contains("Asset metadata of 'Tool' changed", staleRid.Message);
    }
}
