namespace DotnetTidy.IntegrationTests.Infrastructure;

internal sealed class TemporaryDirectory : IDisposable
{
    private const int DeleteAttemptCount = 5;
    private static readonly TimeSpan _deleteRetryDelay =
        TimeSpan.FromMilliseconds(100);

    private readonly string _temporaryRoot;
    private bool _disposed;

    public TemporaryDirectory()
    {
        _temporaryRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "DotnetTidy.IntegrationTests"));

        Path = System.IO.Path.Combine(
            _temporaryRoot,
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path);
    }

    public string Path
    {
        get;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        string fullPath = System.IO.Path.GetFullPath(Path);
        string relativePath = System.IO.Path.GetRelativePath(
            _temporaryRoot,
            fullPath);

        if (relativePath.StartsWith("..", StringComparison.Ordinal) ||
            System.IO.Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException(
                $"Refusing to delete temporary path outside '{_temporaryRoot}'.");
        }

        for (int attempt = 1; attempt <= DeleteAttemptCount; attempt++)
        {
            try
            {
                if (Directory.Exists(fullPath))
                {
                    Directory.Delete(fullPath, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < DeleteAttemptCount)
            {
                Thread.Sleep(_deleteRetryDelay);
            }
            catch (UnauthorizedAccessException)
                when (attempt < DeleteAttemptCount)
            {
                Thread.Sleep(_deleteRetryDelay);
            }
        }
    }
}
