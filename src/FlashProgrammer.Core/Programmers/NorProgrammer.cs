using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public enum NorAddressStrategy { ThreeByte, DedicatedFourByteOpcodes }

public sealed record NorEraseOperation(long SizeBytes, byte Opcode, int TimeoutMs);

/// <summary>One complete SPI chip-select transaction. A non-empty output prefix precedes input under the same CS.</summary>
public delegate Task<byte[]> NorSpiTransaction(byte[] output, int inputLength, CancellationToken token);

/// <summary>Programming metadata copied from a protocol-validated NOR catalog entry.</summary>
public sealed class NorProgramProfile
{
    private static readonly (byte Index, int Hertz)[] ClockOptions =
        [(0, 60_000_000), (1, 30_000_000), (2, 15_000_000), (3, 7_500_000),
         (4, 3_750_000), (5, 1_875_000), (6, 937_500), (7, 468_750)];

    private NorProgramProfile(ChipCatalog catalog, ChipEntry chip, NorChipProtocol protocol, int maximumClockHz)
    {
        Chip = chip;
        ChipKey = chip.Key;
        CatalogSha256 = catalog.Sha256;
        CapacityBytes = chip.CapacityBytes;
        PageBytes = chip.PageBytes;
        ClockHz = Math.Min(chip.ClockHz, maximumClockHz);
        (ClockIndex, ActualClockHz) = SelectClock(ClockHz);
        AddressStrategy = protocol.AddressStrategy switch
        {
            "3-byte" => NorAddressStrategy.ThreeByte,
            "4-byte-opcodes" => NorAddressStrategy.DedicatedFourByteOpcodes,
            _ => throw new NotSupportedException($"Unsupported NOR address strategy '{protocol.AddressStrategy}'.")
        };
        ReadOpcode = protocol.ReadOpcode;
        ProgramOpcode = protocol.ProgramOpcode;
        WriteEnableOpcode = protocol.WriteEnableOpcode;
        ReadStatusOpcode = protocol.ReadStatusOpcode;
        BusyMask = protocol.BusyMask;
        WelMask = protocol.WelMask;
        ProgramTimeoutMs = protocol.ProgramTimeoutMs;
        EraseOperations = Array.AsReadOnly(protocol.EraseTypes
            .Select(erase => new NorEraseOperation(erase.SizeBytes, erase.Opcode, erase.TimeoutMs)).ToArray());

        Validate();
    }

    public string ChipKey { get; }
    internal ChipEntry Chip { get; }
    public string CatalogSha256 { get; }
    public long CapacityBytes { get; }
    public long PageBytes { get; }
    public int ClockHz { get; }
    public byte ClockIndex { get; }
    public int ActualClockHz { get; }
    public NorAddressStrategy AddressStrategy { get; }
    public byte ReadOpcode { get; }
    public byte ProgramOpcode { get; }
    public byte WriteEnableOpcode { get; }
    public byte ReadStatusOpcode { get; }
    public byte BusyMask { get; }
    public byte WelMask { get; }
    public int ProgramTimeoutMs { get; }
    public IReadOnlyList<NorEraseOperation> EraseOperations { get; }
    public NorReadCommand ReadCommand => AddressStrategy == NorAddressStrategy.ThreeByte
        ? NorReadCommand.Read03 : NorReadCommand.Read13;

    internal static (byte Index, int Hertz) SelectClock(int clockHz)
    {
        var clock = ClockOptions.FirstOrDefault(option => option.Hertz <= clockHz);
        if (clock.Hertz == 0)
            throw new NotSupportedException($"The CH347 standard SPI clock cannot stay at or below the selected {clockHz} Hz NOR clock.");
        return clock;
    }

    public static NorProgramProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chip);
        if (!catalog.Chips.Any(candidate => ReferenceEquals(candidate, chip)))
            throw new ArgumentException("The chip entry is not from this catalog snapshot.", nameof(chip));
        if (!chip.WritesAllowed)
            throw new InvalidOperationException(chip.WriteBlockedReason);
        return new NorProgramProfile(catalog, chip, chip.NorProtocol
            ?? throw new NotSupportedException("The selected chip has no supported SPI NOR programming profile."), maximumClockHz);
    }

    internal int AddressBytes => AddressStrategy == NorAddressStrategy.ThreeByte ? 3 : 4;
    internal long AddressLimit => AddressStrategy == NorAddressStrategy.ThreeByte ? 1L << 24 : 1L << 32;

    internal void ValidateRange(long address, long length)
    {
        if (address < 0 || address >= CapacityBytes || length <= 0 || length > CapacityBytes - address)
            throw new ArgumentOutOfRangeException(nameof(address), "The requested NOR range must be nonempty and within the selected chip capacity.");
    }

    internal byte[] BuildAddressPrefix(byte opcode, uint address)
    {
        if (address >= AddressLimit)
            throw new ArgumentOutOfRangeException(nameof(address), "Address exceeds the selected NOR command's address range.");
        var prefix = new byte[AddressBytes + 1];
        prefix[0] = opcode;
        for (int i = AddressBytes; i > 0; i--)
        {
            prefix[i] = (byte)address;
            address >>= 8;
        }
        return prefix;
    }

    private void Validate()
    {
        long addressLimit = AddressLimit;
        bool fourByte = AddressStrategy == NorAddressStrategy.DedicatedFourByteOpcodes;
        if (CapacityBytes <= 0 || CapacityBytes > addressLimit || PageBytes <= 0 ||
            PageBytes > 4096 - AddressBytes - 1 || CapacityBytes % PageBytes != 0)
            throw new NotSupportedException("NOR capacity or page geometry exceeds the bounded SPI programming strategy.");
        if (ReadOpcode != (fourByte ? 0x13 : 0x03) || ProgramOpcode != (fourByte ? 0x12 : 0x02) ||
            WriteEnableOpcode != 0x06 || ReadStatusOpcode != 0x05 || BusyMask == 0 || WelMask == 0 ||
            (BusyMask & WelMask) != 0 || ProgramTimeoutMs <= 0)
            throw new NotSupportedException("The NOR programming commands do not match the supported uniform SPI profile.");
        if (EraseOperations.Count == 0 || EraseOperations.Select(erase => erase.SizeBytes).Distinct().Count() != EraseOperations.Count)
            throw new NotSupportedException("The NOR profile has no unique supported erase operations.");

        foreach (NorEraseOperation erase in EraseOperations)
        {
            byte expectedOpcode = erase.SizeBytes switch
            {
                4096 => fourByte ? (byte)0x21 : (byte)0x20,
                32768 => fourByte ? (byte)0x5C : (byte)0x52,
                65536 => fourByte ? (byte)0xDC : (byte)0xD8,
                _ => 0
            };
            if (expectedOpcode == 0 || erase.Opcode != expectedOpcode || erase.TimeoutMs <= 0 ||
                erase.SizeBytes % PageBytes != 0 || CapacityBytes % erase.SizeBytes != 0)
                throw new NotSupportedException("A NOR erase operation does not match the supported uniform SPI profile.");
        }
    }
}

public sealed class NorProgrammingException : IOException
{
    public NorProgrammingException(string message, long verifiedBytes, long operationAddress,
        bool targetMayHaveChanged, Exception innerException) : base(message, innerException)
    {
        VerifiedBytes = verifiedBytes;
        OperationAddress = operationAddress;
        TargetMayHaveChanged = targetMayHaveChanged;
    }

    public long VerifiedBytes { get; }
    public long OperationAddress { get; }
    public bool TargetMayHaveChanged { get; }
}

public sealed class NorProgrammingCanceledException : OperationCanceledException
{
    public NorProgrammingCanceledException(string message, long verifiedBytes, long operationAddress,
        bool targetMayHaveChanged, Exception innerException, CancellationToken token)
        : base(message, innerException, token)
    {
        VerifiedBytes = verifiedBytes;
        OperationAddress = operationAddress;
        TargetMayHaveChanged = targetMayHaveChanged;
    }

    public long VerifiedBytes { get; }
    public long OperationAddress { get; }
    public bool TargetMayHaveChanged { get; }
}

/// <summary>
/// Bounded uniform SPI NOR page programming and explicit aligned erase. The caller must hold the device operation lease
/// and keep the seekable image unchanged until ProgramAsync completes.
/// </summary>
public static class NorProgrammer
{
    private const int ReadChunkBytes = NorReadPlan.ChunkBytes;
    private const int WriteLimitBytes = 4096;

    /// <summary>Programs bytes without erasing. All 0-to-1 changes are checked before the first write.</summary>
    public static async Task<long> ProgramAsync(NorProgramProfile profile, long address, Stream frozenImage,
        long imageOffset, long length, NorSpiTransaction transaction,
        Func<uint, int, CancellationToken, Task<byte[]>> readMemory, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(frozenImage);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(readMemory);
        token.ThrowIfCancellationRequested();
        profile.ValidateRange(address, length);
        ValidateImage(frozenImage, imageOffset, length);

        await WaitUntilReadyAsync(profile, transaction, profile.ProgramTimeoutMs, token).ConfigureAwait(false);
        var expected = new byte[ReadChunkBytes];
        long checkedBytes = 0;
        frozenImage.Position = imageOffset;
        while (checkedBytes < length)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(expected.Length, length - checkedBytes);
            await frozenImage.ReadExactlyAsync(expected.AsMemory(0, count), token).ConfigureAwait(false);
            uint targetAddress = checked((uint)(address + checkedBytes));
            byte[] actual = await ReadMemoryAsync(readMemory, profile.ReadCommand, targetAddress, count, token).ConfigureAwait(false);
            for (int i = 0; i < count; i++)
                if ((actual[i] & expected[i]) != expected[i])
                    throw new InvalidOperationException($"NOR address 0x{targetAddress + (uint)i:X8} needs erase before programming; no data was written.");
            checkedBytes += count;
        }

        frozenImage.Position = imageOffset;
        long completed = 0;
        long operationAddress = address;
        bool targetMayHaveChanged = false;
        try
        {
            while (completed < length)
            {
                token.ThrowIfCancellationRequested();
                uint pageAddress = checked((uint)(address + completed));
                int pageLength = (int)Math.Min(profile.PageBytes - pageAddress % profile.PageBytes, length - completed);
                var page = new byte[pageLength];
                await frozenImage.ReadExactlyAsync(page, token).ConfigureAwait(false);
                operationAddress = pageAddress;
                if (page.Any(value => value != 0xFF))
                {
                    await WaitUntilReadyAsync(profile, transaction, profile.ProgramTimeoutMs, token).ConfigureAwait(false);
                    await WriteEnableAsync(profile, transaction, token).ConfigureAwait(false);
                    byte status = await ReadStatusAsync(profile, transaction, token).ConfigureAwait(false);
                    if ((status & profile.BusyMask) != 0 || (status & profile.WelMask) == 0)
                        throw new IOException($"NOR write-enable was not confirmed at 0x{pageAddress:X8} (status 0x{status:X2}).");

                    byte[] prefix = profile.BuildAddressPrefix(profile.ProgramOpcode, pageAddress);
                    var command = new byte[prefix.Length + pageLength];
                    prefix.CopyTo(command, 0);
                    page.CopyTo(command, prefix.Length);
                    targetMayHaveChanged = true;
                    await SendAsync(transaction, command, 0, token).ConfigureAwait(false);
                    await WaitUntilReadyAsync(profile, transaction, profile.ProgramTimeoutMs, token).ConfigureAwait(false);
                    byte[] readback = await ReadMemoryAsync(readMemory, profile.ReadCommand, pageAddress, pageLength, token).ConfigureAwait(false);
                    int mismatch = -1;
                    for (int i = 0; i < page.Length; i++)
                        if (page[i] != readback[i]) { mismatch = i; break; }
                    if (mismatch >= 0)
                        throw new IOException($"NOR verification failed at 0x{pageAddress + (uint)mismatch:X8}: expected 0x{page[mismatch]:X2}, actual 0x{readback[mismatch]:X2}.");
                }

                completed += pageLength;
                progress?.Report(completed);
            }
            token.ThrowIfCancellationRequested();
            return completed;
        }
        catch (OperationCanceledException error)
        {
            throw new NorProgrammingCanceledException(
                $"NOR programming cancelled after verifying {completed:N0} bytes; target at 0x{operationAddress:X8} may have changed.",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error, token);
        }
        catch (Exception error)
        {
            throw new NorProgrammingException(
                $"NOR programming failed after verifying {completed:N0} bytes at 0x{operationAddress:X8}; target may have changed: {error.Message}",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error);
        }
    }

    /// <summary>Uses mode 0 and the highest standard CH347 SPI clock not exceeding the NOR profile's selected clock.</summary>
    public static Task<long> ProgramAsync(NorProgramProfile profile, long address, Stream frozenImage,
        long imageOffset, long length, IProgrammerSpiDebugger spi, IProgrammerNorMemoryReader memoryReader,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(spi);
        ArgumentNullException.ThrowIfNull(memoryReader);
        if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose the complete SPI transfer API.");
        if (!memoryReader.CanReadNorMemory) throw new InvalidOperationException("The active programmer does not expose bounded NOR reads for preflight and verification.");
        NorSpiTransaction transaction = CreateTransaction(spi, profile.ClockIndex);
        return ProgramAsync(profile, address, frozenImage, imageOffset, length, transaction,
            (targetAddress, count, cancellationToken) => memoryReader.ReadNorMemoryAsync(profile.ReadCommand,
                targetAddress, count, cancellationToken, profile.ClockIndex), progress, token);
    }

    /// <summary>Erases only the exact requested range; its start and length must be erase-unit aligned.</summary>
    public static async Task<long> EraseAsync(NorProgramProfile profile, long address, long length,
        NorEraseOperation eraseOperation, NorSpiTransaction transaction,
        Func<uint, int, CancellationToken, Task<byte[]>> readMemory, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(eraseOperation);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(readMemory);
        token.ThrowIfCancellationRequested();
        profile.ValidateRange(address, length);
        if (!profile.EraseOperations.Contains(eraseOperation))
            throw new ArgumentException("The erase operation is not part of the selected chip profile.", nameof(eraseOperation));
        if (address % eraseOperation.SizeBytes != 0 || length % eraseOperation.SizeBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(address), "The requested erase range must align exactly to the selected erase size.");

        long completed = 0;
        long operationAddress = address;
        bool targetMayHaveChanged = false;
        try
        {
            while (completed < length)
            {
                token.ThrowIfCancellationRequested();
                uint blockAddress = checked((uint)(address + completed));
                operationAddress = blockAddress;
                await WaitUntilReadyAsync(profile, transaction, eraseOperation.TimeoutMs, token).ConfigureAwait(false);
                await WriteEnableAsync(profile, transaction, token).ConfigureAwait(false);
                byte status = await ReadStatusAsync(profile, transaction, token).ConfigureAwait(false);
                if ((status & profile.BusyMask) != 0 || (status & profile.WelMask) == 0)
                    throw new IOException($"NOR write-enable was not confirmed at 0x{blockAddress:X8} (status 0x{status:X2}).");

                byte[] command = profile.BuildAddressPrefix(eraseOperation.Opcode, blockAddress);
                targetMayHaveChanged = true;
                await SendAsync(transaction, command, 0, token).ConfigureAwait(false);
                await WaitUntilReadyAsync(profile, transaction, eraseOperation.TimeoutMs, token).ConfigureAwait(false);
                await VerifyErasedAsync(profile, blockAddress, eraseOperation.SizeBytes, readMemory, token).ConfigureAwait(false);
                completed += eraseOperation.SizeBytes;
                progress?.Report(completed);
            }
            token.ThrowIfCancellationRequested();
            return completed;
        }
        catch (OperationCanceledException error)
        {
            throw new NorProgrammingCanceledException(
                $"NOR erase cancelled after verifying {completed:N0} bytes; target at 0x{operationAddress:X8} may have changed.",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error, token);
        }
        catch (Exception error)
        {
            throw new NorProgrammingException(
                $"NOR erase failed after verifying {completed:N0} bytes at 0x{operationAddress:X8}; target may have changed: {error.Message}",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error);
        }
    }

    /// <summary>Uses mode 0 and the highest standard CH347 SPI clock not exceeding the NOR profile's selected clock.</summary>
    public static Task<long> EraseAsync(NorProgramProfile profile, long address, long length,
        NorEraseOperation eraseOperation, IProgrammerSpiDebugger spi, IProgrammerNorMemoryReader memoryReader,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(spi);
        ArgumentNullException.ThrowIfNull(memoryReader);
        if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose the complete SPI transfer API.");
        if (!memoryReader.CanReadNorMemory) throw new InvalidOperationException("The active programmer does not expose bounded NOR reads for verification.");
        NorSpiTransaction transaction = CreateTransaction(spi, profile.ClockIndex);
        return EraseAsync(profile, address, length, eraseOperation, transaction,
            (targetAddress, count, cancellationToken) => memoryReader.ReadNorMemoryAsync(profile.ReadCommand,
                targetAddress, count, cancellationToken, profile.ClockIndex), progress, token);
    }

    private static NorSpiTransaction CreateTransaction(IProgrammerSpiDebugger spi, byte clockIndex)
    {
        var settings = new SpiDebugSettings(Mode: 0, Clock: clockIndex, LsbFirst: false, ChipSelect: 0, ReadOutputDefault: 0xFF);
        return async (output, inputLength, token) =>
        {
            if (inputLength == 0)
                return await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, output, 0, settings, token).ConfigureAwait(false);
            if (output.Length + (long)inputLength > 4096)
                throw new ArgumentOutOfRangeException(nameof(inputLength), "NOR status transaction exceeds the full-duplex transfer limit.");

            byte[] frame = new byte[output.Length + inputLength];
            Array.Fill(frame, settings.ReadOutputDefault);
            output.CopyTo(frame, 0);
            byte[] response = await spi.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, frame, frame.Length, settings, token)
                .ConfigureAwait(false);
            if (response is null || response.Length != frame.Length)
                throw new InvalidDataException($"NOR status transaction returned {response?.Length ?? 0} full-duplex bytes; expected {frame.Length}.");
            return response.AsSpan(output.Length, inputLength).ToArray();
        };
    }

    private static void ValidateImage(Stream image, long offset, long length)
    {
        if (!image.CanRead || !image.CanSeek)
            throw new ArgumentException("The programming image must be a readable, seekable frozen stream.", nameof(image));
        if (offset < 0 || offset > image.Length || length > image.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "The image range does not contain the selected byte count.");
    }

    private static async Task WriteEnableAsync(NorProgramProfile profile, NorSpiTransaction transaction, CancellationToken token)
        => await SendAsync(transaction, [profile.WriteEnableOpcode], 0, token).ConfigureAwait(false);

    private static async Task SendAsync(NorSpiTransaction transaction, byte[] output, int inputLength, CancellationToken token)
    {
        if (output.Length > WriteLimitBytes || inputLength < 0 || inputLength > ReadChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(output), "SPI NOR operation exceeds the bounded transfer size.");
        token.ThrowIfCancellationRequested();
        byte[] result = await transaction(output, inputLength, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is null || result.Length != inputLength)
            throw new InvalidDataException($"SPI transaction returned {result?.Length ?? 0} bytes; expected {inputLength}.");
    }

    private static async Task<byte> ReadStatusAsync(NorProgramProfile profile, NorSpiTransaction transaction, CancellationToken token)
    {
        byte[] result = await transaction([profile.ReadStatusOpcode], 1, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is null || result.Length != 1)
            throw new InvalidDataException($"NOR status read returned {result?.Length ?? 0} bytes; expected 1.");
        return result[0];
    }

    private static async Task WaitUntilReadyAsync(NorProgramProfile profile, NorSpiTransaction transaction,
        int timeoutMs, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        int polls = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte status = await ReadStatusAsync(profile, transaction, token).ConfigureAwait(false);
            if ((status & profile.BusyMask) == 0) return;
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= timeoutMs)
                throw new TimeoutException($"NOR remained busy for {timeoutMs} ms (status 0x{status:X2}).");
            if (++polls >= 3) await Task.Delay(1, token).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadMemoryAsync(Func<uint, int, CancellationToken, Task<byte[]>> readMemory,
        NorReadCommand command, uint address, int length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] data = await readMemory(address, length, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (data is null || data.Length != length)
            throw new InvalidDataException($"NOR read returned {data?.Length ?? 0} bytes; expected {length}.");
        _ = NorReadPlan.BuildPrefix(command, address, length);
        return data;
    }

    private static async Task VerifyErasedAsync(NorProgramProfile profile, uint address, long length,
        Func<uint, int, CancellationToken, Task<byte[]>> readMemory, CancellationToken token)
    {
        long verified = 0;
        while (verified < length)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(ReadChunkBytes, length - verified);
            uint chunkAddress = checked((uint)(address + verified));
            byte[] data = await ReadMemoryAsync(readMemory, profile.ReadCommand, chunkAddress, count, token).ConfigureAwait(false);
            int mismatch = Array.FindIndex(data, value => value != 0xFF);
            if (mismatch >= 0)
                throw new IOException($"NOR erase verification failed at 0x{chunkAddress + (uint)mismatch:X8}: expected 0xFF, actual 0x{data[mismatch]:X2}.");
            verified += count;
        }
    }
}
