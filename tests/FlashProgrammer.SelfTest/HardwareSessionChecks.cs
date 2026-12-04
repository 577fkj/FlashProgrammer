using System.Diagnostics;
using System.Text.Json;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

/// <summary>Explicit opt-in, empty-board lifecycle probe. No target/bus API is available through this contract.</summary>
internal static class HardwareSessionChecks
{
    public static async Task<int> RunAsync(string resultDirectory, int seconds)
    {
        if (seconds is < 5 or > 120) throw new ArgumentOutOfRangeException(nameof(seconds), "Use 5..120 seconds.");
        resultDirectory = Path.GetFullPath(resultDirectory);
        Directory.CreateDirectory(resultDirectory);
        await using var file = new FileStream(Path.Combine(resultDirectory, "hardware-session.jsonl"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var report = new StreamWriter(file);
        IProgrammerBackend[] backends = [new Ch347Backend(), new Ch341Backend()];
        var manager = new ProgrammerManager(backends);
        async Task RecordAsync(string state, string? error = null)
        {
            await report.WriteLineAsync(JsonSerializer.Serialize(new
            {
                utc = DateTimeOffset.UtcNow,
                processId = Environment.ProcessId,
                state,
                session = manager.Current,
                scan = manager.LastScan,
                error
            }));
            await report.FlushAsync();
        }
        try
        {
            foreach (IProgrammerBackend backend in backends)
                await File.WriteAllTextAsync(Path.Combine(resultDirectory, backend.Id + "-diagnostics.txt"), await backend.DiagnoseAsync());
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                await manager.AutoConnectAsync();
                await RecordAsync(manager.Current is null ? "unconnected" : "connected");
                if (File.Exists(Path.Combine(resultDirectory, "release.request")))
                {
                    await manager.DisconnectAsync();
                    await RecordAsync("released");
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception error)
        {
            await RecordAsync("failed", error.ToString());
            throw;
        }
        finally
        {
            await manager.DisposeAsync();
            await RecordAsync("disposed");
        }
        Console.WriteLine("Explicit hardware lifecycle probe completed; inspect the report for connection/occupation results. No target bus operations performed.");
        return 0;
    }
}
