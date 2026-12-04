using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerBackend, IProgrammerConnectionMonitor, IProgrammerNorIdReader, IProgrammerNorMemoryReader,
    IProgrammerSpiDebugger, IProgrammerI2cDebugger, IProgrammerI2cAddressProbe, IProgrammerGpioDebugger
{
    private const string BackendId = "ch347";
    private readonly Ch347Device device = new();
    // Keep identity verification and rejected-open cleanup in the same lifecycle operation.
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    public string Id => BackendId;
    public string DisplayName => "WCH CH347";
    public bool CanReadNorMemory => device.CanReadNorMemory;
    public bool CanDebugSpi => device.CanDebugSpi;
    public bool CanDebugI2c => device.CanDebugI2c;
    public bool CanProbeI2cAddress => device.CanProbeI2cAddress;
    public bool CanDebugGpio => device.CanDebugGpio;
    public ProgrammerConnection? Connection
    {
        get
        {
            Ch347ConnectionSession? session = device.Connection;
            if (session is null)
                return null;

            ProgrammerDevice? converted = ConvertDescriptor(session.Device);
            return converted is null ? null : new ProgrammerConnection(session.SessionId, converted);
        }
    }

    public async Task<bool> IsConnectionAliveAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try { return await device.IsConnectionAliveAsync(token).ConfigureAwait(false); }
        finally { lifecycleGate.Release(); }
    }

    public async Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            DeviceScanResult scan = await device.ScanAsync(token).ConfigureAwait(false);
            var devices = new List<ProgrammerDevice>(scan.Devices.Count);
            var issues = new List<string>(scan.Issues);
            foreach (DeviceDescriptor descriptor in scan.Devices)
            {
                ProgrammerDevice? converted = ConvertDescriptor(descriptor);
                if (converted is not null)
                    devices.Add(converted);
                else
                    issues.Add($"Index {descriptor.Index}: {descriptor.ChipName} is not supported by the CH347 backend.");
            }
            return new ProgrammerScanResult(devices.AsReadOnly(), issues.AsReadOnly());
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice selected, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        if (!string.Equals(selected.BackendId, Id, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Device belongs to backend '{selected.BackendId}', not '{Id}'.", nameof(selected));
        if (string.IsNullOrWhiteSpace(selected.Identity))
            throw new ArgumentException("A stable device identity is required.", nameof(selected));

        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = await device.ConnectAsync(selected.Index, token).ConfigureAwait(false);
            string actualIdentity = session.Device.Identity.Trim();
            if (!string.Equals(actualIdentity, selected.Identity.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string message = $"Selected device identity '{selected.Identity}' does not match the opened device '{actualIdentity}'.";
                await DisconnectRejectedConnectionAsync(message).ConfigureAwait(false);
                throw new IOException(message);
            }

            ProgrammerDevice? actual = ConvertDescriptor(session.Device);
            if (actual is null)
            {
                string message = $"Opened {session.Device.ChipName} at index {session.Device.Index}, which is not supported by the CH347 backend.";
                await DisconnectRejectedConnectionAsync(message).ConfigureAwait(false);
                throw new NotSupportedException(message);
            }
            return new ProgrammerConnection(session.SessionId, actual);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<byte[]> ReadJedecIdAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ReadJedecIdAsync(session.SessionId, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ReadNorMemoryAsync(session.SessionId, command, address, length, token, clock).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
        SpiDebugSettings? settings = null, CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ExecuteSpiTransferAsync(session.SessionId, kind, output, inputLength, settings, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ScanI2cAsync(session.SessionId, speed, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ProbeI2cAddressAsync(session.SessionId, address, speed, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            await device.WriteI2cAsync(session.SessionId, address, payload, speed, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
        I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ReadI2cAsync(session.SessionId, address, registerAddress, length, speed, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task<GpioState> ReadGpioAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ReadGpioAsync(session.SessionId, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            await device.SetGpioAsync(session.SessionId, enableMask, outputMask, dataMask, token).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await device.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await device.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public static ProgrammerDevice? ConvertDescriptor(DeviceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.ChipType is not (1 or 2))
            return null;

        DeviceCapabilities capabilities = descriptor.Capabilities;
        ProgrammerFunctions functions = ProgrammerFunctions.None;
        if (capabilities.SupportsSpi) functions |= ProgrammerFunctions.Spi;
        if (capabilities.SupportsI2c) functions |= ProgrammerFunctions.I2c;
        if (capabilities.SupportsJtag) functions |= ProgrammerFunctions.Jtag;
        if (capabilities.SupportsGpio) functions |= ProgrammerFunctions.Gpio;
        if (capabilities.SupportsUart) functions |= ProgrammerFunctions.Uart;

        string product = string.IsNullOrWhiteSpace(descriptor.Product) ? "USB interface" : descriptor.Product.Trim();
        string name = $"{descriptor.ChipName} — {product}";
        string details = string.Join(Environment.NewLine, new[]
        {
            descriptor.Manufacturer,
            descriptor.FunctionDescription,
            capabilities.Note,
            descriptor.DiagnosticNote
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return new ProgrammerDevice(BackendId, descriptor.Index, descriptor.Identity.Trim(), name,
            functions, capabilities.IsKnown, details);
    }

    public static string FormatDiagnostics(Ch347LibraryDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var lines = new List<string>
        {
            $"CH347 library: {(diagnostics.CanOpenDevices ? "ready" : diagnostics.IsLoaded ? "incomplete" : "unavailable")}"
        };
        if (!string.IsNullOrWhiteSpace(diagnostics.LoadedPath))
            lines.Add($"Loaded path: {diagnostics.LoadedPath}");
        if (!string.IsNullOrWhiteSpace(diagnostics.FileVersion))
            lines.Add($"File version: {diagnostics.FileVersion}");
        if (diagnostics.MissingRequiredExports.Count != 0)
            lines.Add("Missing required exports: " + string.Join(", ", diagnostics.MissingRequiredExports));
        foreach ((string name, bool available) in diagnostics.OptionalExports.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            lines.Add($"Optional export {name}: {(available ? "available" : "missing")}");
        foreach (string warning in diagnostics.Warnings)
            lines.Add("Warning: " + warning);
        if (!string.IsNullOrWhiteSpace(diagnostics.Error))
            lines.Add("Error: " + diagnostics.Error);
        return string.Join(Environment.NewLine, lines);
    }

    public async Task<string> DiagnoseAsync(CancellationToken token = default)
    {
        Ch347LibraryDiagnostics diagnostics = await Ch347Device.InspectLibraryAsync(token).ConfigureAwait(false);
        return FormatDiagnostics(diagnostics);
    }

    private async Task DisconnectRejectedConnectionAsync(string reason)
    {
        try
        {
            await device.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception cleanupError)
        {
            throw new IOException($"{reason} Disconnect also failed; the native connection remains owned and can be retried: {cleanupError.Message}", cleanupError);
        }
    }
}
