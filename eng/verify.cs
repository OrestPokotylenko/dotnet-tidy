#!/usr/bin/env dotnet
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false
#:include WorkerProcess.cs
#:include TestReports.cs

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Xml.Linq;

// Run with dotnet run --file eng/verify.cs. The child modes exercise the same launcher as real tests.
string assembly = typeof(WorkerProcess).Assembly.Location;
if (args.FirstOrDefault() == "--supervise")
{
    if (args[3] == "--hold")
    {
        // Simulate supervisor death only after its worker has opened the lock file.
        _ = Task.Run(async () =>
        {
            while (!File.Exists(args[4]))
            {
                await Task.Delay(20);
            }
            Environment.Exit(23);
        });
    }
    return WorkerProcess.Supervise(args);
}
if (args.FirstOrDefault() == "--hold")
{
    using var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.None);
    Console.WriteLine("locked");
    await Task.Delay(TimeSpan.FromSeconds(45));
    return 0;
}
if (args.FirstOrDefault() == "--fail")
{
    using var delayed = Process.Start(new ProcessStartInfo("dotnet")
    {
        ArgumentList = { assembly, "--hold", args[1] },
        RedirectStandardOutput = true,
        CreateNoWindow = true
    })!;
    if (await delayed.StandardOutput.ReadLineAsync() != "locked")
    {
        throw new InvalidOperationException("Descendant failed to acquire lock.");
    }
    return 17;
}

// Check the writer itself, independently of supervisor-exit monitoring.
using (var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable))
{
    var writer = pipe.ClientSafePipeHandle;
    if (!IsInheritable(writer))
    {
        throw new InvalidOperationException("Expected an inheritable status writer before setup.");
    }
    WorkerProcess.PreventStatusInheritance(writer);
    if (IsInheritable(writer))
    {
        throw new InvalidOperationException("Worker descendants could inherit the status writer.");
    }
    Console.WriteLine($"Status writer inheritance disabled on {RuntimeInformation.RuntimeIdentifier}.");
}

foreach (string mode in new[] { "--fail", "--hold" })
{
    string root = Directory.CreateTempSubdirectory("tidy-check-").FullName;
    string path = Path.Combine(root, "locked");
    try
    {
        var info = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { assembly, mode, path },
            CreateNoWindow = true
        };
        info.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string expectedError = mode == "--fail" ? "exit code 17." : "supervisor exited unexpectedly";
        var launcher = new WorkerProcess();
        try
        {
            await launcher.RunAsync(info, "crash", timeout.Token);
            throw new InvalidDataException("Process failure was lost.");
        }
        catch (InvalidOperationException ex) when (!launcher.CleanupFailed && ex.Message.Contains(expectedError, StringComparison.Ordinal))
        {
            // Windows can finish closing the last file handle just after the job reports zero active processes.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var unlocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    break;
                }
                catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 32 && attempt < 20)
                {
                    await Task.Delay(50, timeout.Token);
                }
            }
        }
    }
    finally
    {
        Directory.Delete(root, true);
    }
}
Console.WriteLine("Worker and supervisor failures, delayed descendant and cleanup checks passed.");

const string Xml = """
    <assemblies><assembly name="a.dll" errors="0" passed="1" skipped="0" failed="0" not-run="0" total="1">
      <collection name="suite" passed="1" skipped="0" failed="0" not-run="0" total="1">
        <test type="T" method="M" name="T.M(1)" result="Pass" />
      </collection>
    </assembly></assemblies>
    """;
Case[] expected = [new("T", "M", "T.M(1)")];
TestReports.Validate(XElement.Parse(Xml), "a.dll", expected);
foreach (string attribute in new[] { "errors", "passed", "skipped", "failed", "not-run", "total" })
{
    foreach (string level in attribute == "errors" ? new[] { "assembly" } : new[] { "assembly", "collection" })
    {
        var report = XElement.Parse(Xml);
        var counter = report.Descendants(level).Single().Attribute(attribute)!;
        counter.Value = "2";
        Reject(() => TestReports.Validate(report, "a.dll", expected));
        counter.Remove();
        Reject(() => TestReports.Validate(report, "a.dll", expected));
    }
}
foreach (Action<XElement> change in new Action<XElement>[]
{
    a => a.SetAttributeValue("name", "b.dll"),
    a =>
    {
        var collection = a.Element("collection")!;
        collection.SetAttributeValue("failed", 1);
        collection.SetAttributeValue("passed", 0);
    },
    a => a.Add(new XElement("errors", new XElement("error"))),
    a => a.Descendants("test").Single().Remove(),
    a => a.Add(new XElement(a.Element("collection")!)),
    a => a.Descendants("test").Single().SetAttributeValue("name", "T.M(2)"),
    a => a.Descendants("test").Single().SetAttributeValue("result", "Skip")
})
{
    var report = XElement.Parse(Xml);
    change(report.Element("assembly")!);
    Reject(() => TestReports.Validate(report, "a.dll", expected));
}
Console.WriteLine("XML identity, case and counter checks passed.");

const string Json = """
    {"DotnetTidy.Core.dll":{"a.cs":{"T":{"M":{"Lines":{"1":1},"Branches":[
    {"Line":1,"Offset":0,"EndOffset":2,"Path":0,"Ordinal":0,"Hits":1,"IsReachable":true}]}}}}}
    """;
var coverage = new Coverage();
coverage.Add("tests", Json);
coverage.Add("tests", Json.Replace("\"Path\":0,\"Ordinal\":0", "\"Ordinal\":0,\"Path\":0", StringComparison.Ordinal));
var method = coverage.Result["DotnetTidy.Core.dll"]!["a.cs"]!["T"]!["M"]!;
if ((long)method["Lines"]!["1"]! != 2 || (long)method["Branches"]![0]!["Hits"]! != 2)
{
    throw new InvalidDataException("Incorrect aggregate.");
}
foreach (string invalid in new[]
{
    "{}", """{"bad.dll":{"file":{}}}""", """{"N":-1}""", """{"DotnetTidy.Core.dll":{}}""",
    Json.Replace("a.cs", "", StringComparison.Ordinal),
    Json.Replace("\"1\":1", "\"1\":-1", StringComparison.Ordinal),
    Json.Replace("\"Hits\":1", "\"Hits\":-1", StringComparison.Ordinal),
    Json.Replace("\"Offset\"", "\"Unknown\"", StringComparison.Ordinal),
    Json.Replace("\"Line\":1", "\"Line\":2", StringComparison.Ordinal)
})
{
    Reject(() => new Coverage().Add("tests", invalid));
}
foreach (string incompatible in new[]
{
    Json.Replace("a.cs", "b.cs", StringComparison.Ordinal),
    Json.Replace("\"Path\":0", "\"Path\":1", StringComparison.Ordinal),
    Json.Replace("\"1\":1", "\"1\":1,\"2\":0", StringComparison.Ordinal)
})
{
    var aggregate = new Coverage();
    aggregate.Add("tests", Json);
    Reject(() => aggregate.Add("tests", incompatible));
}
Console.WriteLine("Coverage validation, inventory and hit checks passed.");
return 0;

static bool IsInheritable(Microsoft.Win32.SafeHandles.SafePipeHandle handle)
{
    if (OperatingSystem.IsWindows())
    {
        if (!GetHandleInformation(handle, out uint flags))
        {
            throw new System.ComponentModel.Win32Exception();
        }
        return (flags & 1) != 0;
    }

    // F_GETFD uses only the two fixed parameters. FD_CLOEXEC is bit zero.
    int descriptorFlags = GetDescriptorFlags(handle, 1);
    if (descriptorFlags == -1)
    {
        throw new System.ComponentModel.Win32Exception();
    }
    return (descriptorFlags & 1) == 0;
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetHandleInformation(Microsoft.Win32.SafeHandles.SafePipeHandle handle, out uint flags);

[DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
static extern int GetDescriptorFlags(Microsoft.Win32.SafeHandles.SafePipeHandle handle, int command);

static void Reject(Action check)
{
    try
    {
        check();
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new InvalidOperationException("Invalid report accepted.");
}
