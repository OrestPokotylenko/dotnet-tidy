using System.Collections.Immutable;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace DotnetTidy.Core.Tests.Analysis.Roslyn;

public sealed class AssemblyUsageAnalyzerTests
{
    private static readonly MetadataReference _runtimeReference =
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location);

    [Fact]
    public void AnalyzeCompilation_WithCompleteCompilation_ReturnsAuthoritativeEvidence()
    {
        PortableExecutableReference usedReference =
            CreateDependencyReference("Used.Dependency");
        PortableExecutableReference unusedReference =
            CreateDependencyReference("Unused.Dependency");
        CSharpCompilation compilation = CreateCompilation(
            "public static class Consumer { public static Used.Dependency.Marker Create() => new(); }",
            usedReference,
            unusedReference);
        string usedIdentity = GetIdentity(compilation, usedReference);
        var projectPaths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [usedIdentity] = "Used.Dependency.csproj"
        };

        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework(),
            compilation,
            projectPaths,
            hasUnresolvedProjectReferences: false,
            knownDiagnostics: [],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);

        AssemblyUsage used = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "Used.Dependency");
        AssemblyUsage unused = Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "Unused.Dependency");

        Assert.True(used.IsUsed);
        Assert.False(unused.IsUsed);
        Assert.Equal("Used.Dependency.csproj", used.ReferencedProjectPath);
        Assert.Null(used.Path);
    }

    [Fact]
    public void AnalyzeCompilation_WithWarning_PreservesFrameworkContextAndSuccess()
    {
        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework() with
            {
                RuntimeIdentifier = "linux-x64"
            },
            CreateCompilation("#warning shared"),
            referencedProjectPaths: [],
            hasUnresolvedProjectReferences: false,
            knownDiagnostics: [],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Success, result.Status);
        AnalysisDiagnostic warning = Assert.Single(result.Diagnostics, item => item.Id == "CS1030");
        Assert.Equal("Compiler", warning.Source);
        Assert.Equal(AnalysisDiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("net10.0", warning.TargetFramework);
        Assert.Equal("linux-x64", warning.RuntimeIdentifier);
        Assert.Equal("(1,10)", warning.Location);
    }

    [Fact]
    public void AnalyzeCompilation_WithCompilationError_ReturnsIncompleteWithoutUsageEvidence()
    {
        PortableExecutableReference dependency =
            CreateDependencyReference("Error.Dependency");
        CSharpCompilation compilation = CreateCompilation(
            "public sealed class Consumer { public MissingType Value { get; } }",
            dependency);

        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework() with
            {
                RuntimeIdentifier = "linux-x64"
            },
            compilation,
            referencedProjectPaths: [],
            hasUnresolvedProjectReferences: false,
            knownDiagnostics: [],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.Contains(
            result.Diagnostics,
            diagnostic =>
                diagnostic.Source == "Compiler" &&
                diagnostic.Id == "CS0246" &&
                diagnostic.Severity == AnalysisDiagnosticSeverity.Error &&
                diagnostic.TargetFramework == null &&
                diagnostic.RuntimeIdentifier == null &&
                diagnostic.Location == "(1,39)");
        Assert.All(result.Assemblies, assembly => Assert.Null(assembly.IsUsed));
    }

    [Fact]
    public void AnalyzeCompilation_WithWorkspaceDiagnostic_RetainsPositiveEvidenceOnly()
    {
        PortableExecutableReference usedReference =
            CreateDependencyReference("Positive.Dependency");
        PortableExecutableReference unusedReference =
            CreateDependencyReference("Unknown.Dependency");
        CSharpCompilation compilation = CreateCompilation(
            "public static class Consumer { public static Positive.Dependency.Marker Create() => new(); }",
            usedReference,
            unusedReference);
        var workspaceDiagnostic = new AnalysisDiagnostic(
            Source: "MSBuildWorkspace",
            Id: null,
            Severity: AnalysisDiagnosticSeverity.Warning,
            Message: "The workspace reported incomplete input.");

        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework(),
            compilation,
            referencedProjectPaths: [],
            hasUnresolvedProjectReferences: false,
            knownDiagnostics: [workspaceDiagnostic],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.True(Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "Positive.Dependency").IsUsed);
        Assert.Null(Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "Unknown.Dependency").IsUsed);
        Assert.Contains(workspaceDiagnostic, result.Diagnostics);
    }

    [Theory]
    [InlineData("NU1903", "NuGetAudit", (int)AnalysisDiagnosticSeverity.Warning, true)]
    [InlineData("NU1900", "NuGetAuditAvailability", (int)AnalysisDiagnosticSeverity.Warning, true)]
    [InlineData("NU1905", "NuGetAuditAvailability", (int)AnalysisDiagnosticSeverity.Warning, true)]
    [InlineData("NU1605", "NuGetAssets", (int)AnalysisDiagnosticSeverity.Warning, false)]
    [InlineData("NU1903", "NuGetAudit", (int)AnalysisDiagnosticSeverity.Error, false)]
    public void AnalyzeCompilation_WithAssetsDiagnostic_UsesOnlyReliableNegativeEvidence(
        string code, string source, int severity, bool expectedAuthority)
    {
        PortableExecutableReference dependency = CreateDependencyReference("Audit.Dependency");
        CSharpCompilation compilation = CreateCompilation("public sealed class Consumer { }", dependency);
        var diagnostic = new AnalysisDiagnostic(source, code,
            (AnalysisDiagnosticSeverity)severity, "A restored assets diagnostic.");

        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework(), compilation, referencedProjectPaths: [],
            hasUnresolvedProjectReferences: false, knownDiagnostics: [diagnostic],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(expectedAuthority ? AnalysisStatus.Success : AnalysisStatus.Incomplete,
            result.Status);
        Assert.Equal(expectedAuthority ? false : null,
            Assert.Single(result.Assemblies, assembly => assembly.Name == "Audit.Dependency").IsUsed);
        Assert.Contains(diagnostic, result.Diagnostics);
    }

    [Fact]
    public void AnalyzeCompilation_WithUnresolvedProjectReference_DoesNotEmitNegativeEvidence()
    {
        PortableExecutableReference unusedReference =
            CreateDependencyReference("Unresolved.Dependency");
        CSharpCompilation compilation = CreateCompilation(
            "public sealed class Consumer { }",
            unusedReference);

        FrameworkUsageAnalysis result = AssemblyUsageAnalyzer.AnalyzeCompilation(
            CreateFramework(),
            compilation,
            referencedProjectPaths: [],
            hasUnresolvedProjectReferences: true,
            knownDiagnostics: [],
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.Null(Assert.Single(
            result.Assemblies,
            assembly => assembly.Name == "Unresolved.Dependency").IsUsed);
    }

    [Fact]
    public void AnalyzeCompilation_WithCancellation_PropagatesCancellation()
    {
        CSharpCompilation compilation = CreateCompilation(
            "public sealed class Consumer { }");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            AssemblyUsageAnalyzer.AnalyzeCompilation(
                CreateFramework(),
                compilation,
                referencedProjectPaths: [],
                hasUnresolvedProjectReferences: false,
                knownDiagnostics: [],
                cancellation.Token));
    }

    private static CSharpCompilation CreateCompilation(
        string source,
        params MetadataReference[] references)
    {
        return CSharpCompilation.Create(
            "Consumer",
            [CSharpSyntaxTree.ParseText(source)],
            [_runtimeReference, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static PortableExecutableReference CreateDependencyReference(
        string assemblyName)
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(
                $"namespace {assemblyName}; public sealed class Marker {{ }}")],
            [_runtimeReference],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var assembly = new MemoryStream();
        EmitResult emitResult = compilation.Emit(assembly);

        if (!emitResult.Success)
        {
            throw new InvalidOperationException(string.Join(
                Environment.NewLine,
                emitResult.Diagnostics));
        }

        return MetadataReference.CreateFromImage(
            ImmutableArray.Create(assembly.ToArray()));
    }

    private static string GetIdentity(
        Compilation compilation,
        MetadataReference reference)
    {
        return Assert.IsAssignableFrom<IAssemblySymbol>(
            compilation.GetAssemblyOrModuleSymbol(reference)).Identity.ToString();
    }

    private static EvaluatedTargetFramework CreateFramework()
    {
        return new EvaluatedTargetFramework(
            TargetFramework: "net10.0",
            Configuration: "Debug",
            Platform: "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences: [],
            ProjectReferences: [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }
}
