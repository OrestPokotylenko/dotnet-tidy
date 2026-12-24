using System.Collections.Frozen;
using System.Text;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Exclusions;

namespace DotnetTidy.Core.Exclusions;

internal sealed class TidyIgnorePolicy
{
    private const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);
    private readonly List<TidyIgnoreRule> _rules = [];

    private TidyIgnorePolicy(string? sourcePath)
    {
        SourcePath = sourcePath;
    }

    private string? SourcePath
    {
        get;
    }

    public AnalysisDiagnostic? Error
    {
        get;
        private init;
    }

    public static async Task<TidyIgnorePolicy> LoadAsync(string targetPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = Path.Combine(Path.GetDirectoryName(targetPath)!, ".tidyignore");
        try
        {
            // Inspect the entry before following links. A missing target on open
            // (including a file removed after inspection) is a configuration error.
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return new TidyIgnorePolicy(null);
            }

            if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                return Invalid(path, "Expected a regular configuration file.");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous);
            return await ReadAsync(path, stream, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Invalid(path, $"Cannot read configuration. {ex.Message}");
        }
    }

    internal static async Task<TidyIgnorePolicy> ReadAsync(string path, Stream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanSeek)
        {
            return Invalid(path, "Expected a seekable configuration file.");
        }

        long length = stream.Length;
        // Probe one byte beyond the limit even when the reported length is zero.
        byte[] bytes = new byte[MaxBytes + 1];
        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (count > MaxBytes || length > MaxBytes)
        {
            return Invalid(path, $"Configuration exceeds the {MaxBytes} byte limit.");
        }

        if (count != length || stream.Length != length)
        {
            return Invalid(path, "Configuration length changed or the read was incomplete.");
        }

        int start = bytes.AsSpan(0, count).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        try
        {
            return Parse(path, _strictUtf8.GetString(bytes.AsSpan(start, count - start)), ct);
        }
        catch (DecoderFallbackException ex)
        {
            // UTF-8 continuation bytes cannot contain CR or LF.
            int line = 1;
            for (int i = start; i < start + ex.Index; i++)
            {
                if (bytes[i] == '\r' || (bytes[i] == '\n' && (i == start || bytes[i - 1] != '\r')))
                {
                    line++;
                }
            }

            return Invalid(path, $"Line {line}: expected UTF-8 text.");
        }
    }

    private static TidyIgnorePolicy Invalid(string path, string message) =>
        new(path)
        {
            Error = new AnalysisDiagnostic("TidyIgnore", "DTA6001", AnalysisDiagnosticSeverity.Error,
                message, Location: path)
        };

    internal static TidyIgnorePolicy Parse(string path, string text, CancellationToken ct)
    {
        var policy = new TidyIgnorePolicy(path);
        using var reader = new StringReader(text);
        int line = 0;
        while (reader.ReadLine() is { } raw)
        {
            ct.ThrowIfCancellationRequested();
            line++;
            string pattern = raw.Trim();
            if (pattern.Length == 0 || pattern[0] == '#')
            {
                continue;
            }

            int start = pattern[0] == '!' ? 1 : 0;
            if (start == pattern.Length)
            {
                return Invalid(path, $"Line {line}: expected a pattern after '!'.");
            }

            foreach (char value in pattern.AsSpan(start))
            {
                if (!char.IsAsciiLetterOrDigit(value) && value is not ('.' or '_' or '-' or '*' or '?'))
                {
                    return Invalid(path, $"Line {line}: use only ASCII letters, digits, '.', '_', '-', '*' and '?' after optional '!'.");
                }
            }

            policy._rules.Add(new TidyIgnoreRule(pattern, line));
        }

        return policy;
    }

    public DependencyExclusionResult Evaluate(IEnumerable<ProjectAnalysisResult> projects, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (SourcePath is null)
        {
            return DependencyExclusionResult.Empty;
        }

        var matches = new Dictionary<string, TidyIgnoreRule>(StringComparer.OrdinalIgnoreCase);
        if (_rules.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectAnalysisResult project in projects)
            {
                if (project.Classification is not { } analysis)
                {
                    continue;
                }

                foreach (var declaration in analysis.Declarations)
                {
                    EvaluateId(declaration.Identity.Type, declaration.Id);
                }

                // Resolved transitive packages may have no declaration.
                foreach (var context in analysis.Contexts)
                {
                    EvaluateId(context.Type, context.Id);
                }
            }

            void EvaluateId(DependencyType type, string id)
            {
                if (type != DependencyType.Package || !seen.Add(id))
                {
                    return;
                }

                for (int i = _rules.Count - 1; i >= 0; i--)
                {
                    ct.ThrowIfCancellationRequested();
                    TidyIgnoreRule rule = _rules[i];
                    if (Matches(rule.Pattern.AsSpan(rule.IsExclusion ? 0 : 1), id))
                    {
                        matches.Add(id, rule);
                        return;
                    }
                }
            }
        }

        return new DependencyExclusionResult(SourcePath, Error is null, _rules.Count,
            matches.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    internal static bool Matches(ReadOnlySpan<char> pattern, ReadOnlySpan<char> id)
    {
        if (!pattern.ContainsAny('*', '?'))
        {
            return pattern.Equals(id, StringComparison.OrdinalIgnoreCase);
        }

        int p = 0;
        int i = 0;
        int star = -1;
        int retry = 0;
        while (i < id.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                retry = i;
            }
            else if (p < pattern.Length && (pattern[p] == '?' ||
                pattern.Slice(p, 1).Equals(id.Slice(i, 1), StringComparison.OrdinalIgnoreCase)))
            {
                p++;
                i++;
            }
            else if (star >= 0)
            {
                // Extend only the most recent star. Earlier stars never need revisiting.
                p = star + 1;
                i = ++retry;
            }
            else
            {
                return false;
            }
        }

        return pattern[p..].TrimStart('*').IsEmpty;
    }
}
