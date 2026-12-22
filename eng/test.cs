#!/usr/bin/env dotnet
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

#:include WorkerProcess.cs
#:include TestReports.cs
#:include ../tests/DotnetTidy.IntegrationTests/Infrastructure/SdkTempPath.cs

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DotnetTidy.IntegrationTests.Infrastructure;

if (args.FirstOrDefault() == "--supervise")
{
    return WorkerProcess.Supervise(args);
}

// Run from the repository root after building Release. Never change the caller's environment.
bool coverage = args.Contains("--coverage", StringComparer.Ordinal);
string[] options = args.Where(a => a != "--coverage").ToArray();
if (options.Length > 2 || !int.TryParse(options.FirstOrDefault() ?? "4", out int workers) || workers < 1 ||
    !int.TryParse(options.ElementAtOrDefault(1) ?? "0", out int timeoutSeconds) || timeoutSeconds is < 0 or > 86400)
{
    Console.Error.WriteLine("Usage: dotnet run --file eng/test.cs -- [integration-workers [timeout-seconds]] [--coverage]");
    return 2;
}

using var stop = new CancellationTokenSource();
if (timeoutSeconds > 0)
{
    stop.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
}
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
{
    ctx.Cancel = true;
    stop.Cancel();
});

var elapsed = Stopwatch.StartNew();
string run = Path.GetFullPath(Path.Combine("artifacts", "test-runs", Guid.NewGuid().ToString("N")));
string scratch = SdkTempPath.CreateScratchDirectory();
var unsafeDirectories = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
Console.WriteLine($"Results: {run}");
Console.WriteLine($"Temporary root: {scratch}");
int exitCode;
try
{
    var jobs = new List<Job>();
    foreach (string project in new[] { "DotnetTidy.IntegrationTests", "DotnetTidy.Core.Tests", "DotnetTidy.Cli.Tests" })
    {
        string bin = Path.GetFullPath(Path.Combine("tests", project, "bin", "Release", "net10.0"));
        string json = await ExecuteAsync("dotnet", [Path.Combine(bin, project + ".dll"),
            "-noAutoReporters", "-preEnumerateTheories", "-list", "full/json"], project, capture: true);
        var cases = JsonSerializer.Deserialize<Case[]>(json);
        if (cases is not { Length: > 0 } || cases.Distinct().Count() != cases.Length)
        {
            throw new InvalidDataException($"Empty or ambiguous discovery for {project}.");
        }

        // A theory with many cheap rows should not monopolize a worker. Keep class fixtures together.
        var classes = cases.GroupBy(c => c.Class).Select(g => new
        {
            Name = g.Key,
            Cases = g.ToArray(),
            Weight = g.Select(c => c.Method).Distinct().Count()
        }).OrderByDescending(g => g.Weight).ThenBy(g => g.Name, StringComparer.Ordinal).ToArray();
        int count = project == "DotnetTidy.IntegrationTests" ? Math.Min(workers, classes.Length) : 1;
        var partitions = Enumerable.Range(1, count).Select(i => new Job(project, bin, $"{project}-{i}")).ToArray();
        foreach (var group in classes)
        {
            var job = partitions.MinBy(j => j.Weight)!;
            job.Weight += group.Weight;
            job.Cases.AddRange(group.Cases);
        }
        jobs.AddRange(partitions);
    }

    var results = new XElement("assemblies", new XAttribute("schema-version", 3));
    if (workers == 1)
    {
        foreach (var job in jobs)
        {
            results.Add(await RunAsync(job));
        }
    }
    else
    {
        results.Add(await Task.WhenAll(jobs.Select(RunAsync)));
    }

    foreach (string home in Directory.EnumerateDirectories(scratch))
    {
        string workspaces = Path.Combine(home, "DotnetTidy.IntegrationTests");
        if (Directory.Exists(workspaces) && Directory.EnumerateFileSystemEntries(workspaces).Any())
        {
            throw new IOException($"Worker left temporary workspaces in {workspaces}.");
        }
    }
    if (coverage)
    {
        var merged = new Coverage();
        foreach (var job in jobs)
        {
            string file = Directory.GetFiles(Path.Combine(run, job.Id), "coverage*.json").Single();
            merged.Add(job.Project, await File.ReadAllTextAsync(file, stop.Token));
        }
        await File.WriteAllTextAsync(Path.Combine(run, "coverage.json"), merged.Result.ToJsonString(), stop.Token);
    }

    stop.Token.ThrowIfCancellationRequested();
    results.Save(Path.Combine(run, "results.xml"));
    var tests = results.Descendants("test").ToArray();
    Console.WriteLine($"Verified {tests.Length} cases, {tests.Count(t => (string?)t.Attribute("result") == "Skip")} skipped in {elapsed.Elapsed.TotalSeconds:F2}s.");
    exitCode = 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Test run cancelled.");
    exitCode = 130;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    exitCode = 1;
}
if (!unsafeDirectories.IsEmpty)
{
    Console.Error.WriteLine($"Worker termination unconfirmed. Retained {scratch} for inspection.");
    return exitCode == 0 ? 1 : exitCode;
}
try
{
    await DeleteAsync(scratch);
}
catch (Exception error)
{
    Console.Error.WriteLine($"Cleanup failed for {scratch}: {error.Message}");
    return exitCode == 0 ? 1 : exitCode;
}
return exitCode;

async Task<XElement> RunAsync(Job job)
{
    string output = Directory.CreateDirectory(Path.Combine(run, job.Id)).FullName;
    string binaries = Path.Combine(output, "bin");
    Exception? failure = null;
    try
    {
        Console.WriteLine($"{job.Id}: {job.Cases.Count} cases");
        string[] classes = job.Cases.Select(c => c.Class).Distinct().ToArray();
        if (coverage)
        {
            // Coverlet instruments files in place. Never point two workers at the same DLL.
            CopyBinaries(job.Bin, binaries);
            await ExecuteAsync("dotnet", ["test", "--test-modules", job.Project + ".dll",
                "--root-directory", binaries, "--results-directory", output, "--no-progress",
                "--report-xunit-xml", "--coverlet", "--coverlet-output-format", "json",
                "--filter-class", .. classes], job.Id);
        }
        else
        {
            await ExecuteAsync("dotnet", [Path.Combine(job.Bin, job.Project + ".dll"),
                "-noAutoReporters", "-preEnumerateTheories", "-result-xml", Path.Combine(output, "worker.xunit.xml"),
                .. classes.SelectMany(c => new[] { "-class", c })], job.Id);
        }

        string report = Directory.GetFiles(output, "*.xunit.xml").Single();
        string binary = Path.Combine(coverage ? binaries : job.Bin, job.Project + ".dll");
        return TestReports.Validate(XElement.Load(report), binary, job.Cases);
    }
    catch (Exception ex)
    {
        failure = ex;
        stop.Cancel();
        throw;
    }
    finally
    {
        if (!unsafeDirectories.ContainsKey(job.Id) && Directory.Exists(binaries))
        {
            try
            {
                await DeleteAsync(binaries);
            }
            catch (Exception ex) when (failure != null)
            {
                Console.Error.WriteLine($"Cleanup failed for {binaries}: {ex.Message}");
            }
        }
    }
}

async Task<string> ExecuteAsync(string command, string[] arguments, string id, bool capture = false)
{
    string home = Directory.CreateDirectory(Path.Combine(scratch, id)).FullName;
    var info = new ProcessStartInfo(command)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = capture
    };
    if (capture)
    {
        info.StandardOutputEncoding = Encoding.UTF8;
    }
    foreach (string argument in arguments)
    {
        info.ArgumentList.Add(argument);
    }
    info.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
    info.Environment["DOTNET_NOLOGO"] = "1";
    info.Environment["UseSharedCompilation"] = "false";
    info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
    info.Environment["DOTNET_CLI_HOME"] = Path.Combine(home, "cli");
    info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    info.Environment.Remove("DOTNET_TIDY_VERIFY_WINDOWS");
    info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
    info.Environment["TEMP"] = info.Environment["TMP"] = info.Environment["TMPDIR"] = home;
    var worker = new WorkerProcess();
    try
    {
        return await worker.RunAsync(info, id, stop.Token);
    }
    finally
    {
        if (worker.CleanupFailed)
        {
            unsafeDirectories.TryAdd(id, 0);
        }
    }
}

static void CopyBinaries(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (string file in Directory.EnumerateFiles(source))
    {
        File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
    }
    foreach (string dir in Directory.EnumerateDirectories(source))
    {
        if (Path.GetFileName(dir) != "TestResults")
        {
            CopyBinaries(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}

static async Task DeleteAsync(string directory)
{
    for (int attempt = 0; ; attempt++)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return;
        }
        catch (Exception ex) when (attempt < 9 && ex is IOException or UnauthorizedAccessException)
        {
            await Task.Delay(150);
        }
    }
}

internal sealed record Job(string Project, string Bin, string Id)
{
    internal int Weight { get; set; }
    internal List<Case> Cases { get; } = [];
}
