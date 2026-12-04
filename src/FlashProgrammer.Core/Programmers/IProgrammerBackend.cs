namespace FlashProgrammer.Core.Programmers;

[Flags]
public enum ProgrammerFunctions
{
    None = 0,
    Spi = 1,
    I2c = 2,
    Jtag = 4,
    Gpio = 8,
    Uart = 16
}

/// <summary>Detected interface capabilities, not chip/electrical/algorithm qualification.</summary>
public sealed record ProgrammerDevice(string BackendId, uint Index, string Identity, string Name,
    ProgrammerFunctions Functions, bool CapabilitiesKnown, string Details)
{
    public string DisplayName => $"{Name} [{Index}] · {(CapabilitiesKnown ? Functions.ToString() : "Unknown")}";
    public override string ToString() => DisplayName;
}

public sealed record ProgrammerConnection(Guid SessionId, ProgrammerDevice Device);

public sealed record ProgrammerScanResult(IReadOnlyList<ProgrammerDevice> Devices, IReadOnlyList<string> Issues);

/// <summary>Hardware adapter lifecycle. Connecting must not initialize buses, power, or target chips.</summary>
public interface IProgrammerBackend : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    ProgrammerConnection? Connection { get; }
    Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default);
    Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default);
    Task DisconnectAsync(CancellationToken token = default);
    Task<string> DiagnoseAsync(CancellationToken token = default);
}

/// <summary>Checks the open adapter without initializing a bus or accessing the target chip.</summary>
public interface IProgrammerConnectionMonitor
{
    Task<bool> IsConnectionAliveAsync(CancellationToken token = default);
}

/// <summary>Optional explicit read-only identification operation; not invoked during discovery or connection.</summary>
public interface IProgrammerNorIdReader
{
    Task<byte[]> ReadJedecIdAsync(CancellationToken token = default);
}

/// <summary>Optional bounded read-only NOR memory access; implementations must not accept arbitrary opcodes.</summary>
public interface IProgrammerNorMemoryReader
{
    bool CanReadNorMemory { get; }
    Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7);
}

public enum SpiTransferKind
{
    Write,
    Read,
    CommandRead,
    FullDuplex
}

/// <summary>CH347's standard SPI configuration fields; Clock uses the native iClock 0..7 selector.</summary>
public sealed record SpiDebugSettings(byte Mode = 0, byte Clock = 7, bool LsbFirst = false,
    byte ChipSelect = 0, byte ReadOutputDefault = 0xFF, bool ActiveHigh = false,
    ushort ActiveDelayUs = 0, ushort DeactivateDelayUs = 0, ushort WriteReadIntervalUs = 0);

public interface IProgrammerSpiDebugger
{
    bool CanDebugSpi { get; }
    Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
        SpiDebugSettings? settings = null, CancellationToken token = default);
}

public enum I2cSpeed : uint
{
    KHz20 = 0,
    KHz100 = 1,
    KHz400 = 2,
    KHz750 = 3
}

public interface IProgrammerI2cDebugger
{
    bool CanDebugI2c { get; }
    Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default);
    Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default);
    Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
        I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default);
}

public interface IProgrammerI2cAddressProbe
{
    bool CanProbeI2cAddress { get; }
    Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default);
}

public sealed record GpioState(byte DirectionMask, byte DataMask);

public interface IProgrammerGpioDebugger
{
    bool CanDebugGpio { get; }
    Task<GpioState> ReadGpioAsync(CancellationToken token = default);
    Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default);
}
