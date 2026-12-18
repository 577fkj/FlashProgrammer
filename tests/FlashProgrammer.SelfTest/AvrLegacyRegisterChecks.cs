using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class AvrLegacyRegisterChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        foreach ((string model, string id) in new[] { ("ATmega165", "1E9410"), ("ATmega169", "1E9411") })
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            var registers = chip.AvrOptions!.Registers;
            int extIndex = registers.Select((register, index) => (register, index)).Single(x => x.register.Name == "ext").index;
            Check(chip.IdText == id && registers[extIndex].Bits[0] == "RSTDISBL", "catalog identity and unverified bit label remain unchanged");
            Check(!registers[extIndex].Writable && AvrProgrammer.WritableMask(registers[extIndex]) == 0, "the complete extended byte is read-only");
            for (int value = 0; value < 256; value++)
            {
                var frames = new List<byte[]>();
                var session = new AvrIspSession(Convert.FromHexString(id), (frame, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    frames.Add((byte[])frame.Clone());
                    Check(frame.Length == 4 && frame[0] is 0x50 or 0x58, "register access uses read commands");
                    byte result = frame[0] == 0x50 && frame[1] == 8 ? (byte)value : (byte)0xFF;
                    return Task.FromResult(new byte[] { 0, 0, 0, result });
                });
                byte[] expected = await AvrProgrammer.ReadRegistersAsync(chip, session);
                Check(expected[extIndex] == value && frames.Count == registers.Count, "extended byte readback");
                byte[] desired = (byte[])expected.Clone();
                desired[extIndex] ^= 1;
                await ExpectAsync<InvalidOperationException>(() => AvrProgrammer.WriteRegistersAsync(chip, session, expected, desired));
                Check(frames.Count == registers.Count * 2 && frames.All(x => x[0] is 0x50 or 0x58), "a bit-zero change is rejected without a write command");
                frames.Clear();
                desired[extIndex] = (byte)(expected[extIndex] ^ 0x0E);
                await ExpectAsync<InvalidOperationException>(() => AvrProgrammer.WriteRegistersAsync(chip, session, expected, desired));
                Check(frames.Count == registers.Count && frames.All(x => x[0] is 0x50 or 0x58), "other extended-byte changes are also rejected");
            }
            int calls = 0;
            var canceledSession = new AvrIspSession(Convert.FromHexString(id), (_, _) =>
            {
                calls++;
                return Task.FromResult(new byte[4]);
            });
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => AvrProgrammer.ReadRegistersAsync(chip, canceledSession, canceled.Token));
            Check(calls == 0, "cancellation precedes the first read");
            var documentedSignatureSession = canceledSession with { Signature = Convert.FromHexString("1E9405") };
            await ExpectAsync<IOException>(() => AvrProgrammer.ReadRegistersAsync(chip, documentedSignatureSession));
            Check(calls == 0, "the different documented signature is rejected before a transfer");
        }
        Console.WriteLine("PASS: 2 legacy AVR selections, 512 extended-register snapshots, write rejection, signature mismatch and cancellation");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Legacy AVR register check failed: " + message);
    }
}
