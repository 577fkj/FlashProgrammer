using System.Diagnostics;
using System.Reflection;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class LeaseProcessChecks
{
    public static async Task<int> RunChildAsync(string key)
    {
        using DeviceLease? lease = DeviceLease.TryAcquire(key);
        Console.WriteLine(lease is null ? "BUSY" : "LEASED");
        await Console.Out.FlushAsync();
        if (lease is null) return 3;
        await Console.In.ReadLineAsync();
        return 0;
    }

    public static async Task RunAsync()
    {
        string key = "offline-process-check:" + Guid.NewGuid().ToString("N");
        using Process first = StartChild(key);
        try
        {
            Require(await ReadStateAsync(first) == "LEASED", "first process owns lease");
            using (Process contender = StartChild(key))
            {
                try
                {
                    Require(await ReadStateAsync(contender) == "BUSY", "second process skips occupied lease");
                    await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    Require(contender.ExitCode == 3, "busy child exit code");
                }
                finally { await StopAsync(contender); }
            }
            Require(DeviceLease.TryAcquire(key) is null, "parent cannot take child-owned lease");
            await first.StandardInput.WriteLineAsync("release");
            await first.StandardInput.FlushAsync();
            await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Require(first.ExitCode == 0, "graceful owner exit");
            using (DeviceLease? afterRelease = DeviceLease.TryAcquire(key))
                Require(afterRelease is not null, "lease available after graceful release");
        }
        finally { await StopAsync(first); }

        using Process crashed = StartChild(key);
        try
        {
            Require(await ReadStateAsync(crashed) == "LEASED", "crash-check process owns lease");
            crashed.Kill(entireProcessTree: true);
            await crashed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            using DeviceLease? afterCrash = DeviceLease.TryAcquire(key);
            Require(afterCrash is not null, "OS releases lease after process termination");
        }
        finally { await StopAsync(crashed); }
        Console.WriteLine("PASS: cross-process lease exclusion, graceful release and crash release — no hardware access.");
    }

    private static Process StartChild(string key)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("--lease-child");
        info.ArgumentList.Add(key);
        return Process.Start(info) ?? throw new IOException("Lease child did not start.");
    }

    private static async Task<string?> ReadStateAsync(Process process)
        => await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Lease process check: " + message);
    }
}
