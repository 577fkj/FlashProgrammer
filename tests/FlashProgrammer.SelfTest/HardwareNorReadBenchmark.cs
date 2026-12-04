using System.Diagnostics;
using System.Security.Cryptography;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

/// <summary>Read-only transport comparison on the first 256 KiB; never sends erase, program or status writes.</summary>
internal static class HardwareNorReadBenchmark
{
    public static async Task<int> RunAsync()
    {
        await using var backend = new Ch347Backend();
        ProgrammerScanResult scan = await backend.ScanAsync();
        ProgrammerDevice device = scan.Devices.Single(d => d.Functions.HasFlag(ProgrammerFunctions.Spi));
        await backend.ConnectAsync(device);
        try
        {
            byte[] id = await backend.ReadJedecIdAsync();
            Console.WriteLine($"JEDEC ID: {Convert.ToHexString(id)}");
            if (!id.SequenceEqual(new byte[] { 0xEF, 0x40, 0x16 }))
                throw new InvalidOperationException("Benchmark expects the connected EF4016 test chip.");
            const int length = 256 * 1024;
            var watch = Stopwatch.StartNew();
            byte[] reference = new byte[length];
            for (int address = 0; address < length; address += NorReadPlan.ChunkBytes)
                (await backend.ReadNorMemoryAsync(NorReadCommand.Read03, (uint)address, NorReadPlan.ChunkBytes))
                    .CopyTo(reference, address);
            Report("Baseline WriteRead / 468.75 kHz", watch, reference);
            ChipCatalog catalog = ChipCatalog.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Model == "W25Q32BV"));
            byte[] configuredRead = new byte[length];
            watch.Restart();
            for (int address = 0; address < length; address += NorReadPlan.ChunkBytes)
                (await backend.ReadNorMemoryAsync(profile.ReadCommand, (uint)address, NorReadPlan.ChunkBytes, clock: profile.ClockIndex))
                    .CopyTo(configuredRead, address);
            if (!reference.AsSpan().SequenceEqual(configuredRead)) throw new IOException("Configured-clock production read differs from low-clock reference.");
            Report($"Production WriteRead / {profile.ActualClockHz} Hz", watch, configuredRead);
            foreach (byte clock in new byte[] { 7, 6, 2, 1 })
            {
                foreach (bool commandRead in new[] { false, true })
                {
                    byte[] actual = new byte[length];
                    watch.Restart();
                    for (int address = 0; address < length;)
                    {
                        int count = Math.Min(commandRead ? 4096 : 4089, length - address);
                        byte[] prefix = NorReadPlan.BuildPrefix(NorReadCommand.Read03, (uint)address, count);
                        byte[] bytes;
                        if (commandRead)
                            bytes = await backend.ExecuteSpiTransferAsync(SpiTransferKind.CommandRead, prefix, count, new(Clock: clock));
                        else
                        {
                            byte[] frame = Enumerable.Repeat((byte)0xFF, prefix.Length + count).ToArray();
                            prefix.CopyTo(frame, 0);
                            bytes = (await backend.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, frame, frame.Length, new(Clock: clock)))[prefix.Length..];
                        }
                        bytes.CopyTo(actual, address);
                        address += count;
                    }
                    if (!reference.AsSpan().SequenceEqual(actual)) throw new IOException($"Read mismatch: clock={clock}, CommandRead={commandRead}.");
                    Report($"{(commandRead ? "Read" : "WriteRead")} / clock index {clock}", watch, actual);
                }
            }
            return 0;
        }
        finally { await backend.DisconnectAsync(); }
    }

    private static void Report(string label, Stopwatch watch, byte[] bytes)
    {
        watch.Stop();
        Console.WriteLine($"{label}: {watch.Elapsed.TotalSeconds:F3} s; {bytes.Length / 1024.0 / watch.Elapsed.TotalSeconds:F1} KiB/s; SHA256={Convert.ToHexString(SHA256.HashData(bytes))}");
    }
}
