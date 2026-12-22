using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class TestAssemblyCompiler
{
    internal static byte[] Compile(string name, string[] sources, byte[]? helper = null)
    {
        string[] paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        List<MetadataReference> references = [.. paths
            .Append(typeof(IIncrementalGenerator).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))];
        if (helper is not null)
        {
            references.Add(MetadataReference.CreateFromImage(helper));
        }

        var compilation = CSharpCompilation.Create(name,
            sources.Select(source => CSharpSyntaxTree.ParseText(source)),
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        var result = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }
}
