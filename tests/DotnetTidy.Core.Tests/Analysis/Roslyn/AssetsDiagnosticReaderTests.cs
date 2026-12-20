using DotnetTidy.Core.Analysis.Roslyn;

namespace DotnetTidy.Core.Tests.Analysis.Roslyn;

public sealed class AssetsDiagnosticReaderTests
{
    [Theory]
    [InlineData("NU1901", "NuGetAudit")]
    [InlineData("NU1902", "NuGetAudit")]
    [InlineData("NU1903", "NuGetAudit")]
    [InlineData("NU1904", "NuGetAudit")]
    [InlineData("NU1900", "NuGetAuditAvailability")]
    [InlineData("NU1905", "NuGetAuditAvailability")]
    [InlineData("NU1605", "NuGetAssets")]
    [InlineData("NU1999", "NuGetAssets")]
    public void ClassifySource_SeparatesVulnerabilitiesAvailabilityAndOtherDiagnostics(
        string code, string expected)
    {
        Assert.Equal(expected, AssetsDiagnosticReader.ClassifySource(code));
    }
}
