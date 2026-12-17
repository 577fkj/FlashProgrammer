using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

/// <summary>Read-only address mapping from a validated, manually selected EEPROM catalog entry; ACK is not a model ID.</summary>
public sealed class I2cEepromReadProfile
{
    private I2cEepromReadProfile(ChipCatalog catalog, ChipEntry chip, I2cEepromChipProtocol protocol, int maximumClockHz, bool byteReadWrite, byte? deviceAddress7Bit)
    {
        ChipKey = chip.Key;
        ByteReadWrite = byteReadWrite;
        CatalogSha256 = catalog.Sha256;
        CapacityBytes = chip.CapacityBytes;
        ControlByteAddressBits = protocol.ControlByteAddressBits;
        PageSelectStrategy = protocol.PageSelectStrategy;
        BaseAddress7Bit = deviceAddress7Bit.HasValue
            ? (byte)(deviceAddress7Bit.Value & ~((1 << (protocol.BankAddressBits + protocol.PinAddressBits)) - 1))
            : protocol.BaseAddress7Bit;
        WordAddressBytes = protocol.WordAddressBytes;
        WordAddressBits = protocol.WordAddressBits;
        BankAddressBits = protocol.BankAddressBits;
        PinAddressBits = protocol.PinAddressBits;
        BankAddressShift = protocol.BankBitsLow ? 0 : PinAddressBits;
        PinAddressShift = protocol.BankBitsLow ? BankAddressBits : 0;
        int clockHz = Math.Min(chip.ClockHz, maximumClockHz);
        Speed = clockHz >= 750_000 ? I2cSpeed.KHz750
            : clockHz >= 400_000 ? I2cSpeed.KHz400
            : clockHz >= 100_000 ? I2cSpeed.KHz100
            : clockHz >= 20_000 ? I2cSpeed.KHz20
            : throw new NotSupportedException("The selected EEPROM clock is below the CH347 I2C speed range.");
        Validate();
        if (deviceAddress7Bit.HasValue) _ = GetAddressPins(deviceAddress7Bit.Value);
    }

    public string ChipKey { get; }
    public bool ByteReadWrite { get; }
    public string CatalogSha256 { get; }
    public long CapacityBytes { get; }
    public byte BaseAddress7Bit { get; }
    public int WordAddressBytes { get; }
    public int WordAddressBits { get; }
    public int BankAddressBits { get; }
    public int PinAddressBits { get; }
    public int BankAddressShift { get; }
    public int PinAddressShift { get; }
    public int ControlByteAddressBits { get; }
    public string? PageSelectStrategy { get; }
    public I2cSpeed Speed { get; }
    public long BankWindowBytes => 1L << (ControlByteAddressBits == 0 ? WordAddressBits : ControlByteAddressBits);

    public static I2cEepromReadProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue, bool byteReadWrite = false, byte? deviceAddress7Bit = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chip);
        if (!catalog.SelectableChips.Any(candidate => ReferenceEquals(candidate, chip)))
            throw new ArgumentException("The chip entry is not from this catalog snapshot.", nameof(chip));
        if (chip.Bus is not ("I2C_EEPROM" or "I2C_SPD"))
            throw new NotSupportedException("The selected chip is not an I2C EEPROM.");
        if (byteReadWrite && chip.I2cOptions?.ByteReadWrite != true)
            throw new NotSupportedException("Byte R/W is not configured for this chip.");
        if (deviceAddress7Bit.HasValue && chip.I2cOptions?.Address != true)
            throw new NotSupportedException("Device address configuration is not enabled for this chip.");
        if (deviceAddress7Bit.HasValue && chip.I2cEepromProtocol?.ControlByteAddressBits != 0)
            throw new NotSupportedException("Control-byte addressed EEPROMs have no configurable device address.");
        return new I2cEepromReadProfile(catalog, chip, chip.I2cEepromProtocol
            ?? throw new NotSupportedException("The selected EEPROM has no validated address profile."), maximumClockHz, byteReadWrite, deviceAddress7Bit);
    }

    public byte GetDeviceAddress(long memoryAddress, byte addressPins)
    {
        if (memoryAddress < 0 || memoryAddress >= CapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(memoryAddress));
        if (addressPins >= 1 << PinAddressBits)
            throw new ArgumentOutOfRangeException(nameof(addressPins), "Address-pin value exceeds the selected EEPROM profile.");
        if (ControlByteAddressBits != 0) return checked((byte)memoryAddress);
        long bank = PageSelectStrategy is null ? memoryAddress / BankWindowBytes : 0;
        return checked((byte)(BaseAddress7Bit | (bank << BankAddressShift) | ((long)addressPins << PinAddressShift)));
    }

    public byte GetAddressPins(byte address7Bit)
    {
        byte pins = (byte)((address7Bit >> PinAddressShift) & ((1 << PinAddressBits) - 1));
        if (GetDeviceAddress(0, pins) != address7Bit)
            throw new ArgumentOutOfRangeException(nameof(address7Bit), "The address must select bank zero and match the chip's fixed address bits.");
        return pins;
    }

    public byte[] BuildWordAddress(long memoryAddress)
    {
        if (memoryAddress < 0 || memoryAddress >= CapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(memoryAddress));
        long wordAddress = memoryAddress % BankWindowBytes;
        var bytes = new byte[WordAddressBytes];
        for (int i = WordAddressBytes - 1; i >= 0; i--)
        {
            bytes[i] = (byte)wordAddress;
            wordAddress >>= 8;
        }
        return bytes;
    }

    internal void ValidateRange(long address, long length)
    {
        if (address < 0 || address >= CapacityBytes || length <= 0 || length > CapacityBytes - address)
            throw new ArgumentOutOfRangeException(nameof(address), "The requested EEPROM range must be nonempty and within the selected chip capacity.");
    }

    internal Task SelectPageAsync(long memoryAddress, IProgrammerI2cDebugger bus, CancellationToken token)
        => PageSelectStrategy is null ? Task.CompletedTask
            : bus.WriteI2cAsync(checked((byte)(0x36 + memoryAddress / BankWindowBytes)), [0, 0], Speed, token);

    private void Validate()
    {
        if (PageSelectStrategy is not null && (PageSelectStrategy != "spd-256" ||
            CapacityBytes != 512 || BaseAddress7Bit != 0x50 || WordAddressBytes != 1 ||
            WordAddressBits != 8 || BankAddressBits != 0 || PinAddressBits != 3 || ControlByteAddressBits != 0))
            throw new NotSupportedException("SPD page selection requires two 256-byte windows and three device-address pins.");
        if (ControlByteAddressBits != 0)
        {
            if (ControlByteAddressBits != 7 || CapacityBytes != 128 || BaseAddress7Bit != 0 ||
                WordAddressBytes != 0 || WordAddressBits != 0 || BankAddressBits != 0 || PinAddressBits != 0)
                throw new NotSupportedException("The control-byte address profile requires seven memory-address bits and no separate address bytes or pins.");
            return;
        }
        if (WordAddressBytes is < 1 or > 2 || WordAddressBits < 1 || WordAddressBits > WordAddressBytes * 8 ||
            BankAddressBits < 0 || PinAddressBits < 0 || BankAddressBits + PinAddressBits > 3)
            throw new NotSupportedException("The EEPROM address widths exceed the supported bounded strategy.");
        long bankCount = 1L << BankAddressBits;
        long pinLimit = 1L << PinAddressBits;
        if (CapacityBytes <= 0 || CapacityBytes != checked(BankWindowBytes * bankCount * (PageSelectStrategy is null ? 1 : 2)) ||
            BaseAddress7Bit < 0x08 || BaseAddress7Bit > 0x77 ||
            (BaseAddress7Bit & ((1 << (BankAddressBits + PinAddressBits)) - 1)) != 0 ||
            BaseAddress7Bit + (bankCount - 1) * pinLimit + pinLimit - 1 > 0x77)
            throw new NotSupportedException("The EEPROM capacity or I2C address mapping exceeds the supported bounded strategy.");
    }
}

public sealed class I2cEepromReadException : IOException
{
    public I2cEepromReadException(string message, long bytesWritten, long operationAddress, Exception innerException)
        : base(message, innerException)
    {
        BytesWritten = bytesWritten;
        OperationAddress = operationAddress;
    }

    public long BytesWritten { get; }
    public long OperationAddress { get; }
}

public sealed class I2cEepromReadCanceledException : OperationCanceledException
{
    public I2cEepromReadCanceledException(string message, long bytesWritten, long operationAddress,
        Exception innerException, CancellationToken token) : base(message, innerException, token)
    {
        BytesWritten = bytesWritten;
        OperationAddress = operationAddress;
    }

    public long BytesWritten { get; }
    public long OperationAddress { get; }
}

/// <summary>Read-only, bounded streaming. The caller holds the device-operation lease and owns partial output.</summary>
public static class I2cEepromReader
{
    private const int ReadRetryCount = 3;
    private const int ReadRetryDelayMs = 8;

    public static async Task<long> ReadAsync(I2cEepromReadProfile profile, byte addressPins,
        long address, long length, Stream destination, IProgrammerI2cDebugger bus,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(bus);
        token.ThrowIfCancellationRequested();
        profile.ValidateRange(address, length);
        _ = profile.GetDeviceAddress(address, addressPins);
        if (!destination.CanWrite)
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        if (!bus.CanDebugI2c)
            throw new InvalidOperationException("The active programmer does not expose I2C transfers.");

        long completed = 0;
        long operationAddress = address;
        try
        {
            return await I2cEepromPageSelection.ExecuteAsync(profile.PageSelectStrategy, bus, profile.Speed, async () =>
            {
                while (completed < length)
                {
                    token.ThrowIfCancellationRequested();
                    operationAddress = address + completed;
                    // Leave native response space for slave ACK bytes and USB framing.
                    int count = (int)Math.Min(profile.ByteReadWrite ? 1 : 256, Math.Min(length - completed,
                        profile.BankWindowBytes - operationAddress % profile.BankWindowBytes));
                    byte[] data;
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            // Resend the requested memory address for every transfer attempt.
                            await profile.SelectPageAsync(operationAddress, bus, token).ConfigureAwait(false);
                            data = await bus.ReadI2cAsync(profile.GetDeviceAddress(operationAddress, addressPins),
                                profile.BuildWordAddress(operationAddress), count, profile.Speed, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (data is null || data.Length != count)
                                throw new IOException($"EEPROM read returned {data?.Length ?? 0} bytes for a {count}-byte range.");
                            await profile.SelectPageAsync(operationAddress, bus, token).ConfigureAwait(false);
                            byte[] comparison = await bus.ReadI2cAsync(profile.GetDeviceAddress(operationAddress, addressPins),
                                profile.BuildWordAddress(operationAddress), count, profile.Speed, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (comparison is null || comparison.Length != count)
                                throw new IOException($"EEPROM read returned {comparison?.Length ?? 0} bytes for a {count}-byte range.");
                            if (!data.AsSpan().SequenceEqual(comparison))
                                throw new IOException($"EEPROM read returned inconsistent data at 0x{operationAddress:X8}.");
                            break;
                        }
                        catch (IOException) when (attempt < ReadRetryCount)
                        {
                            await Task.Delay(ReadRetryDelayMs, token).ConfigureAwait(false);
                        }
                    }
                    await destination.WriteAsync(data, token).ConfigureAwait(false);
                    completed += count;
                    progress?.Report(completed);
                }
                token.ThrowIfCancellationRequested();
                return completed;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            throw new I2cEepromReadCanceledException(
                $"EEPROM read cancelled after {completed:N0} bytes at 0x{operationAddress:X8}.",
                completed, operationAddress, error, token);
        }
        catch (Exception error)
        {
            throw new I2cEepromReadException(
                $"EEPROM read failed after {completed:N0} bytes at 0x{operationAddress:X8}: {error.Message}",
                completed, operationAddress, error);
        }
    }
}
