using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using Microsoft.Build.Execution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotnetTidy.Core.Analysis;

// Take the SDK's non-design-time compiler inputs before loading the design-time workspace.
// Compile runs with SkipCompilerExecution and BuildProjectReferences=false, without Restore.
internal sealed class CompilerEvidence(CSharpCommandLineArguments args, Dictionary<string, SourceText> sources,
    HashSet<string> metadata, HashSet<string> projects)
{
    public static async Task<CompilerEvidence> ReadAsync(string path, EvaluatedTargetFramework framework, CancellationToken ct)
    {
        var result = await ResolvedAssemblyReferenceReader.ExecuteResolveReferencesAsync(path, framework, ct,
            compilerArguments: true).ConfigureAwait(false);
        if (result.OverallResult != BuildResultCode.Success || result.ProjectStateAfterBuild is not { } state)
        {
            throw new NotSupportedException($"SDK compiler inputs unavailable for '{path}'.");
        }

        string directory = Path.GetDirectoryName(path)!;
        var args = CSharpCommandLineParser.Default.Parse(state.GetItems("CscCommandLineArgs").Select(item => item.EvaluatedInclude),
            directory, null);
        if (args.Errors.Any(error => error.Severity == DiagnosticSeverity.Error) || args.SourceFiles.Length == 0)
        {
            throw new NotSupportedException($"SDK compiler arguments unavailable for '{path}'.");
        }
        if (args.MetadataReferences.Any(item => !item.Properties.Aliases.IsDefaultOrEmpty || item.Properties.EmbedInteropTypes) ||
            args.MetadataReferences.Select(item => item.Reference).Distinct(PathUtilities.Comparer).Count() != args.MetadataReferences.Length)
        {
            throw new NotSupportedException($"Unverified reference aliases, embedded interop or duplicate references for '{path}'.");
        }

        // Project arguments may name reference assemblies under obj. Verify their
        // actual compiler paths before comparing the producers with workspace edges.
        var arguments = args.MetadataReferences.Select(item => PathUtilities.Normalize(item.Reference, directory))
            .ToHashSet(PathUtilities.Comparer);
        var metadata = new HashSet<string>(PathUtilities.Comparer);
        var projects = new HashSet<string>(PathUtilities.Comparer);
        foreach (var reference in state.GetItems("ReferencePathWithRefAssemblies"))
        {
            string file = reference.GetMetadataValue("FullPath");
            if (!arguments.Remove(file))
            {
                throw new NotSupportedException($"Unverified SDK compiler reference '{file}'.");
            }
            if (reference.GetMetadataValue("ReferenceSourceTarget") == "ProjectReference")
            {
                string producer = reference.GetMetadataValue("MSBuildSourceProjectFile");
                if (string.IsNullOrEmpty(producer) || !projects.Add(PathUtilities.Normalize(producer, directory)))
                {
                    throw new NotSupportedException($"Unverified project reference producer for '{file}'.");
                }
            }
            else
            {
                metadata.Add(file);
            }
        }
        if (arguments.Count != 0)
        {
            throw new NotSupportedException($"Unexpected SDK compiler reference '{arguments.First()}'.");
        }

        string sdk = MSBuildInitializer.Instance!.MSBuildPath;
        string targets = Path.Combine(sdk, "Sdks", "Microsoft.NET.Sdk", "targets");
        var generated = new Dictionary<string, string>(PathUtilities.Comparer);
        void Register(string property, string target)
        {
            string value = state.GetPropertyValue(property);
            if (value.Length != 0)
            {
                if (!generated.TryAdd(PathUtilities.Normalize(value, directory), target))
                {
                    throw new NotSupportedException($"Ambiguous generated source path '{value}'.");
                }
            }
        }

        Register("GeneratedAssemblyInfoFile", Path.Combine(targets, "Microsoft.NET.GenerateAssemblyInfo.targets"));
        Register("GeneratedGlobalUsingsFile", Path.Combine(targets, "Microsoft.NET.GenerateGlobalUsings.targets"));
        Register("TargetFrameworkMonikerAssemblyAttributesPath", Path.Combine(sdk, "Microsoft.Common.CurrentVersion.targets"));
        var evaluated = framework.Inputs!.Sources.ToHashSet(PathUtilities.Comparer);
        Dictionary<string, SourceText> sources = new(PathUtilities.Comparer);
        foreach (var item in state.GetItems("Compile"))
        {
            ct.ThrowIfCancellationRequested();
            string file = item.GetMetadataValue("FullPath");
            if (!evaluated.Remove(file) && (!generated.TryGetValue(file, out string? target) ||
                !PathUtilities.Comparer.Equals(item.GetMetadataValue("DefiningProjectFullPath"), target)))
            {
                throw new NotSupportedException($"Unverified SDK compilation input '{file}'.");
            }
            using var stream = File.OpenRead(file);
            if (!sources.TryAdd(file, SourceText.From(stream, args.Encoding)))
            {
                throw new NotSupportedException($"Duplicate SDK compilation input '{file}'.");
            }
        }

        if (evaluated.Count != 0 || sources.Count != args.SourceFiles.Length ||
            !sources.Keys.ToHashSet(PathUtilities.Comparer).SetEquals(args.SourceFiles.Select(item => PathUtilities.Normalize(item.Path, directory))))
        {
            string files = string.Join(", ", args.SourceFiles.Select(item => item.Path));
            throw new NotSupportedException($"SDK source inputs differ from evaluation for '{path}'. Compiler files: {files}.");
        }
        return new(args, sources, metadata, projects);
    }

    public void Check(string path, EvaluatedTargetFramework framework, Project project, Compilation compilation, CancellationToken ct)
    {
        if (!PathUtilities.Comparer.Equals(project.FilePath, path) ||
            !PathUtilities.Comparer.Equals(framework.TargetPath, project.OutputFilePath) ||
            project.ParseOptions is not CSharpParseOptions options || compilation.Options is not CSharpCompilationOptions actual)
        {
            throw new NotSupportedException($"Compilation identity differs for '{path}'.");
        }
        var expected = args.CompilationOptions;
        if (!args.ParseOptions.PreprocessorSymbolNames.ToHashSet(StringComparer.Ordinal).SetEquals(options.PreprocessorSymbolNames))
        {
            throw new NotSupportedException($"Compilation definitions differ from SDK compiler inputs for '{path}'.");
        }
        if (options.LanguageVersion != args.ParseOptions.LanguageVersion ||
            actual.AllowUnsafe != expected.AllowUnsafe || actual.CheckOverflow != expected.CheckOverflow ||
            actual.NullableContextOptions != expected.NullableContextOptions || actual.Platform != expected.Platform ||
            actual.OutputKind != expected.OutputKind || !actual.Usings.SequenceEqual(expected.Usings))
        {
            throw new NotSupportedException($"Compiler options differ for '{path}'.");
        }

        if (!metadata.SetEquals(compilation.References.OfType<PortableExecutableReference>().Select(item => item.FilePath ?? "")) ||
            !projects.SetEquals(project.ProjectReferences.Select(item => project.Solution.GetProject(item.ProjectId)?.FilePath ?? "")))
        {
            throw new NotSupportedException($"Compiler references differ from SDK inputs for '{path}'.");
        }

        var remaining = sources.Keys.ToHashSet(PathUtilities.Comparer);
        foreach (var tree in compilation.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();
            if (!remaining.Remove(tree.FilePath))
            {
                throw new NotSupportedException($"Unverified compilation input '{tree.FilePath}'.");
            }
            if (!sources[tree.FilePath].ContentEquals(tree.GetText(ct)))
            {
                throw new NotSupportedException($"Compilation source content differs for '{tree.FilePath}'.");
            }
        }
        if (remaining.Count != 0)
        {
            throw new NotSupportedException($"Missing compilation input '{remaining.First()}'.");
        }
    }
}
