namespace FlashProgrammer.Core.Programmers;

/// <summary>Only implemented read-only address strategies; no arbitrary command or mode change.</summary>
public enum NorReadCommand { Read03 = 3, Read13 = 0x13 }

/// <summary>Frozen configuration evidence and bounds for one explicit read operation.</summary>
public sealed class NorReadPlan
{
    public const int ChunkBytes = 64 * 1024;
    public NorReadPlan(string chipKey, string catalogSha256, long capacityBytes, long address, long length, NorReadCommand command,
        int clockHz = 468750)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chipKey);
        if (catalogSha256 is null || catalogSha256.Length != 64 || !catalogSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA-256 catalog snapshot is required.", nameof(catalogSha256));
        long limit = AddressLimit(command);
        if (capacityBytes <= 0 || capacityBytes > limit) throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (address < 0 || address >= capacityBytes) throw new ArgumentOutOfRangeException(nameof(address));
        if (length <= 0 || length > capacityBytes - address) throw new ArgumentOutOfRangeException(nameof(length));
        (ClockIndex, ActualClockHz) = NorProgramProfile.SelectClock(clockHz);
        ChipKey = chipKey;
        CatalogSha256 = catalogSha256;
        CapacityBytes = capacityBytes;
        Address = address;
        Length = length;
        Command = command;
    }

    public string ChipKey { get; }
    public string CatalogSha256 { get; }
    public long CapacityBytes { get; }
    public long Address { get; }
    public long Length { get; }
    public NorReadCommand Command { get; }
    public byte ClockIndex { get; }
    public int ActualClockHz { get; }

    public static long AddressLimit(NorReadCommand command) => command switch
    {
        NorReadCommand.Read03 => 1L << 24,
        NorReadCommand.Read13 => 1L << 32,
        _ => throw new ArgumentOutOfRangeException(nameof(command), "Only 03/3-byte and 13/dedicated-4-byte reads are implemented.")
    };

    /// <summary>One transaction prefix, big-endian address. Validates before allocation or native access.</summary>
    public static byte[] BuildPrefix(NorReadCommand command, uint address, int length)
    {
        long limit = AddressLimit(command);
        if (length <= 0 || length > ChunkBytes || address >= limit || length > limit - address)
            throw new ArgumentOutOfRangeException(nameof(length), "Read must be 1..64 KiB within the command's address range.");
        int addressBytes = command == NorReadCommand.Read03 ? 3 : 4;
        byte[] prefix = new byte[addressBytes + 1];
        prefix[0] = (byte)command;
        for (int i = addressBytes; i > 0; i--) { prefix[i] = (byte)address; address >>= 8; }
        return prefix;
    }
}
