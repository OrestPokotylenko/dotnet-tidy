using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// The supervisor stays alive until the driver tears down the entire job/group.
internal sealed class WorkerProcess
{
    // One instance per launch. Do not remove files if the OS could not confirm containment teardown.
    internal bool CleanupFailed { get; private set; }

    internal static int Supervise(string[] args)
    {
        using var pipe = new AnonymousPipeClientStream(PipeDirection.Out, args[1]);
        using var status = new StreamWriter(pipe) { AutoFlush = true };
        // Only the supervisor may own the status writer. Otherwise its worker can mask EOF.
        PreventStatusInheritance(pipe.SafePipeHandle);
        if (!OperatingSystem.IsWindows() && SetGroup(0, 0) != 0)
        {
            throw new Win32Exception();
        }
        status.WriteLine("ready");
        if (Console.ReadLine() != "start")
        {
            return 1;
        }

        // On Unix a supervisor crash closes the sole writer to this child's stdin.
        // The child belongs to our private group and can signal it without looking up a stale PID.
        using var guard = OperatingSystem.IsWindows() ? null : StartGroupGuard();
        var info = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, CreateNoWindow = true };
        foreach (string arg in args.Skip(2))
        {
            info.ArgumentList.Add(arg);
        }
        using var worker = Process.Start(info) ?? throw new InvalidOperationException("Worker did not start.");
        worker.StandardInput.Close();
        worker.WaitForExit();
        status.WriteLine(worker.ExitCode.ToString(CultureInfo.InvariantCulture));
        Console.ReadLine();
        return worker.ExitCode;
    }

    internal static void PreventStatusInheritance(SafePipeHandle handle)
    {
        const int HandleFlagInherit = 1;
        // FIOCLEX takes no optional argument, avoiding Darwin arm64's variadic argument ABI.
        // Darwin sys/filio.h: _IO('f', 1). Linux asm-generic/ioctls.h: 0x5451.
        nuint closeOnExec = OperatingSystem.IsMacOS() ? 0x20006601u : 0x5451u;
        if (OperatingSystem.IsWindows()
            ? !SetHandleInformation(handle, HandleFlagInherit, 0)
            : Ioctl(handle, closeOnExec) == -1)
        {
            throw new Win32Exception();
        }
    }

    private static Process StartGroupGuard()
    {
        var info = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardInput = true,
            ArgumentList = { "-c", "read -r unused || kill -s KILL 0" }
        };
        return Process.Start(info) ?? throw new InvalidOperationException("Could not guard the worker group.");
    }

    internal async Task<string> RunAsync(ProcessStartInfo info, string id, CancellationToken token)
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        info.ArgumentList.Insert(0, pipe.GetClientHandleAsString());
        info.ArgumentList.Insert(0, "--supervise");
        info.ArgumentList.Insert(0, typeof(WorkerProcess).Assembly.Location);
        info.RedirectStandardInput = true;
        using var job = OperatingSystem.IsWindows() ? CreateJob(IntPtr.Zero, IntPtr.Zero) : null;
        if (job is { IsInvalid: true })
        {
            throw new Win32Exception();
        }

        token.ThrowIfCancellationRequested();
        using var leader = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {id}.");
        bool contained = false;
        Task<string> output;
        try
        {
            pipe.DisposeLocalCopyOfClientHandle();
            using var status = new StreamReader(pipe, leaveOpen: true);
            Task exited = leader.WaitForExitAsync(CancellationToken.None);
            async Task<string> ReadStatusAsync()
            {
                var line = status.ReadLineAsync(CancellationToken.None).AsTask();
                await Task.WhenAny(exited, line).WaitAsync(token);
                string? message = exited.IsCompleted ? null : await line;
                return message ?? throw new InvalidOperationException($"{id} supervisor exited unexpectedly.");
            }

            if (await ReadStatusAsync() != "ready")
            {
                throw new IOException($"Could not initialize supervisor for {id}.");
            }
            if (job != null && !Assign(job, leader.SafeHandle))
            {
                throw new Win32Exception();
            }
            contained = true;
            output = info.RedirectStandardOutput ? leader.StandardOutput.ReadToEndAsync(token) : Task.FromResult("");
            leader.StandardInput.WriteLine("start");
            string result = await ReadStatusAsync();
            if (result != "0")
            {
                throw new InvalidOperationException($"{id} failed with exit code {result}.");
            }
        }
        catch
        {
            try
            {
                if (contained)
                {
                    await TerminateAsync(leader, job);
                }
                else if (!leader.HasExited)
                {
                    leader.Kill();
                    await leader.WaitForExitAsync(CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                CleanupFailed = true;
                Console.Error.WriteLine($"Cleanup failed for {id}: {ex.Message}");
            }
            throw;
        }

        // Close all inherited output handles before waiting for EOF.
        try
        {
            await TerminateAsync(leader, job);
        }
        catch (Exception ex)
        {
            CleanupFailed = true;
            throw new IOException($"Cleanup failed for {id}: {ex.Message}", ex);
        }
        return await output.WaitAsync(token);
    }

    private static async Task TerminateAsync(Process leader, SafeFileHandle? job)
    {
        if (job != null)
        {
            if (!TerminateJob(job, 1))
            {
                throw new Win32Exception();
            }
        }
        else if (!leader.HasExited && Signal(-leader.Id, 9) != 0)
        {
            throw new Win32Exception();
        }
        await leader.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        for (int attempt = 0; attempt < 200; attempt++)
        {
            if (job != null)
            {
                if (!QueryJob(job, 1, out var accounting, Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                {
                    throw new Win32Exception();
                }
                if (accounting.ActiveProcesses == 0)
                {
                    return;
                }
            }
            else if (Signal(-leader.Id, 0) != 0 && Marshal.GetLastPInvokeError() == 3)
            {
                return;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Worker group {leader.Id} did not exit.");
    }

    // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION, JobObjectBasicAccountingInformation = 1.
    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        internal long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        internal uint Faults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJob(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafePipeHandle handle, int mask, int flags);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int Ioctl(SafePipeHandle handle, nuint request);

    [DllImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject", SetLastError = true)]
    private static extern bool Assign(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", EntryPoint = "TerminateJobObject", SetLastError = true)]
    private static extern bool TerminateJob(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    private static extern bool QueryJob(SafeFileHandle job, int type, out Accounting info, int size, IntPtr returned);

    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetGroup(int process, int group);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Signal(int pid, int signal);
}
