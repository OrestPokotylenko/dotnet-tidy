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

    public static async Task<DotnetCommandResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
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

        using Process process = new() { StartInfo = startInfo };
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        timeout.CancelAfter(_defaultTimeout);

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
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new TimeoutException(
                $"dotnet did not finish within {_defaultTimeout}.");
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
