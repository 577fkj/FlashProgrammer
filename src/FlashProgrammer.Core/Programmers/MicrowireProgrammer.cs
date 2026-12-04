using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public sealed class MicrowireProfile
{
    private MicrowireProfile(ChipCatalog catalog, ChipEntry chip)
    {
        if (!catalog.Chips.Any(c => ReferenceEquals(c, chip))) throw new ArgumentException("The chip is not from this catalog.", nameof(chip));
        if (chip.Bus != "MICROWIRE" || chip.Model != "93LC46B-I/SN" || chip.CapacityBytes != 128 || chip.PageBytes != 2 ||
            chip.MicrowireProtocol is not { AddressBits: 6, WordBits: 16, DummyReadBits: 1, HalfCycleUs: >= 500 and <= 1000000 } protocol ||
            1000000L > 2L * protocol.HalfCycleUs * chip.ClockHz)
            throw new NotSupportedException("Only the exact 93LC46B-I/SN fixed-x16 profile with bounded slow GPIO timing is supported.");
        ChipKey = chip.Key; CatalogSha256 = catalog.Sha256; CanWrite = chip.WritesAllowed; Protocol = protocol;
    }
    public string ChipKey { get; }
    public string CatalogSha256 { get; }
    public int CapacityBytes => 128;
    public int WordBytes => 2;
    public int WordCount => 64;
    public bool CanWrite { get; }
    public MicrowireChipProtocol Protocol { get; }
    public static MicrowireProfile FromCatalog(ChipCatalog catalog, ChipEntry chip)
    {
        ArgumentNullException.ThrowIfNull(catalog); ArgumentNullException.ThrowIfNull(chip); return new(catalog, chip);
    }
    internal void ValidateRange(long address, long length) => SerialEepromChecks.Range(address, length, CapacityBytes, 2);
}

/// <summary>CH347 GPIO indices, not chip-package pin numbers. Independent DI and DO wires are required.</summary>
public sealed record MicrowirePins(byte ChipSelect, byte Clock, byte DataIn, byte DataOut)
{
    internal byte SelectedMask => (byte)((1 << ChipSelect) | (1 << Clock) | (1 << DataIn) | (1 << DataOut));
    internal byte OutputMask => (byte)(SelectedMask & ~(1 << DataOut));
    internal void Validate()
    {
        byte[] pins = [ChipSelect, Clock, DataIn, DataOut];
        if (pins.Any(p => p > 7) || pins.Distinct().Count() != 4)
            throw new ArgumentException("Microwire needs four distinct GPIO0..7 pins: CS, SK, DI and DO.");
    }
}

/// <summary>Fixed x16 words serialized MSB byte then LSB byte; every operation holds one exclusive GPIO callback.</summary>
public static class MicrowireProgrammer
{
    public static Task<int> DetectAddressBitsAsync(MicrowirePins pins, IProgrammerGpioTransaction bus,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pins); ArgumentNullException.ThrowIfNull(bus);
        pins.Validate();
        if (!bus.CanTransactGpio) throw new NotSupportedException("Exclusive GPIO access is unavailable.");
        return bus.ExecuteGpioTransactionAsync(async (gpio, cancellation) =>
        {
            GpioState original = await gpio.ReadGpioAsync(cancellation).ConfigureAwait(false);
            var wire = new Wire(500, 20, pins, gpio);
            Exception? failure = null;
            int detected = 0;
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    await wire.EndAsync(cancellation).ConfigureAwait(false);
                    await wire.LevelsAsync(true, false, false, cancellation).ConfigureAwait(false);
                    if (!await wire.DataOutAsync(cancellation).ConfigureAwait(false)) throw new IOException("Microwire DO must be high before READ; check its pull-up and wiring.");
                    await wire.SendBitsAsync(6, 3, cancellation).ConfigureAwait(false); // Start bit and READ opcode: 110.
                    int bits = 0;
                    while (await wire.DataOutAsync(cancellation).ConfigureAwait(false) && bits <= 12)
                    {
                        await wire.SendBitsAsync(0, 1, cancellation).ConfigureAwait(false);
                        bits++;
                    }
                    if (bits is < 4 or > 12 || attempt > 0 && bits != detected)
                        throw new IOException("Microwire READ dummy-zero position is not stable.");
                    detected = bits;
                }
            }
            catch (Exception error) { failure = error; }
            try
            {
                await wire.EndAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            try
            {
                await gpio.SetGpioAsync(pins.SelectedMask, (byte)(original.DirectionMask & pins.SelectedMask),
                    (byte)(original.DataMask & pins.SelectedMask), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return detected;
        }, token);
    }

    public static Task<long> ReadAsync(MicrowireProfile profile, MicrowirePins pins, long address, long length,
        Stream destination, IProgrammerGpioTransaction bus, IProgress<long>? progress = null, CancellationToken token = default)
        => TransferAsync(profile, pins, address, length, destination, 0, bus, false, progress, token);
    public static Task<long> ProgramAsync(MicrowireProfile profile, MicrowirePins pins, long address, Stream frozenImage,
        long imageOffset, long length, IProgrammerGpioTransaction bus, IProgress<long>? progress = null, CancellationToken token = default)
        => TransferAsync(profile, pins, address, length, frozenImage, imageOffset, bus, true, progress, token);
    public static async Task<long> FillFFAsync(MicrowireProfile profile, MicrowirePins pins, long address, long length,
        IProgrammerGpioTransaction bus, IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); profile.ValidateRange(address, length);
        using var image = new MemoryStream(Enumerable.Repeat((byte)0xFF, (int)length).ToArray(), writable: false);
        return await ProgramAsync(profile, pins, address, image, 0, length, bus, progress, token).ConfigureAwait(false);
    }
    public static async Task<long> VerifyAsync(MicrowireProfile profile, MicrowirePins pins, long address, long length,
        Stream frozenExpected, long imageOffset, IProgrammerGpioTransaction bus, IProgress<long>? progress = null, CancellationToken token = default)
    {
        SerialEepromChecks.Image(frozenExpected, imageOffset, length); frozenExpected.Position = imageOffset;
        using var compare = new SerialEepromComparisonStream(frozenExpected, address);
        return await ReadAsync(profile, pins, address, length, compare, bus, progress, token).ConfigureAwait(false);
    }
    public static async Task<long> BlankCheckAsync(MicrowireProfile profile, MicrowirePins pins, long address, long length,
        IProgrammerGpioTransaction bus, IProgress<long>? progress = null, CancellationToken token = default)
    {
        using var compare = new SerialEepromComparisonStream(null, address);
        return await ReadAsync(profile, pins, address, length, compare, bus, progress, token).ConfigureAwait(false);
    }

    private static async Task<long> TransferAsync(MicrowireProfile profile, MicrowirePins pins, long address, long length,
        Stream stream, long offset, IProgrammerGpioTransaction bus, bool write, IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(pins);
        ArgumentNullException.ThrowIfNull(stream); ArgumentNullException.ThrowIfNull(bus);
        token.ThrowIfCancellationRequested(); pins.Validate(); profile.ValidateRange(address, length);
        if (!bus.CanTransactGpio) throw new InvalidOperationException("The programmer does not expose an exclusive GPIO transaction.");
        if (write && !profile.CanWrite) throw new InvalidOperationException("The selected Microwire profile does not support programming.");
        if (write) SerialEepromChecks.Image(stream, offset, length);
        else if (!stream.CanWrite) throw new ArgumentException("The destination must be writable.", nameof(stream));
        byte[]? image = write ? new byte[(int)length] : null;
        if (image is not null) { stream.Position = offset; await stream.ReadExactlyAsync(image, token).ConfigureAwait(false); }
        return await bus.ExecuteGpioTransactionAsync(async (gpio, cancellation) =>
        {
            GpioState original = await gpio.ReadGpioAsync(cancellation).ConfigureAwait(false);
            var wire = new Wire(profile.Protocol.HalfCycleUs, profile.Protocol.WriteTimeoutMs, pins, gpio);
            long completed = 0, changed = 0, current = address;
            bool enabled = false, cyclePending = false;
            Exception? failure = null;
            try
            {
                await wire.LevelsAsync(false, false, false, cancellation).ConfigureAwait(false);
                if (write)
                {
                    enabled = true;
                    await wire.CommandAsync(0, 0x30, cancellation).ConfigureAwait(false); // EWEN 1 00 11xxxx.
                    await wire.EndAsync(cancellation).ConfigureAwait(false);
                }
                while (completed < length)
                {
                    current = address + completed;
                    int wordAddress = (int)(current / 2);
                    if (write)
                    {
                        await wire.CommandAsync(1, wordAddress, cancellation).ConfigureAwait(false);
                        ushort value = (ushort)(image![(int)completed] << 8 | image[(int)completed + 1]);
                        changed = completed + 2;
                        cyclePending = true;
                        await wire.SendBitsAsync(value, 16, cancellation).ConfigureAwait(false);
                        await wire.EndAsync(cancellation).ConfigureAwait(false); // Falling CS starts the LC self-timed erase/write.
                        await wire.WaitReadyAsync(cancellation).ConfigureAwait(false);
                        cyclePending = false;
                    }
                    ushort actual = await wire.ReadWordAsync(wordAddress, cancellation).ConfigureAwait(false);
                    if (write)
                    {
                        if (actual != (ushort)(image![(int)completed] << 8 | image[(int)completed + 1]))
                            throw new IOException($"Microwire word verification failed at byte address 0x{current:X}.");
                    }
                    else await stream.WriteAsync(new byte[] { (byte)(actual >> 8), (byte)actual }, cancellation).ConfigureAwait(false);
                    completed += 2; progress?.Report(completed);
                }
                cancellation.ThrowIfCancellationRequested();
            }
            catch (Exception error) { failure = error; }
            try
            {
                await wire.EndAsync(CancellationToken.None).ConfigureAwait(false);
                if (enabled)
                {
                    // Finish any launched cycle before EWDS; cancelled application work must not skip protection cleanup.
                    if (cyclePending) await wire.WaitReadyAsync(CancellationToken.None).ConfigureAwait(false);
                    await wire.CommandAsync(0, 0, CancellationToken.None).ConfigureAwait(false);
                    await wire.EndAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
            try { await gpio.SetGpioAsync(pins.SelectedMask, (byte)(original.DirectionMask & pins.SelectedMask),
                (byte)(original.DataMask & pins.SelectedMask), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
            SerialEepromChecks.ThrowFailure(failure, new(address, completed, changed, current), cancellation);
            return completed;
        }, token).ConfigureAwait(false);
    }

    private sealed class Wire(int halfCycleUs, int writeTimeoutMs, MicrowirePins pins, IProgrammerGpioDebugger gpio)
    {
        private Task DelayAsync(CancellationToken token) => Task.Delay(Math.Max(1, (halfCycleUs + 999) / 1000), token);
        public async Task LevelsAsync(bool chipSelect, bool clock, bool data, CancellationToken token)
        {
            byte levels = (byte)((chipSelect ? 1 << pins.ChipSelect : 0) | (clock ? 1 << pins.Clock : 0) | (data ? 1 << pins.DataIn : 0));
            await gpio.SetGpioAsync(pins.SelectedMask, pins.OutputMask, levels, token).ConfigureAwait(false);
            await DelayAsync(token).ConfigureAwait(false);
        }
        public Task EndAsync(CancellationToken token) => LevelsAsync(false, false, false, token);
        public async Task CommandAsync(int opcode, int address, CancellationToken token)
        {
            await EndAsync(token).ConfigureAwait(false);
            await LevelsAsync(true, false, false, token).ConfigureAwait(false);
            await SendBitsAsync((uint)(0x100 | opcode << 6 | address), 9, token).ConfigureAwait(false);
        }
        public async Task SendBitsAsync(uint value, int count, CancellationToken token)
        {
            for (int bit = count - 1; bit >= 0; bit--)
            {
                bool data = (value & (1U << bit)) != 0;
                await LevelsAsync(true, false, data, token).ConfigureAwait(false);
                await LevelsAsync(true, true, data, token).ConfigureAwait(false);
            }
            await LevelsAsync(true, false, false, token).ConfigureAwait(false);
        }
        public async Task<bool> DataOutAsync(CancellationToken token)
        {
            GpioState state = await gpio.ReadGpioAsync(token).ConfigureAwait(false);
            if ((state.DirectionMask & pins.SelectedMask) != pins.OutputMask)
                throw new IOException("Microwire GPIO direction changed during the exclusive operation.");
            return (state.DataMask & (1 << pins.DataOut)) != 0;
        }
        public async Task<ushort> ReadWordAsync(int word, CancellationToken token)
        {
            await CommandAsync(2, word, token).ConfigureAwait(false);
            if (await DataOutAsync(token).ConfigureAwait(false)) throw new IOException("Microwire READ dummy-zero bit was not observed.");
            ushort value = 0;
            for (int bit = 0; bit < 16; bit++)
            {
                await LevelsAsync(true, true, false, token).ConfigureAwait(false);
                value = (ushort)(value << 1 | (await DataOutAsync(token).ConfigureAwait(false) ? 1 : 0));
                await LevelsAsync(true, false, false, token).ConfigureAwait(false);
            }
            await EndAsync(token).ConfigureAwait(false);
            return value;
        }
        public async Task WaitReadyAsync(CancellationToken token)
        {
            await EndAsync(token).ConfigureAwait(false);
            await LevelsAsync(true, false, false, token).ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            while (!await DataOutAsync(token).ConfigureAwait(false))
            {
                if (timer.ElapsedMilliseconds >= writeTimeoutMs) throw new TimeoutException("Microwire DO remained BUSY beyond the write timeout.");
                await DelayAsync(token).ConfigureAwait(false);
            }
            // Datasheet clears ready/busy by a start bit followed by CS low, before the next command.
            await LevelsAsync(true, false, true, token).ConfigureAwait(false);
            await LevelsAsync(true, true, true, token).ConfigureAwait(false);
            await EndAsync(token).ConfigureAwait(false);
        }
    }
}
