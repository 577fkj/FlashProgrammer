using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public sealed class SpiEepromProfile
{
    private SpiEepromProfile(ChipCatalog catalog, ChipEntry chip, int maximumClockHz)
    {
        if (!catalog.Chips.Any(c => ReferenceEquals(c, chip))) throw new ArgumentException("The chip is not from this catalog.", nameof(chip));
        if (chip.Bus != "SPI_EEPROM" || chip.Model != "25LC256-I/SN" || chip.CapacityBytes != 32768 || chip.PageBytes != 64 ||
            chip.SpiEepromProtocol is not { AddressBytes: 2, ReadOpcode: 3, WriteOpcode: 2, ReadStatusOpcode: 5,
                WriteEnableOpcode: 6, WriteDisableOpcode: 4, BusyMask: 1, WelMask: 2, ProtectionMask: 12,
                WriteStatusOpcode: 1, WriteProtectEnableMask: 128 })
            throw new NotSupportedException("Only the exact manually selected 25LC256-I/SN profile is supported.");
        (byte Index, int Hertz)[] clocks = [(0, 60000000), (1, 30000000), (2, 15000000), (3, 7500000),
            (4, 3750000), (5, 1875000), (6, 937500), (7, 468750)];
        (ClockIndex, ActualClockHz) = clocks.FirstOrDefault(c => c.Hertz <= Math.Min(Math.Min(chip.ClockHz, 5000000), maximumClockHz));
        if (ActualClockHz == 0) throw new NotSupportedException("The EEPROM clock is below the supported SPI range.");
        ChipKey = chip.Key; CatalogSha256 = catalog.Sha256; CanWrite = chip.WritesAllowed;
        Protocol = chip.SpiEepromProtocol;
    }
    public string ChipKey { get; }
    public string CatalogSha256 { get; }
    public long CapacityBytes => 32768;
    public int PageBytes => 64;
    public byte ClockIndex { get; }
    public int ActualClockHz { get; }
    public bool CanWrite { get; }
    public SpiEepromChipProtocol Protocol { get; }
    public static SpiEepromProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(catalog); ArgumentNullException.ThrowIfNull(chip); return new(catalog, chip, maximumClockHz);
    }
    internal void ValidateRange(long address, long length) => SerialEepromChecks.Range(address, length, CapacityBytes, 1);
}

public sealed record SerialEepromOperationState(long Address, long CompletedBytes, long PossiblyChangedBytes, long OperationAddress);
public enum SpiEepromProtectionMode { None, All }
public sealed class SpiEepromStatusWriteException(string message, bool statusMayHaveChanged, byte before, byte? after, Exception inner) : IOException(message, inner)
{
    public bool StatusMayHaveChanged { get; } = statusMayHaveChanged;
    public byte Before { get; } = before;
    public byte? After { get; } = after;
}
public sealed class SpiEepromStatusCanceledException(string message, bool statusMayHaveChanged, byte before, Exception inner, CancellationToken token)
    : OperationCanceledException(message, inner, token)
{
    public bool StatusMayHaveChanged { get; } = statusMayHaveChanged;
    public byte Before { get; } = before;
}
public sealed class SerialEepromOperationException(string message, SerialEepromOperationState state, Exception inner) : IOException(message, inner)
{
    public SerialEepromOperationState State { get; } = state;
}
public sealed class SerialEepromCanceledException(string message, SerialEepromOperationState state, Exception inner, CancellationToken token)
    : OperationCanceledException(message, inner, token)
{
    public SerialEepromOperationState State { get; } = state;
}

/// <summary>Manual exact-model selection, not JEDEC identification. Caller owns the exclusive programmer operation.</summary>
public static class SpiEepromProgrammer
{
    public static Task<byte> ReadStatusAsync(SpiEepromProfile profile, IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(spi);
        if (!spi.CanDebugSpi) throw new InvalidOperationException("SPI transfers are not available.");
        return new Bus(profile, spi).StatusAsync(token);
    }

    /// <summary>Explicit persistent BP change; preserves WPEN/reserved bits and the state shown for confirmation.</summary>
    public static async Task<byte> SetProtectionAsync(SpiEepromProfile profile, SpiEepromProtectionMode mode,
        byte expectedStatus, bool confirmed, IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(spi);
        token.ThrowIfCancellationRequested();
        if (!profile.CanWrite || !confirmed) throw new InvalidOperationException("Reviewed write permission and explicit persistent protection confirmation are required.");
        if (mode is not SpiEepromProtectionMode.None and not SpiEepromProtectionMode.All) throw new ArgumentOutOfRangeException(nameof(mode));
        var bus = new Bus(profile, spi);
        byte before = await bus.ReadyAsync(token).ConfigureAwait(false);
        if (before != expectedStatus || (before & 3) != 0) throw new InvalidOperationException("EEPROM status changed after confirmation, or WEL/WIP is not clear.");
        byte desired = (byte)((before & ~profile.Protocol.ProtectionMask) | (mode == SpiEepromProtectionMode.All ? profile.Protocol.ProtectionMask : 0));
        if (before == desired) return before;
        bool changed = false;
        byte? after = null;
        Exception? failure = null;
        try
        {
            if (await bus.StatusAsync(token).ConfigureAwait(false) != before) throw new IOException("EEPROM status changed before the protection command.");
            await bus.SendAsync([profile.Protocol.WriteEnableOpcode], 0, token).ConfigureAwait(false);
            byte enabled = await bus.StatusAsync(token).ConfigureAwait(false);
            if (enabled != (byte)(before | profile.Protocol.WelMask)) throw new IOException("EEPROM WEL or preserved status did not match protection preflight.");
            changed = true;
            await bus.SendAsync([profile.Protocol.WriteStatusOpcode, desired], 0, token).ConfigureAwait(false);
            after = await bus.ReadyAsync(token).ConfigureAwait(false);
            if (after != desired) throw new IOException($"EEPROM persistent status readback failed: expected {desired:X2}, actual {after:X2}; check hardware WP without clearing WPEN.");
        }
        catch (Exception error) { failure = error; }
        try { await bus.SendAsync([profile.Protocol.WriteDisableOpcode], 0, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
        if (failure is OperationCanceledException) throw new SpiEepromStatusCanceledException("EEPROM persistent protection cancelled.", changed, before, failure, token);
        if (failure is not null) throw new SpiEepromStatusWriteException("EEPROM persistent protection failed; status may have changed: " + failure.Message, changed, before, after, failure);
        return after!.Value;
    }

    public static Task<long> ReadAsync(SpiEepromProfile profile, long address, long length, Stream destination,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
        => TransferAsync(profile, address, length, destination, 0, spi, false, progress, token);

    public static Task<long> ProgramAsync(SpiEepromProfile profile, long address, Stream frozenImage, long imageOffset,
        long length, IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
        => TransferAsync(profile, address, length, frozenImage, imageOffset, spi, true, progress, token);

    public static async Task<long> FillFFAsync(SpiEepromProfile profile, long address, long length, IProgrammerSpiDebugger spi,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile); profile.ValidateRange(address, length);
        using var image = new MemoryStream(Enumerable.Repeat((byte)0xFF, (int)length).ToArray(), writable: false);
        return await ProgramAsync(profile, address, image, 0, length, spi, progress, token).ConfigureAwait(false);
    }

    public static async Task<long> VerifyAsync(SpiEepromProfile profile, long address, long length, Stream frozenExpected,
        long imageOffset, IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
    {
        SerialEepromChecks.Image(frozenExpected, imageOffset, length);
        frozenExpected.Position = imageOffset;
        using var compare = new SerialEepromComparisonStream(frozenExpected, address);
        return await ReadAsync(profile, address, length, compare, spi, progress, token).ConfigureAwait(false);
    }
    public static async Task<long> BlankCheckAsync(SpiEepromProfile profile, long address, long length,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
    {
        using var compare = new SerialEepromComparisonStream(null, address);
        return await ReadAsync(profile, address, length, compare, spi, progress, token).ConfigureAwait(false);
    }

    private static async Task<long> TransferAsync(SpiEepromProfile profile, long address, long length, Stream stream,
        long offset, IProgrammerSpiDebugger spi, bool write, IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(stream); ArgumentNullException.ThrowIfNull(spi);
        token.ThrowIfCancellationRequested(); profile.ValidateRange(address, length);
        if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose SPI transfers.");
        if (write && !profile.CanWrite) throw new InvalidOperationException("The selected EEPROM profile does not support programming.");
        if (write) SerialEepromChecks.Image(stream, offset, length);
        else if (!stream.CanWrite) throw new ArgumentException("The destination must be writable.", nameof(stream));
        // These exact chips are small; copying at most 32 KiB gives programming an owned stable input.
        byte[]? image = write ? new byte[(int)length] : null;
        if (image is not null) { stream.Position = offset; await stream.ReadExactlyAsync(image, token).ConfigureAwait(false); }
        long completed = 0, changed = 0, current = address;
        var bus = new Bus(profile, spi);
        Exception? failure = null;
        try
        {
            await bus.ReadyAsync(token).ConfigureAwait(false);
            while (completed < length)
            {
                current = address + completed;
                int count = (int)Math.Min(length - completed, write ? profile.PageBytes - current % profile.PageBytes : 4093);
                byte[] prefix = [write ? profile.Protocol.WriteOpcode : profile.Protocol.ReadOpcode, (byte)(current >> 8), (byte)current];
                if (write)
                {
                    byte status = await bus.ReadyAsync(token).ConfigureAwait(false);
                    if ((status & profile.Protocol.ProtectionMask) != 0) throw new IOException($"SPI EEPROM BP protection is active (status {status:X2}); no protection bits are changed.");
                    await bus.SendAsync([profile.Protocol.WriteEnableOpcode], 0, token).ConfigureAwait(false);
                    status = await bus.StatusAsync(token).ConfigureAwait(false);
                    if ((status & 3) != 2) throw new IOException("SPI EEPROM WEL was not confirmed.");
                    byte[] command = new byte[count + prefix.Length]; prefix.CopyTo(command, 0); image!.AsSpan((int)completed, count).CopyTo(command.AsSpan(3));
                    changed = completed + count;
                    await bus.SendAsync(command, 0, token).ConfigureAwait(false);
                    status = await bus.ReadyAsync(token).ConfigureAwait(false);
                    if ((status & 2) != 0) throw new IOException("SPI EEPROM write did not clear WEL.");
                    prefix[0] = profile.Protocol.ReadOpcode;
                    byte[] actual = await bus.SendAsync(prefix, count, token).ConfigureAwait(false);
                    if (!actual.AsSpan().SequenceEqual(image.AsSpan((int)completed, count))) throw new IOException($"SPI EEPROM write verification failed at 0x{current:X}.");
                }
                else
                {
                    byte[] data = await bus.SendAsync(prefix, count, token).ConfigureAwait(false);
                    await stream.WriteAsync(data, token).ConfigureAwait(false);
                }
                completed += count; progress?.Report(completed);
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error) { failure = error; }
        if (write)
        {
            try { await bus.SendAsync([profile.Protocol.WriteDisableOpcode], 0, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanup) { failure = failure is null ? cleanup : new AggregateException(failure, cleanup); }
        }
        SerialEepromChecks.ThrowFailure(failure, new(address, completed, changed, current), token);
        return completed;
    }

    private sealed class Bus(SpiEepromProfile profile, IProgrammerSpiDebugger spi)
    {
        public async Task<byte> StatusAsync(CancellationToken token)
            => (await SendAsync([profile.Protocol.ReadStatusOpcode], 1, token).ConfigureAwait(false))[0];
        public async Task<byte> ReadyAsync(CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            while (true)
            {
                byte status = await StatusAsync(token).ConfigureAwait(false);
                if ((status & profile.Protocol.BusyMask) == 0) return status;
                if (timer.ElapsedMilliseconds >= profile.Protocol.WriteTimeoutMs) throw new TimeoutException("SPI EEPROM WIP timeout.");
                await Task.Delay(1, token).ConfigureAwait(false);
            }
        }
        public async Task<byte[]> SendAsync(byte[] output, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!spi.CanDebugSpi) throw new InvalidOperationException("SPI transfers are not available.");
            if (output.Length + count > 4096) throw new ArgumentOutOfRangeException(nameof(count));
            byte[] result = await spi.ExecuteSpiTransferAsync(count == 0 ? SpiTransferKind.Write : SpiTransferKind.CommandRead,
                output, count, new SpiDebugSettings(Clock: profile.ClockIndex), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result is null || result.Length != count) throw new IOException("SPI EEPROM response length is incorrect.");
            return result;
        }
    }
}

internal static class SerialEepromChecks
{
    public static void Range(long address, long length, long capacity, int alignment)
    {
        if (address < 0 || address >= capacity || length <= 0 || length > capacity - address || address % alignment != 0 || length % alignment != 0)
            throw new ArgumentOutOfRangeException(nameof(address), "EEPROM range is empty, unaligned or outside the selected capacity.");
    }
    public static void Image(Stream image, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!image.CanRead || !image.CanSeek || offset < 0 || offset > image.Length || length <= 0 || length > image.Length - offset)
            throw new ArgumentException("A readable, seekable complete frozen EEPROM image is required.", nameof(image));
    }
    public static void ThrowFailure(Exception? error, SerialEepromOperationState state, CancellationToken token)
    {
        if (error is OperationCanceledException) throw new SerialEepromCanceledException("EEPROM operation cancelled.", state, error, token);
        if (error is not null) throw new SerialEepromOperationException($"EEPROM operation failed at 0x{state.OperationAddress:X}; {state.CompletedBytes} bytes completed, {state.PossiblyChangedBytes} may have changed: {error.Message}", state, error);
    }
}

internal sealed class SerialEepromComparisonStream(Stream? expected, long address) : Stream
{
    private long completed;
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        byte[] wanted = new byte[data.Length];
        if (expected is null) Array.Fill(wanted, (byte)0xFF); else await expected.ReadExactlyAsync(wanted, token).ConfigureAwait(false);
        for (int i = 0; i < data.Length; i++) if (wanted[i] != data.Span[i])
            throw new IOException($"EEPROM {(expected is null ? "blank-check" : "verify")} mismatch at 0x{address + completed + i:X}: expected {wanted[i]:X2}, actual {data.Span[i]:X2}.");
        completed += data.Length;
    }
}
