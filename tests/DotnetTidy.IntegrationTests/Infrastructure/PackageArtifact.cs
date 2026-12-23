namespace DotnetTidy.IntegrationTests.Infrastructure;

// Store only the finished package. Each consumer restores its own copy into its own cache.
internal sealed class PackageArtifact(Func<TemporaryDotnetWorkspace, Task> build)
{
    private readonly Lazy<Task<(string Name, byte[] Contents)>> _package = new(async () =>
    {
        using TemporaryDotnetWorkspace producer = new();
        await build(producer);
        string path = Directory.EnumerateFiles(producer.FeedPath, "*.nupkg").Single();
        byte[] contents = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        return (Path.GetFileName(path), contents);
    });

    internal async Task CopyToAsync(TemporaryDotnetWorkspace consumer)
    {
        (string name, byte[] contents) = await _package.Value;
        await File.WriteAllBytesAsync(
            Path.Combine(consumer.FeedPath, name), contents, TestContext.Current.CancellationToken);
    }
}
