using System.Collections.Frozen;
using System.Security.Cryptography;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Analysis;

// A bounded consistency check, not an atomic snapshot. Discovery contributes paths only.
internal sealed class RestoreEvidence
{
    private readonly Dictionary<string, string> _hashes = new(PathUtilities.Comparer);
    public IReadOnlyDictionary<string, string> Complete(string assetsPath, string digest, CancellationToken ct)
    {
        if (!_hashes.TryGetValue(assetsPath, out var observed) || observed != digest)
        {
            throw new InvalidDataException("Validated assets differ from the captured restore snapshot.");
        }
        CheckStable(ct);
        ct.ThrowIfCancellationRequested();
        return _hashes.ToFrozenDictionary(PathUtilities.Comparer);
    }

    public static HashSet<string> Paths(EvaluatedProject project)
    {
        HashSet<string> paths = new(PathUtilities.Comparer) { project.Path };
        foreach (var framework in project.TargetFrameworks)
        {
            var inputs = framework.Inputs ?? throw new InvalidDataException("Missing compilation inputs.");
            paths.Add(framework.AssetsFilePath);
            string prefix = Path.Combine(inputs.ExtensionsDirectory, Path.GetFileName(project.Path));
            paths.Add(prefix + ".nuget.g.props");
            paths.Add(prefix + ".nuget.g.targets");
            paths.UnionWith(framework.ImportedFiles ?? []);
            paths.UnionWith(inputs.Sources);
        }
        paths.UnionWith(project.OuterBuild?.ImportedFiles ?? []);
        return paths;
    }

    public void Begin(IEnumerable<string> paths, CancellationToken ct)
    {
        foreach (string path in paths.Distinct(PathUtilities.Comparer).Order(StringComparer.Ordinal))
        {
            _hashes.Add(path, Fingerprint(path, ct));
        }
    }

    private static string Fingerprint(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        using var algorithm = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            algorithm.AppendData(buffer[..count]);
        }
        return Convert.ToHexString(algorithm.GetHashAndReset());
    }

    public void CheckStable(CancellationToken ct)
    {
        foreach (var (path, hash) in _hashes)
        {
            if (Fingerprint(path, ct) != hash)
            {
                throw new InvalidDataException($"Restore artifact or input '{path}' changed during analysis. Restore this context and retry.");
            }
        }
    }
}
