using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DotnetTidy.Core.Tests.Analysis.Roslyn;

public sealed class RuntimeUsageAnalyzerTests
{
    [Fact]
    public void Analyze_RecordsHighConfidenceLiteralRuntimeAndNativeLoads()
    {
        const string Source = """
            using System.Reflection;
            using System.Runtime.InteropServices;
            using System.Runtime.Loader;

            public static class Consumer
            {
                [DllImport("native")]
                private static extern void EntryPoint();

                public static void Load()
                {
                    NativeLibrary.Load("native");
                    Assembly.Load("managed");
                    AssemblyLoadContext.Default.LoadFromAssemblyPath("managed.dll");
                }
            }
            """;

        CSharpCompilation compilation = CSharpCompilation.Create(
            "RuntimeUsage",
            [CSharpSyntaxTree.ParseText(Source, cancellationToken: TestContext.Current.CancellationToken)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
             MetadataReference.CreateFromFile(typeof(DllImportAttribute).Assembly.Location),
             MetadataReference.CreateFromFile(typeof(AssemblyLoadContext).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var evidence = RuntimeUsageAnalyzer.Analyze(
            compilation,
            TestContext.Current.CancellationToken);

        Assert.Contains(evidence, item => item.Kind == RuntimeUsageKind.PInvoke && item.Name == "native");
        Assert.Contains(evidence, item => item.Kind == RuntimeUsageKind.NativeLibraryLoad && item.Name == "native");
        Assert.Contains(evidence, item => item.Kind == RuntimeUsageKind.AssemblyLoad && item.Name == "managed");
        Assert.Contains(evidence, item => item.Kind == RuntimeUsageKind.AssemblyLoad && item.Name == "managed.dll");
    }

    [Fact]
    public void Analyze_IgnoresNonLiteralLoadNames()
    {
        const string Source = """
            using System.Reflection;
            public static class Consumer
            {
                public static void Load(string name) => Assembly.Load(name);
            }
            """;
        CSharpCompilation compilation = CSharpCompilation.Create(
            "RuntimeUsage",
            [CSharpSyntaxTree.ParseText(Source, cancellationToken: TestContext.Current.CancellationToken)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
             MetadataReference.CreateFromFile(typeof(Assembly).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        RuntimeUsageEvidence evidence = Assert.Single(RuntimeUsageAnalyzer.Analyze(
            compilation,
            TestContext.Current.CancellationToken));
        Assert.Equal(RuntimeUsageKind.AssemblyLoad, evidence.Kind);
        Assert.Null(evidence.Name);
    }
}
