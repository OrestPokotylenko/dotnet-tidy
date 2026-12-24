using System.Globalization;
using DotnetTidy.Core.Exclusions;

namespace DotnetTidy.Core.Tests.Exclusions;

public sealed class TidyIgnorePolicyTests
{
    [Theory]
    [InlineData("Company.ID", "company.id", true)]
    [InlineData("Company.ID", "company.id.extra", false)]
    [InlineData("Company.*", "Other.Company.ID", false)]
    [InlineData("Company.*", "Company.A.B", true)]
    [InlineData("a***b", "AB", true)]
    [InlineData("*?I?", "pid", true)]
    [InlineData("*?I?", "id", false)]
    [InlineData("A?B", "A12B", false)]
    [InlineData("a*b*c", "aabbCc", true)]
    [InlineData("a*b*c", "aaacbb", false)]
    [InlineData("*", "Any", true)]
    public void Match_IsAnchoredAndOrdinal(string pattern, string id, bool expected)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(expected, TidyIgnorePolicy.Matches(pattern, id));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void RepeatedStarsAndNearMatches_DoNotBranchExponentially()
    {
        string pattern = string.Concat(Enumerable.Repeat("*a", 500)) + "b";
        Assert.False(TidyIgnorePolicy.Matches(pattern, new string('a', 10000)));
    }

    [Theory]
    [InlineData("!")]
    [InlineData("!!Company")]
    [InlineData("Company # comment")]
    [InlineData("! Company")]
    [InlineData("Company/Child")]
    [InlineData(@"Company\*")]
    [InlineData("Comp[any]")]
    [InlineData("Café")]
    public void Parse_InvalidRuleDiscardsEarlierRules(string rule)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var policy = TidyIgnorePolicy.Parse("test", "*\r\n# comment\r" + rule, ct);
        Assert.Contains("Line 3", policy.Error!.Message);
        Assert.Equal("test", policy.Error.Location);
        var result = policy.Evaluate([], ct);
        Assert.False(result.IsValid);
        Assert.Equal(0, result.RuleCount);
    }

    [Fact]
    public async Task Load_DistinguishesAbsentEmptyValidMalformedAndInaccessible()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory().FullName;
        string target = Path.Combine(root, "App.csproj");
        string path = Path.Combine(root, ".tidyignore");
        try
        {
            var absent = (await TidyIgnorePolicy.LoadAsync(target, ct)).Evaluate([], ct);
            Assert.True(absent.IsValid);
            Assert.Null(absent.SourcePath);
            await File.WriteAllTextAsync(path, "", ct);
            var empty = (await TidyIgnorePolicy.LoadAsync(target, ct)).Evaluate([], ct);
            Assert.True(empty.IsValid);
            Assert.Equal(path, empty.SourcePath);
            Assert.Equal(0, empty.RuleCount);
            await File.WriteAllTextAsync(path, "  # comment\r\n \r  A_B-1.* \n!Foo", System.Text.Encoding.UTF8, ct);
            Assert.Equal(2, (await TidyIgnorePolicy.LoadAsync(target, ct)).Evaluate([], ct).RuleCount);
            await File.WriteAllBytesAsync(path, new byte[] { 0xEF, 0xBB, 0xBF, 42, 13, 10, 0xC3 }, ct);
            var malformed = await TidyIgnorePolicy.LoadAsync(target, ct);
            Assert.False(malformed.Evaluate([], ct).IsValid);
            Assert.Contains("Line 2", malformed.Error!.Message);
            File.Delete(path);
            Directory.CreateDirectory(path);
            Assert.False((await TidyIgnorePolicy.LoadAsync(target, ct)).Evaluate([], ct).IsValid);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_SymbolicLinkRequiresReadableDestination()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("DotnetTidy.Ignore-").FullName;
        string target = Path.Combine(root, "App.csproj");
        string path = Path.Combine(root, ".tidyignore");
        string destination = Path.Combine(root, "rules.txt");
        try
        {
            await File.WriteAllTextAsync(destination, "Company.*", ct);
            try
            {
                File.CreateSymbolicLink(path, "rules.txt");
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() &&
                (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070522)))
            {
                Assert.Skip($"Windows denied symbolic link creation: {ex.Message}");
            }

            var linked = (await TidyIgnorePolicy.LoadAsync(target, ct)).Evaluate([], ct);
            Assert.True(linked.IsValid);
            Assert.Equal(path, linked.SourcePath);
            Assert.Equal(1, linked.RuleCount);

            File.Delete(destination);
            var dangling = await TidyIgnorePolicy.LoadAsync(target, ct);
            Assert.Equal("DTA6001", dangling.Error?.Id);
            Assert.Equal(path, dangling.Error?.Location);
            Assert.False(dangling.Evaluate([], ct).IsValid);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Load_ExclusiveLockIsInvalid()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("DotnetTidy.Ignore-").FullName;
        try
        {
            string path = Path.Combine(root, ".tidyignore");
            using var locked = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var policy = await TidyIgnorePolicy.LoadAsync(Path.Combine(root, "App.csproj"), ct);
            Assert.Equal("DTA6001", policy.Error?.Id);
            Assert.False(policy.Evaluate([], ct).IsValid);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(65536, false, true)]
    [InlineData(65537, false, false)]
    [InlineData(65536, true, true)]
    [InlineData(65537, true, false)]
    public async Task Load_ByteLimitIncludesBomAndComments(int size, bool bom, bool valid)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("DotnetTidy.Ignore-").FullName;
        try
        {
            string path = Path.Combine(root, ".tidyignore");
            string text = "*\n#".PadRight(size - (bom ? 3 : 0), 'x');
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(bom), ct);
            Assert.Equal(size, new FileInfo(path).Length);
            var policy = await TidyIgnorePolicy.LoadAsync(Path.Combine(root, "App.csproj"), ct);
            var result = policy.Evaluate([], ct);
            Assert.Equal(valid, result.IsValid);
            Assert.Equal(valid ? 1 : 0, result.RuleCount);
            if (!valid)
            {
                Assert.Equal("DTA6001", policy.Error?.Id);
                Assert.Contains("65536", policy.Error!.Message);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Read_RejectsShortReadsAndStopsAfterOneExtraByte()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var truncated = new ReportedLengthStream("*"u8.ToArray(), 3);
        var shortRead = await TidyIgnorePolicy.ReadAsync(".tidyignore", truncated, ct);
        Assert.False(shortRead.Evaluate([], ct).IsValid);
        Assert.Contains("incomplete", shortRead.Error!.Message);

        using var oversized = new ReportedLengthStream(new byte[70000], 0);
        var overflow = await TidyIgnorePolicy.ReadAsync(".tidyignore", oversized, ct);
        Assert.Equal(65537, oversized.Position);
        Assert.Contains("65536", overflow.Error!.Message);
        Assert.False(overflow.Evaluate([], ct).IsValid);
    }

    private sealed class ReportedLengthStream(byte[] content, long length) : MemoryStream(content)
    {
        public override long Length => length;
    }

    [Fact]
    public async Task Load_PropagatesCancellation()
    {
        using CancellationTokenSource source = new();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TidyIgnorePolicy.LoadAsync("App.csproj", source.Token));
    }
}
