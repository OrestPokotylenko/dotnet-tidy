using System.Reflection;
using System.Xml.Linq;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Classification;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class FrameworkSubstitutionTests
{
    [Theory]
    [InlineData("implicit", false)]
    [InlineData("explicit", true)]
    [InlineData("runtime", true)]
    [InlineData("transitive", false)]
    [InlineData("package", false)]
    [InlineData("higherPackage", false)]
    [InlineData("relative", true)]
    public async Task Analyze_TracksActualReferenceOrigin(string mode, bool older)
    {
        using TemporaryDotnetWorkspace workspace = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string Id = "Fixture.Mvc";
        const string Name = "Microsoft.AspNetCore.Mvc.Core";
        const string FileName = Name + ".dll";
        string asset = (mode == "runtime" ? "lib" : "ref") + "/net10.0/" + FileName;
        XElement framework = new("FrameworkReference", new XAttribute("Include", "Microsoft.AspNetCore.App"));
        XDocument baseline = TemporaryProject.CreateProjectDocument();
        baseline.Root!.Add(new XElement("ItemGroup", framework));
        TemporaryProject provider = TemporaryProject.Create(workspace.RootPath, "Provider", baseline);
        await workspace.RestoreSuccessfullyAsync(provider);
        var evaluation = ProjectEvaluator.Evaluate(provider.ProjectPath);
        var resolved = await ResolvedAssemblyReferenceReader.ReadAsync(provider.ProjectPath,
            Assert.Single(evaluation.TargetFrameworks), ct);
        string source = Assert.Single(resolved.References, item => Path.GetFileName(item.Path) == FileName).Path;

        byte[] packageAssembly = mode == "higherPackage" ? CreateAssembly(source, "11.0.0.0")
            : older ? CreateAssembly(source, "1.0.0.0") : await File.ReadAllBytesAsync(source, ct);
        PackTool(workspace, Id, files: new Dictionary<string, byte[]>
        {
            [asset] = packageAssembly
        });
        XDocument project = TemporaryProject.CreateProjectDocument();
        XElement items = new("ItemGroup", new XElement("PackageReference",
            new XAttribute("Include", Id), new XAttribute("Version", PackageVersion)));
        project.Root!.Add(items);
        switch (mode)
        {
            case "implicit":
                project.Root.SetAttributeValue("Sdk", "Microsoft.NET.Sdk.Web");
                project.Root.Element("PropertyGroup")!.Add(new XElement("OutputType", "Library"));
                break;
            case "relative":
                await File.WriteAllBytesAsync(Path.Combine(workspace.RootPath, FileName), packageAssembly, ct);
                items.Add(new XElement("Reference", new XAttribute("Include", "../" + FileName)));
                goto case "explicit";
            case "higherPackage":
            case "runtime":
            case "explicit":
                items.Add(framework);
                break;
            case "transitive":
                items.Add(new XElement("ProjectReference", new XAttribute("Include", provider.ProjectPath)));
                break;
        }

        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] = "public class Consumer { public System.Type Marker => typeof(Microsoft.AspNetCore.Mvc.ControllerAttribute); }"
            });
        await workspace.RestoreSuccessfullyAsync(consumer);
        var inputs = await AnalyzeInputsAsync(consumer, ct);
        var references = Assert.Single(inputs.References);
        var selected = Assert.Single(references.References, item => Path.GetFileName(item.Path) == FileName);
        var usage = Assert.Single(inputs.Usage.Frameworks);
        var mapping = Assert.Single(usage.AssemblyMappings, item => item.Assembly.Name == Name);
        var dependency = Assert.Single(usage.Dependencies, item => item.Id == Id);
        string packagePath = Path.GetFullPath(Path.Combine(workspace.PackageCachePath,
            Assert.Single(inputs.Graphs).Nodes[Id].PackagePath!, asset));
        Assert.True(mapping.Assembly.IsUsed);
        Assert.Equal(selected.Path, mapping.Assembly.Path);
        var owner = Assert.Single(mapping.Candidates);
        if (mode is "package" or "higherPackage")
        {
            if (mode == "higherPackage")
            {
                Assert.Contains(references.Conflicts ?? [], item => item.Path == source);
            }

            Assert.Equal(packagePath, selected.Path);
            Assert.Equal(AssemblyOriginKind.Package, owner.Kind);
            Assert.Equal(DependencyUsageStatus.Used, dependency.Status);
            return;
        }

        Assert.Equal(source, selected.Path);
        Assert.Equal("Microsoft.AspNetCore.App", selected.FrameworkReferenceName);
        Assert.Equal(AssemblyOriginKind.Framework, owner.Kind);
        Assert.Null(owner.DependencyId);
        Assert.Contains(references.Conflicts ?? [], item =>
            item.ItemType == "Reference" && item.Path == packagePath && item.PackageId == Id);
        Assert.Equal(DependencyUsageStatus.Unknown, dependency.Status);
        if (mode == "runtime")
        {
            Assert.Contains(references.Conflicts ?? [], item =>
                item.ItemType == "Runtime" && item.Path == packagePath && item.PackageId == Id);
            Assert.Contains(asset, dependency.Assets!.Runtime);
            var classification = DependencySafetyClassifier.Classify(inputs.Project, inputs.Graphs, inputs.Usage, ct: ct);
            Assert.Equal(DependencyClassification.Unknown,
                Assert.Single(classification.Declarations, item => item.Id == Id).Classification);
        }

        if (mode == "relative")
        {
            Assert.Contains(references.Conflicts ?? [], item =>
                item.Path == Path.Combine(workspace.RootPath, FileName) && item.PackageId is null);
            Assert.Equal("DTU2006", Assert.Single(dependency.Diagnostics).Id);
            return;
        }

        Assert.Contains(dependency.Diagnostics, item => item.Id == "DTU2018" &&
            item.Message.Contains(older ? "1.0.0.0" : "10.0.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_DeduplicatesEquivalentReferenceConflicts()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var project = TemporaryProject.CreateProjectDocument();
        project.Root!.Add(XElement.Parse("""
            <Target Name="DuplicateConflicts" AfterTargets="ResolveReferences">
              <ItemGroup>
                <_ConflictPackageFiles Include="Duplicate.dll;Duplicate.dll"
                    ConflictItemType="Reference" NuGetPackageId="Fixture" NuGetPackageVersion="1.0.0" />
              </ItemGroup>
              <Error Condition="@(_ConflictPackageFiles->WithMetadataValue('NuGetPackageId', 'Fixture')->Count()) != 2"
                     Text="Expected two equivalent conflict records before reading." />
            </Target>
            """));
        var consumer = TemporaryProject.Create(workspace.RootPath, "Consumer", project);
        await workspace.RestoreSuccessfullyAsync(consumer);
        var evaluation = ProjectEvaluator.Evaluate(consumer.ProjectPath);
        var result = await ResolvedAssemblyReferenceReader.ReadAsync(consumer.ProjectPath,
            Assert.Single(evaluation.TargetFrameworks), TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);
        var conflict = Assert.Single(result.Conflicts ?? [], item => item.PackageId == "Fixture");
        Assert.Equal("Reference", conflict.ItemType);
        Assert.Equal("1.0.0", conflict.PackageVersion);
        Assert.Equal("Duplicate.dll", Path.GetFileName(conflict.Path));
    }

    [Fact]
    public async Task Analyze_WebSdkPruningDoesNotCreateCompileConflicts()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string Id = "Microsoft.Extensions.Configuration";
        PackTool(workspace, Id, files: new Dictionary<string, byte[]>
        {
            ["lib/net10.0/Microsoft.Extensions.Configuration.dll"] = []
        });
        XDocument project = TemporaryProject.CreateProjectDocument();
        project.Root!.SetAttributeValue("Sdk", "Microsoft.NET.Sdk.Web");
        project.Root.Element("PropertyGroup")!.Add(new XElement("OutputType", "Library"));
        project.Root.Add(new XElement("ItemGroup", new XElement("PackageReference",
            new XAttribute("Include", Id), new XAttribute("Version", PackageVersion))));
        TemporaryProject consumer = TemporaryProject.Create(workspace.RootPath, "Pruned", project);
        await workspace.RestoreSuccessfullyAsync(consumer);
        var inputs = await AnalyzeInputsAsync(consumer, TestContext.Current.CancellationToken);
        var pruned = Assert.Single(Assert.Single(inputs.Usage.Frameworks).Dependencies, item => item.Id == Id);
        Assert.Empty(pruned.Assets!.Compile);
        Assert.DoesNotContain(Assert.Single(inputs.References).Conflicts ?? [], item => item.PackageId == Id);
        Assert.DoesNotContain(pruned.Diagnostics, diagnostic => diagnostic.Id is "DTU2006" or "DTU2018");
    }

    private static byte[] CreateAssembly(string source, string version)
    {
        AssemblyName identity = AssemblyName.GetAssemblyName(source);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithCryptoPublicKey([.. identity.GetPublicKey()!]).WithPublicSign(true);
        var compilation = CSharpCompilation.Create(identity.Name,
            [CSharpSyntaxTree.ParseText($$"""
                [assembly: System.Reflection.AssemblyVersion("{{version}}")]
                namespace Microsoft.AspNetCore.Mvc { public sealed class ControllerAttribute { } }
                """)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], options);
        using MemoryStream stream = new();
        var result = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }
}
