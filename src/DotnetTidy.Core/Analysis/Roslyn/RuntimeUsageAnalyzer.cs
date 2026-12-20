using DotnetTidy.Core.Domain.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace DotnetTidy.Core.Analysis.Roslyn;

internal static class RuntimeUsageAnalyzer
{
    public static IReadOnlyList<RuntimeUsageEvidence> Analyze(
        Compilation compilation,
        CancellationToken ct = default)
    {
        List<RuntimeUsageEvidence> evidence = [];

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            SemanticModel model = compilation.GetSemanticModel(tree);
            SyntaxNode root = tree.GetRoot(ct);

            foreach (AttributeSyntax attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                string? attributeName = model.GetTypeInfo(attribute, ct).Type?.ToDisplayString();
                if (attributeName is not ("System.Runtime.InteropServices.DllImportAttribute" or
                    "System.Runtime.InteropServices.LibraryImportAttribute"))
                {
                    continue;
                }

                string? name = GetLiteralArgument(attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
                evidence.Add(new RuntimeUsageEvidence(
                    RuntimeUsageKind.PInvoke,
                    name,
                    tree.FilePath,
                    name is null
                        ? $"{attributeName} specifies a non-literal native library name."
                        : $"{attributeName} specifies native library '{name}'."));
            }

            foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                IMethodSymbol? method = model.GetSymbolInfo(invocation, ct).Symbol as IMethodSymbol;
                if (method is null)
                {
                    continue;
                }

                RuntimeUsageKind? kind = method.ContainingType.ToDisplayString() switch
                {
                    "System.Runtime.InteropServices.NativeLibrary" when method.Name is "Load" or "TryLoad" =>
                        GetNativeLoadKind(method),
                    "System.Reflection.Assembly" when method.Name == "Load" => RuntimeUsageKind.AssemblyLoad,
                    "System.Reflection.Assembly" when method.Name is "LoadFile" or "LoadFrom" or "UnsafeLoadFrom" => RuntimeUsageKind.AssemblyPath,
                    "System.Runtime.Loader.AssemblyLoadContext" when method.Name == "LoadFromAssemblyName" => RuntimeUsageKind.AssemblyLoad,
                    "System.Runtime.Loader.AssemblyLoadContext" when method.Name == "LoadFromAssemblyPath" => RuntimeUsageKind.AssemblyPath,
                    _ => null
                };

                if (kind is not null && method.Parameters.Length > 0 &&
                    (method.Parameters[0].Type.SpecialType == SpecialType.System_String ||
                     method.Parameters[0].Type.ToDisplayString() == "System.Reflection.AssemblyName") &&
                    model.GetOperation(invocation, ct) is IInvocationOperation operation)
                {
                    var argument = operation.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == 0);
                    string? name = GetLiteralArgument(argument?.Value.Syntax as ExpressionSyntax);
                    string api = $"{method.ContainingType.Name}.{method.Name}";
                    if (kind == RuntimeUsageKind.AssemblyAwareNativeLibraryLoad)
                    {
                        api += " (assembly-aware)";
                    }

                    evidence.Add(new RuntimeUsageEvidence(
                        kind.Value,
                        name,
                        tree.FilePath,
                        name is null
                            ? $"{api} uses a non-literal load name."
                            : $"{api} requests '{name}'."));
                }
            }
        }

        return [.. evidence
            .Distinct()
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.SourcePath, StringComparer.OrdinalIgnoreCase)];
    }

    private static RuntimeUsageKind? GetNativeLoadKind(IMethodSymbol method)
    {
        var parameters = method.Parameters;
        if (method.Name == "TryLoad")
        {
            if (parameters is not [.., { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_IntPtr }])
            {
                return null;
            }

            parameters = parameters.RemoveAt(parameters.Length - 1);
        }

        return parameters switch
        {
            [{ Type.SpecialType: SpecialType.System_String }] => RuntimeUsageKind.NativeLibraryLoad,
            [{ Type.SpecialType: SpecialType.System_String }, var assembly, var searchPath]
                when assembly.Type.ToDisplayString() == "System.Reflection.Assembly" &&
                     searchPath.Type.ToDisplayString() == "System.Runtime.InteropServices.DllImportSearchPath?"
                => RuntimeUsageKind.AssemblyAwareNativeLibraryLoad,
            _ => null
        };
    }

    private static string? GetLiteralArgument(ExpressionSyntax? expression)
    {
        return expression is LiteralExpressionSyntax literal &&
               literal.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText
            : null;
    }
}
