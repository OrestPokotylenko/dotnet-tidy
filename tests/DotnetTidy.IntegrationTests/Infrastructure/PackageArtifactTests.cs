namespace DotnetTidy.IntegrationTests.Infrastructure;

public sealed class PackageArtifactTests
{
    [Fact]
    public async Task CopyToAsync_ConcurrentFirstConsumersShareOnlyTheFinishedPackage()
    {
        using TemporaryDotnetWorkspace first = new();
        using TemporaryDotnetWorkspace second = new();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int builds = 0;
        string? producer = null;
        PackageArtifact artifact = new(async workspace =>
        {
            Interlocked.Increment(ref builds);
            producer = workspace.RootPath;
            await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(workspace.FeedPath, "Example.nupkg"), "finished",
                TestContext.Current.CancellationToken);
        });

        Task a = artifact.CopyToAsync(first);
        Task b = artifact.CopyToAsync(second);
        release.SetResult();
        await Task.WhenAll(a, b);

        Assert.Equal(1, builds);
        Assert.NotNull(producer);
        Assert.False(Directory.Exists(producer));
        string copy = Assert.Single(Directory.GetFiles(first.FeedPath));
        Assert.Equal("finished", await File.ReadAllTextAsync(copy, TestContext.Current.CancellationToken));
        File.Delete(copy);
        Assert.Equal("finished", await File.ReadAllTextAsync(
            Assert.Single(Directory.GetFiles(second.FeedPath)), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CopyToAsync_BuildsOnceAndKeepsConsumerFilesIndependent()
    {
        const string Name = "Example.1.0.0.nupkg";
        byte[] expected = [1, 2, 3];
        List<string> producers = [];
        PackageArtifact artifact = new(workspace =>
        {
            producers.Add(workspace.RootPath);
            return File.WriteAllBytesAsync(
                Path.Combine(workspace.FeedPath, Name), expected, TestContext.Current.CancellationToken);
        });

        using TemporaryDotnetWorkspace first = new();
        using TemporaryDotnetWorkspace second = new();
        Assert.Empty(producers);
        await artifact.CopyToAsync(first);
        Assert.False(Directory.Exists(Assert.Single(producers)));
        Assert.NotEqual(first.PackageCachePath, second.PackageCachePath);
        Assert.NotEqual(first.CliHomePath, second.CliHomePath);
        Assert.NotEqual(first.HttpCachePath, second.HttpCachePath);

        string firstCopy = Path.Combine(first.FeedPath, Name);
        string secondCopy = Path.Combine(second.FeedPath, Name);
        Assert.Equal(expected, await File.ReadAllBytesAsync(firstCopy, TestContext.Current.CancellationToken));
        File.Delete(firstCopy);
        await artifact.CopyToAsync(second);
        Assert.Single(producers);
        Assert.False(File.Exists(firstCopy));
        Assert.Equal(expected, await File.ReadAllBytesAsync(secondCopy, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CopyToAsync_WhenBuildIsCanceled_CleansUpWithoutPublishing()
    {
        string? producer = null;
        using var cancellation = new CancellationTokenSource();
        PackageArtifact artifact = new(workspace =>
        {
            producer = workspace.RootPath;
            File.WriteAllBytes(Path.Combine(workspace.FeedPath, "Partial.nupkg"), []);
            cancellation.Cancel();
            return Task.FromCanceled(cancellation.Token);
        });

        using TemporaryDotnetWorkspace consumer = new();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => artifact.CopyToAsync(consumer));

        Assert.NotNull(producer);
        Assert.False(Directory.Exists(producer));
        Assert.Empty(Directory.EnumerateFiles(consumer.FeedPath));
    }

    [Fact]
    public async Task CopyToAsync_WhenBuildFails_CleansUpAndNeverPublishesPartialPackage()
    {
        List<string> producers = [];
        PackageArtifact artifact = new(workspace =>
        {
            producers.Add(workspace.RootPath);
            File.WriteAllBytes(Path.Combine(workspace.FeedPath, "Partial.nupkg"), []);
            throw new InvalidOperationException("Pack failed");
        });

        using TemporaryDotnetWorkspace consumer = new();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => artifact.CopyToAsync(consumer));
            Assert.Equal("Pack failed", error.Message);
        }

        Assert.False(Directory.Exists(Assert.Single(producers)));
        Assert.Empty(Directory.EnumerateFiles(consumer.FeedPath));
    }
}
