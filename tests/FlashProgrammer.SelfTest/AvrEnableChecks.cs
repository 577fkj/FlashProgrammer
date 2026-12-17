using System.Diagnostics;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class AvrEnableChecks
{
    public static async Task RunAsync()
    {
        var frames = new List<byte[]>();
        var resets = new List<bool>();
        long enabledAt = 0;
        Task Reset(bool high, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            resets.Add(high);
            return Task.CompletedTask;
        }
        Task<byte[]> Transfer(byte[] frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            frames.Add(frame.ToArray());
            if (frame[0] == 0xAC) enabledAt = Stopwatch.GetTimestamp();
            else if (frame[2] == 0)
                Check(Stopwatch.GetElapsedTime(enabledAt).TotalMilliseconds >= 1.3,
                    "the first signature command follows the documented post-enable settling interval");
            return Task.FromResult(frame[0] == 0xAC
                ? new byte[] { 0, 0xAC, 0x53, 0 }
                : new byte[] { 0, 0x30, 0, new byte[] { 0x1E, 0x90, 0x01 }[frame[2]] });
        }
        byte[] signature = await ControllerDetection.DetectAvrIspAsync(Reset, Transfer);
        Check(signature.SequenceEqual(new byte[] { 0x1E, 0x90, 0x01 }) &&
            resets.SequenceEqual(new[] { true, false }) &&
            frames.Select(x => Convert.ToHexString(x)).SequenceEqual(
                new[] { "AC530000", "30000000", "30000100", "30000200" }),
            "AT90S1200 detection sends a complete enable frame and reads all three signature addresses");

        int commands = 0;
        try
        {
            await ControllerDetection.DetectAvrIspAsync(Reset, (frame, _) =>
            {
                commands++;
                return Task.FromResult(new byte[] { 0x53, 0x53, 0, 0x53 });
            });
            throw new InvalidOperationException("An incorrect third response byte was accepted.");
        }
        catch (IOException) { }
        Check(commands == 1, "the echo must be present in response byte index two before signature reads");
        Console.WriteLine("PASS: AT90S1200 four-byte programming enable, third-byte echo and signature sequence");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("AVR enable check failed: " + message);
    }
}
