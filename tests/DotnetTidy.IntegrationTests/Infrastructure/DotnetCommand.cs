using System.Diagnostics;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal sealed record DotnetCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError)
{
    public void EnsureSuccess()
    {
        if (ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"dotnet exited with code {ExitCode}.{Environment.NewLine}" +
                $"Standard output:{Environment.NewLine}{StandardOutput}" +
                $"Standard error:{Environment.NewLine}{StandardError}");
        }
    }
}

internal static class DotnetCommand
{
    private static readonly TimeSpan _defaultTimeout = TimeSpan.FromMinutes(2);

    internal static ProcessStartInfo CreateStartInfo(
        string workingDirectory,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        ProcessStartInfo startInfo = new("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach ((string name, string value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        // A fresh CLI home otherwise registers its temporary tools directory in the Windows user PATH.
        startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        return startInfo;
    }

    public static Task<DotnetCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken ct = default) =>
        RunAsync(workingDirectory, arguments, environment, _defaultTimeout, ct);

    internal static async Task<DotnetCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan duration,
        CancellationToken ct)
    {
        using Process process = new() { StartInfo = CreateStartInfo(workingDirectory, arguments, environment) };
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(ct);

        timeout.CancelAfter(duration);

        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start the dotnet process.");
        }

        Task<string> standardOutput =
            process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> standardError =
            process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new TimeoutException(
                $"dotnet did not finish within {duration}.");
        }
        catch
        {
            TryKillProcessTree(process);
            throw;
        }

        return new DotnetCommandResult(
            process.ExitCode,
            await standardOutput.ConfigureAwait(false),
            await standardError.ConfigureAwait(false));
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the check and the kill request.
        }
    }
}
