using DotnetTidy.Core.Domain.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
                    "System.Runtime.InteropServices.NativeLibrary" when method.Name is "Load" or "TryLoad" => RuntimeUsageKind.NativeLibraryLoad,
                    "System.Reflection.Assembly" when method.Name.StartsWith("Load", StringComparison.Ordinal) => RuntimeUsageKind.AssemblyLoad,
                    "System.Runtime.Loader.AssemblyLoadContext" when method.Name.StartsWith("LoadFrom", StringComparison.Ordinal) => RuntimeUsageKind.AssemblyLoad,
                    _ => null
                };

                string? name = kind is null
                    ? null
                    : GetLiteralArgument(invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression);
                if (kind is not null)
                {
                    evidence.Add(new RuntimeUsageEvidence(
                        kind.Value,
                        name,
                        tree.FilePath,
                        name is null
                            ? $"{method.ContainingType.Name}.{method.Name} uses a non-literal load name."
                            : $"{method.ContainingType.Name}.{method.Name} loads '{name}'."));
                }
            }
        }

        return [.. evidence
            .Distinct()
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.SourcePath, StringComparer.OrdinalIgnoreCase)];
    }

    private static string? GetLiteralArgument(ExpressionSyntax? expression)
    {
        return expression is LiteralExpressionSyntax literal &&
               literal.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText
            : null;
    }
}
