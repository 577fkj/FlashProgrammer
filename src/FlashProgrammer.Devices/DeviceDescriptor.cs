namespace FlashProgrammer.Devices;

[Flags]
public enum DeviceFunctions
{
    None = 0,
    Spi = 1,
    I2c = 2,
    Jtag = 4,
    Gpio = 8,
    Uart = 16
}

/// <summary>Inferred interface capabilities, not electrical or transfer qualification.</summary>
public sealed record DeviceCapabilities(DeviceFunctions Available, bool IsKnown, string Note)
{
    public bool SupportsSpi => Available.HasFlag(DeviceFunctions.Spi);
    public bool SupportsI2c => Available.HasFlag(DeviceFunctions.I2c);
    public bool SupportsJtag => Available.HasFlag(DeviceFunctions.Jtag);
    public bool SupportsGpio => Available.HasFlag(DeviceFunctions.Gpio);
    public bool SupportsUart => Available.HasFlag(DeviceFunctions.Uart);
    public override string ToString() => IsKnown ? Available.ToString() : "Unknown";
}

public sealed record DeviceVersions(byte DriverVersion, byte DllVersion, byte DeviceVersion, byte ChipType);

public sealed record DeviceDescriptor(
    uint Index,
    string DevicePath,
    string DeviceId,
    string Product,
    string Manufacturer,
    string FunctionDescription,
    byte ChipType,
    byte ChipMode,
    byte FunctionType,
    byte UsbClass,
    byte InterfaceNumber,
    byte UsbSpeedType,
    byte FirmwareVersion,
    uint WriteTimeoutMs,
    uint ReadTimeoutMs,
    DeviceVersions? Versions,
    DeviceCapabilities Capabilities,
    string? DiagnosticNote)
{
    // No index-based fallback: an index is not a persistent physical-device identity.
    public string Identity => DevicePath;
    public string ChipName => ChipType switch
    {
        0 => "CH341",
        1 => "CH347T",
        2 => "CH347F",
        3 => "CH339W",
        _ => $"Unknown (0x{ChipType:X2})"
    };
    public string DisplayName => $"[{Index}] {ChipName} — {(string.IsNullOrWhiteSpace(Product) ? "USB interface" : Product)} ({Capabilities})";
    public override string ToString() => DisplayName;
}

public sealed record Ch347ConnectionSession(Guid SessionId, DeviceDescriptor Device);

public sealed record DeviceScanResult(
    IReadOnlyList<DeviceDescriptor> Devices,
    IReadOnlyList<string> Issues,
    Ch347LibraryDiagnostics LibraryDiagnostics);
