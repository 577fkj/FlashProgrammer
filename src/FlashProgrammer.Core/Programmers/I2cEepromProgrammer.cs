using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

/// <summary>Programming limits copied from one validated, explicitly enabled I2C EEPROM catalog entry.</summary>
public sealed class I2cEepromProgramProfile
{
    private readonly I2cEepromReadProfile addressing;

    private I2cEepromProgramProfile(ChipCatalog catalog, ChipEntry chip, I2cEepromChipProtocol protocol, int maximumClockHz, bool byteReadWrite, byte? deviceAddress7Bit)
    {
        addressing = I2cEepromReadProfile.FromCatalog(catalog, chip, maximumClockHz, byteReadWrite, deviceAddress7Bit);
        PageBytes = chip.PageBytes;
        WriteCycleTimeoutMs = protocol.WriteCycleTimeoutMs;
        Validate();
    }

    public string ChipKey => addressing.ChipKey;
    public bool ByteReadWrite => addressing.ByteReadWrite;
    public string CatalogSha256 => addressing.CatalogSha256;
    public long CapacityBytes => addressing.CapacityBytes;
    public long PageBytes { get; }
    public byte BaseAddress7Bit => addressing.BaseAddress7Bit;
    public int WordAddressBytes => addressing.WordAddressBytes;
    public int WordAddressBits => addressing.WordAddressBits;
    public int BankAddressBits => addressing.BankAddressBits;
    public int PinAddressBits => addressing.PinAddressBits;
    public int WriteCycleTimeoutMs { get; }
    public I2cSpeed Speed => addressing.Speed;
    public long BankWindowBytes => addressing.BankWindowBytes;
    public string? PageSelectStrategy => addressing.PageSelectStrategy;

    public static I2cEepromProgramProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue, bool byteReadWrite = false, byte? deviceAddress7Bit = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chip);
        if (!catalog.SelectableChips.Any(candidate => ReferenceEquals(candidate, chip)))
            throw new ArgumentException("The chip entry is not from this catalog snapshot.", nameof(chip));
        if (chip.Bus is not ("I2C_EEPROM" or "I2C_SPD") || !chip.WritesAllowed)
            throw new InvalidOperationException("The selected EEPROM profile does not support programming.");
        I2cEepromChipProtocol protocol = chip.I2cEepromProtocol
            ?? throw new NotSupportedException("The selected EEPROM has no validated programming profile.");
        if (protocol.WriteCompletion != "ack-poll")
            throw new NotSupportedException("The selected EEPROM profile does not use the supported ACK-poll algorithm.");
        return new I2cEepromProgramProfile(catalog, chip, protocol, maximumClockHz, byteReadWrite, deviceAddress7Bit);
    }

    public byte GetDeviceAddress(long memoryAddress, byte addressPins)
        => addressing.GetDeviceAddress(memoryAddress, addressPins);

    public byte[] BuildWordAddress(long memoryAddress)
        => addressing.BuildWordAddress(memoryAddress);

    internal void ValidateRange(long address, long length)
        => addressing.ValidateRange(address, length);

    internal Task SelectPageAsync(long memoryAddress, IProgrammerI2cDebugger bus, CancellationToken token)
        => addressing.SelectPageAsync(memoryAddress, bus, token);

    private void Validate()
    {
        if (PageBytes <= 0 || PageBytes > BankWindowBytes || BankWindowBytes % PageBytes != 0 || WriteCycleTimeoutMs <= 0)
            throw new NotSupportedException("The EEPROM geometry or I2C address mapping exceeds the supported bounded strategy.");
    }
}

public sealed class I2cEepromProgrammingException : IOException
{
    public I2cEepromProgrammingException(string message, long verifiedBytes, long operationAddress,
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

public sealed class I2cEepromProgrammingCanceledException : OperationCanceledException
{
    public I2cEepromProgrammingCanceledException(string message, long verifiedBytes, long operationAddress,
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

/// <summary>Page-bounded I2C EEPROM programming with ACK polling and per-chunk readback verification.</summary>
public static class I2cEepromProgrammer
{
    private const int MaximumI2cTransferBytes = 4096;
    private const int PollIntervalMs = 1;

    public static async Task<long> ProgramAsync(I2cEepromProgramProfile profile, byte addressPins,
        long address, Stream frozenImage, long imageOffset, long length, IProgrammerI2cDebugger bus,
        IProgrammerI2cAddressProbe addressProbe, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(frozenImage);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(addressProbe);
        token.ThrowIfCancellationRequested();
        profile.ValidateRange(address, length);
        ValidateImage(frozenImage, imageOffset, length);
        _ = profile.GetDeviceAddress(address, addressPins);
        if (!bus.CanDebugI2c)
            throw new InvalidOperationException("The active programmer does not expose I2C transfers.");
        if (!addressProbe.CanProbeI2cAddress)
            throw new InvalidOperationException("The active programmer cannot poll I2C address ACK.");

        long completed = 0;
        long operationAddress = address;
        bool targetMayHaveChanged = false;
        try
        {
            return await I2cEepromPageSelection.ExecuteAsync(profile.PageSelectStrategy, bus, profile.Speed, async () =>
            {
                frozenImage.Position = imageOffset;
                while (completed < length)
                {
                    token.ThrowIfCancellationRequested();
                    operationAddress = checked(address + completed);
                    byte targetAddress = profile.GetDeviceAddress(operationAddress, addressPins);
                    int pageRemaining = (int)Math.Min(profile.PageBytes - operationAddress % profile.PageBytes,
                        profile.CapacityBytes - operationAddress);
                    int transferLimit = profile.ByteReadWrite ? 1 : MaximumI2cTransferBytes - profile.WordAddressBytes - 1;
                    int count = (int)Math.Min(Math.Min(pageRemaining, length - completed), transferLimit);
                    var page = new byte[count];
                    await frozenImage.ReadExactlyAsync(page, token).ConfigureAwait(false);

                    byte[] wordAddress = profile.BuildWordAddress(operationAddress);
                    var payload = new byte[wordAddress.Length + page.Length];
                    wordAddress.CopyTo(payload, 0);
                    page.CopyTo(payload, wordAddress.Length);
                    await profile.SelectPageAsync(operationAddress, bus, token).ConfigureAwait(false);
                    targetMayHaveChanged = true;
                    await bus.WriteI2cAsync(targetAddress, payload, profile.Speed, token).ConfigureAwait(false);
                    await WaitForReadyAsync(profile, targetAddress, addressProbe, token).ConfigureAwait(false);

                    await profile.SelectPageAsync(operationAddress, bus, token).ConfigureAwait(false);
                    byte[] readback = await bus.ReadI2cAsync(targetAddress, wordAddress, count, profile.Speed, token)
                        .ConfigureAwait(false);
                    if (readback.Length != count)
                        throw new IOException($"EEPROM verification returned {readback.Length} bytes for a {count}-byte range.");
                    int mismatch = -1;
                    for (int i = 0; i < count; i++)
                        if (page[i] != readback[i]) { mismatch = i; break; }
                    if (mismatch >= 0)
                        throw new IOException($"EEPROM verification failed at 0x{operationAddress + mismatch:X8}: expected 0x{page[mismatch]:X2}, actual 0x{readback[mismatch]:X2}.");

                    completed += count;
                    progress?.Report(completed);
                }
                token.ThrowIfCancellationRequested();
                return completed;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            throw new I2cEepromProgrammingCanceledException(
                $"EEPROM programming cancelled after verifying {completed:N0} bytes at 0x{operationAddress:X8}; target may have changed.",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error, token);
        }
        catch (Exception error)
        {
            throw new I2cEepromProgrammingException(
                $"EEPROM programming failed after verifying {completed:N0} bytes at 0x{operationAddress:X8}; target may have changed: {error.Message}",
                completed, operationAddress, targetMayHaveChanged || completed != 0, error);
        }
    }

    private static async Task WaitForReadyAsync(I2cEepromProgramProfile profile, byte address,
        IProgrammerI2cAddressProbe probe, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (await probe.ProbeI2cAddressAsync(address, profile.Speed, token).ConfigureAwait(false))
                return;
            if (timer.ElapsedMilliseconds >= profile.WriteCycleTimeoutMs)
                throw new TimeoutException($"EEPROM at I2C address 0x{address:X2} did not acknowledge within {profile.WriteCycleTimeoutMs} ms.");
            await Task.Delay(PollIntervalMs, token).ConfigureAwait(false);
        }
    }

    private static void ValidateImage(Stream image, long offset, long length)
    {
        if (!image.CanRead || !image.CanSeek || offset < 0 || length <= 0 || offset > image.Length || length > image.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "The EEPROM source must be a readable, seekable stream containing the complete requested image range.");
    }
}
