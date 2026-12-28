namespace DotnetTidy.IntegrationTests.Infrastructure;

public sealed class SdkTempPathTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveDirectory_PreservesNestedPathUnderPhysicalRoot(bool useLink)
    {
        using TemporaryDirectory workspace = new();
        string physical = Path.Combine(workspace.Path, "physical");
        string nested = Directory.CreateDirectory(Path.Combine(physical, "folders", "temp")).FullName;
        string root = physical;
        if (useLink)
        {
            root = Path.Combine(workspace.Path, "alias");
            try
            {
                Directory.CreateSymbolicLink(root, physical);
            }
            catch (Exception exception) when (OperatingSystem.IsWindows() &&
                (exception is UnauthorizedAccessException || exception.HResult == unchecked((int)0x80070522)))
            {
                Assert.Skip("Creating directory links requires Windows Developer Mode or symlink privileges.");
            }
        }

        DirectoryInfo temp = new(Path.Combine(root, "folders", "temp") + Path.DirectorySeparatorChar);
        Assert.Equal(nested, SdkTempPath.ResolveDirectory(temp));
    }
}
