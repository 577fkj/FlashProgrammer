using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

/// <summary>
/// Explicit discovery and connection lifecycle; bus setup occurs only for explicit read-only SPI operations.
/// Callers may check an open session's device identity without initializing a bus.
/// Cancellation stops subsequent calls; it cannot interrupt a synchronous native call already in progress.
/// </summary>
public sealed partial class Ch347Device : IAsyncDisposable
{
    private const uint TimeoutMs = 500;
    private const uint IndexCount = 32;
    internal const int MaximumDebugTransferBytes = 4096;
    // CH347DLLA64.DLL v1.20 adds a three-byte transport envelope to
    // WriteRead requests. Keep full-duplex frames within the 4096-byte native request limit.
    private const int MaximumSpiFullDuplexFrameBytes = 4093;
    // ponytail: serialize the DLL process-wide; relax to per-device locks only after thread-safety qualification.
    private static readonly SemaphoreSlim NativeGate = new(1, 1);
    private static readonly SpiConfigurationCache SpiConfiguration = new();
    // Root ownership (including failed closes) until native close succeeds or the process exits.
    private static readonly Dictionary<uint, OpenLease> Leases = [];
    private Ch347ConnectionSession? _connection;
    private Ch347LibraryDiagnostics? _connectionLibraryDiagnostics;
    private bool _disposed;

    private sealed class OpenLease(Ch347Device owner, DeviceLease slot)
    {
        public Ch347Device Owner { get; } = owner;
        public DeviceLease Slot { get; } = slot;
        public DeviceLease? Identity { get; set; }
        // A throwing OpenDevice may already have opened the index; only an invalid handle proves otherwise.
        public bool NativeOpen { get; set; } = true;
        public Ch347ConnectionSession? Session { get; set; }
        public bool CloseFailed { get; set; }
        public bool ConnectionLost { get; set; }
        public bool BusQuarantined { get; set; }
        public JtagTapController? JtagController { get; set; }
        public bool JtagQuarantined { get; set; }
        public GpioInterruptRegistration? GpioInterrupt { get; set; }
    }

    public Ch347ConnectionSession? Connection => Volatile.Read(ref _connection);
    public bool CanReadNorMemory
    {
        get
        {
            // Fail closed while native state is changing without blocking the UI on a synchronous native call.
            if (!NativeGate.Wait(0))
                return false;
            try
            {
                return Connection is { } session &&
                    session.Device.Capabilities.IsKnown && session.Device.Capabilities.SupportsSpi &&
                    Leases.TryGetValue(session.Device.Index, out OpenLease? lease) && ReferenceEquals(lease.Owner, this) &&
                    !lease.CloseFailed && !lease.ConnectionLost && !lease.BusQuarantined &&
                    HasNorReadExports(Volatile.Read(ref _connectionLibraryDiagnostics), session.Device.ChipType);
            }
            finally { NativeGate.Release(); }
        }
    }

    public bool CanDebugSpi => CanUseBus(DeviceFunctions.Spi, HasAllSpiDebugExports);
    public bool CanDebugI2c => CanUseBus(DeviceFunctions.I2c, HasI2cDebugExports);
    public bool CanProbeI2cAddress => CanUseBus(DeviceFunctions.I2c, HasI2cProbeExports);
    public bool CanDebugGpio => CanUseBus(DeviceFunctions.Gpio, HasGpioDebugExports);

    public Task<bool> IsConnectionAliveAsync(CancellationToken token = default)
        => SerializedAsync(() =>
        {
            ThrowIfDisposed();
            if (Connection is not { } session) return false;
            if (Leases.TryGetValue(session.Device.Index, out OpenLease? lease) && lease.ConnectionLost) return false;
            try { RevalidateDevice(session.Device, token); return true; }
            catch (IOException) { return false; }
        }, token);

    /// <summary>Load and inspect the DLL without calling any CH347 device API.</summary>
    public static Task<Ch347LibraryDiagnostics> InspectLibraryAsync(CancellationToken cancellationToken = default)
        => SerializedAsync(Ch347Native.InspectLibrary, cancellationToken);

    /// <summary>User-triggered open/info/close scan. Existing sessions are returned as cached, not re-opened.</summary>
    public Task<DeviceScanResult> ScanAsync(CancellationToken cancellationToken = default)
        => SerializedAsync(() =>
        {
            ThrowIfDisposed();
            Ch347LibraryDiagnostics diagnostics = Ch347Native.InspectLibrary();
            var devices = new List<DeviceDescriptor>();
            var issues = new List<string>();
            if (!diagnostics.CanOpenDevices)
                return new DeviceScanResult(devices.AsReadOnly(), Array.AsReadOnly(new[] { diagnostics.Error ?? "CH347 DLL unavailable." }), diagnostics);

            for (uint index = 0; index < IndexCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Leases.TryGetValue(index, out OpenLease? existing))
                {
                    if (existing.Session is not null && !existing.CloseFailed)
                        devices.Add(existing.Session.Device);
                    issues.Add(existing.CloseFailed
                        ? $"Index {index}: previous close failed; its owner must retry Disconnect/Dispose before this index can be reused."
                        : $"Index {index}: active connection shown from cached diagnostics; presence was not rechecked.");
                    continue;
                }

                OpenLease? lease;
                try { lease = OpenIndex(index, failIfMissing: false, cancellationToken); }
                catch (IOException ex) { issues.Add(ex.Message); continue; }
                if (lease is null)
                    continue;
                try
                {
                    devices.Add(ReadDescriptor(index, lease, cancellationToken));
                }
                catch (IOException ex)
                {
                    issues.Add(ex.Message);
                }
                finally
                {
                    string? error = CloseIndex(index);
                    if (error is not null)
                        throw new IOException(error);
                }
            }
            return new DeviceScanResult(devices.AsReadOnly(), issues.AsReadOnly(), diagnostics);
        }, cancellationToken);

    /// <summary>Explicitly open an index and record its current identity under a new session ID.</summary>
    public Task<Ch347ConnectionSession> ConnectAsync(uint index, CancellationToken cancellationToken = default)
    {
        if (index >= IndexCount)
            throw new ArgumentOutOfRangeException(nameof(index), "Device index must be in the range 0..31.");
        return SerializedAsync(() =>
        {
            ThrowIfDisposed();
            if (Leases.Values.Any(lease => ReferenceEquals(lease.Owner, this)))
                throw new InvalidOperationException("Disconnect this instance's current or pending open before connecting again.");
            if (Leases.ContainsKey(index))
                throw new InvalidOperationException($"Index {index} is already open or a previous close failed.");
            Ch347Native.EnsureCanOpenDevices();
            Ch347LibraryDiagnostics connectionDiagnostics = Ch347Native.GetCachedDiagnostics()
                ?? throw new InvalidOperationException("CH347 library diagnostics were not cached after opening the library.");
            cancellationToken.ThrowIfCancellationRequested();
            OpenLease lease = OpenIndex(index, failIfMissing: true, cancellationToken)!;
            try
            {
                DeviceDescriptor device = ReadDescriptor(index, lease, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!Ch347Native.SetTimeout(index, TimeoutMs, TimeoutMs))
                    throw NativeFailure("CH347SetTimeout", index);
                cancellationToken.ThrowIfCancellationRequested();
                var session = new Ch347ConnectionSession(Guid.NewGuid(), device);
                lease.Session = session;
                Volatile.Write(ref _connectionLibraryDiagnostics, connectionDiagnostics);
                Volatile.Write(ref _connection, session);
                return session;
            }
            catch (Exception ex)
            {
                string? cleanupError = CloseIndex(index);
                if (cleanupError is not null)
                    throw new IOException($"Connect failed: {ex.Message} Cleanup also failed: {cleanupError}", ex);
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>Explicitly sends the standard four-byte JEDEC frame and returns its three ID bytes; never used by discovery or connection.</summary>
    public Task<byte[]> ReadJedecIdAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => SerializedAsync(() => ReadJedecIdFrame(
            (kind, output, inputLength, settings, token) =>
                ExecuteSpiTransfer(sessionId, kind, output, inputLength, settings, token), cancellationToken), cancellationToken);

    private static byte[] ReadJedecIdFrame(
        Func<SpiTransferKind, byte[], int, SpiDebugSettings, CancellationToken, byte[]> transfer,
        CancellationToken cancellationToken)
    {
        byte[] frame = [0x9F, 0xFF, 0xFF, 0xFF];
        byte[] response = transfer(SpiTransferKind.FullDuplex, frame, frame.Length,
            new SpiDebugSettings(), cancellationToken);
        if (response is null || response.Length != frame.Length)
            throw new IOException($"JEDEC frame returned {response?.Length ?? 0} of {frame.Length} bytes.");
        return response.AsSpan(1, 3).ToArray();
    }

    /// <summary>Explicit bounded read using only the implemented 03/13 commands.</summary>
    public Task<byte[]> ReadNorMemoryAsync(Guid sessionId, NorReadCommand command, uint address, int length,
        CancellationToken cancellationToken = default, byte clock = 7)
    {
        _ = NorReadPlan.BuildPrefix(command, address, length);
        if (clock > 7) throw new ArgumentOutOfRangeException(nameof(clock));
        return SerializedAsync(() => ExecuteNorMemoryRead(sessionId, command, address, length, cancellationToken, clock), cancellationToken);
    }

    public Task<byte[]> ExecuteSpiTransferAsync(Guid sessionId, SpiTransferKind kind, byte[] output, int inputLength,
        SpiDebugSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ValidateSpiRequest(kind, output.Length, inputLength, settings ?? new SpiDebugSettings());
        byte[] snapshot = (byte[])output.Clone();
        settings ??= new SpiDebugSettings();
        return SerializedAsync(() => ExecuteSpiTransfer(sessionId, kind, snapshot, inputLength, settings, cancellationToken), cancellationToken);
    }

    public Task<byte[]> ScanI2cAsync(Guid sessionId, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken cancellationToken = default)
    {
        ValidateI2cSpeed(speed);
        return SerializedAsync(() => ScanI2c(sessionId, speed, cancellationToken), cancellationToken);
    }

    public Task<bool> ProbeI2cAddressAsync(Guid sessionId, byte address, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken cancellationToken = default)
    {
        ValidateI2cAddress(address);
        ValidateI2cSpeed(speed);
        return SerializedAsync(() => ProbeI2cAddress(sessionId, address, speed, cancellationToken), cancellationToken);
    }

    public Task WriteI2cAsync(Guid sessionId, byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ValidateI2cAddress(address);
        ValidateI2cSpeed(speed);
        ValidateI2cLength(payload.Length + 1);
        if (payload.Length == 0)
            throw new ArgumentException("An I2C write requires register or data bytes.", nameof(payload));
        byte[] snapshot = (byte[])payload.Clone();
        return SerializedAsync(() => { WriteI2c(sessionId, address, snapshot, speed, cancellationToken); return 0; }, cancellationToken);
    }

    public Task<byte[]> ReadI2cAsync(Guid sessionId, byte address, byte[] registerAddress, int length,
        I2cSpeed speed = I2cSpeed.KHz100, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registerAddress);
        ValidateI2cAddress(address);
        ValidateI2cSpeed(speed);
        ValidateI2cLength(registerAddress.Length + 1);
        ValidateI2cLength(length);
        byte[] snapshot = (byte[])registerAddress.Clone();
        return SerializedAsync(() => ReadI2c(sessionId, address, snapshot, length, speed, cancellationToken), cancellationToken);
    }

    public Task<GpioState> ReadGpioAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => SerializedAsync(() => ReadGpio(sessionId, cancellationToken), cancellationToken);

    public Task SetGpioAsync(Guid sessionId, byte enableMask, byte outputMask, byte dataMask,
        CancellationToken cancellationToken = default)
        => SerializedAsync(() => { SetGpio(sessionId, enableMask, outputMask, dataMask, cancellationToken); return 0; }, cancellationToken);

    /// <summary>Close this instance's opens; failed closes retain ownership and can be retried.</summary>
    // Once release is requested, cleanup must finish or retain leases for retry.
    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => SerializedAsync(() => { DisconnectCore(); return 0; }, CancellationToken.None);

    public ValueTask DisposeAsync()
        => new(SerializedAsync(() =>
        {
            _disposed = true;
            DisconnectCore();
            return 0;
        }, CancellationToken.None));

    private byte[] ExecuteNorMemoryRead(Guid sessionId, NorReadCommand command, uint address, int readLength,
        CancellationToken cancellationToken, byte clock)
    {
        ThrowIfDisposed();
        Ch347ConnectionSession session = Connection
            ?? throw new InvalidOperationException("CH347 is not connected.");
        DeviceDescriptor expected = session.Device;
        if (session.SessionId != sessionId || !expected.Capabilities.IsKnown || !expected.Capabilities.SupportsSpi)
            throw new InvalidOperationException("The active CH347 session does not have a confirmed SPI interface.");

        Ch347LibraryDiagnostics? diagnostics = Volatile.Read(ref _connectionLibraryDiagnostics);
        if (!HasNorReadExports(diagnostics, expected.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks a full-duplex SPI read, CS-control, or applicable 8-bit configuration export.");
        uint index = expected.Index;
        if (!Leases.TryGetValue(index, out OpenLease? lease) || !ReferenceEquals(lease.Owner, this) ||
            !ReferenceEquals(lease.Session, session))
            throw new InvalidOperationException("The active CH347 session no longer owns its native device lease.");
        if (lease.CloseFailed)
            throw new IOException("CH347 cleanup is pending after a failed close; retry Disconnect/Dispose before another transfer.");
        if (lease.BusQuarantined)
            throw new IOException("The CH347 SPI bus is quarantined after failed CS cleanup; disconnect before another transfer.");
        ValidateInterruptBusConflict(lease, DeviceFunctions.Spi);
        lease.JtagController = null;

        cancellationToken.ThrowIfCancellationRequested();
        RevalidateDevice(expected, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        Exception? transferError = null;
        Exception? cleanupError = null;
        byte[]? response = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConfigureSpi(index, expected.ChipType, new SpiDebugSettings(Clock: clock));
            cancellationToken.ThrowIfCancellationRequested();

            response = ReadNorFullDuplexFrames(command, address, readLength, (frame, token) =>
            {
                int prefixLength = command == NorReadCommand.Read03 ? 4 : 5;
                string prefix = Convert.ToHexString(frame.AsSpan(0, prefixLength));
                System.Diagnostics.Trace.WriteLine($"CH347SPI_WriteRead NOR request: index={index}; prefix={prefix}; frameLength={frame.Length}.");
                bool success = Ch347Native.SpiWriteRead(index, 0x80, (uint)frame.Length, frame);
                System.Diagnostics.Trace.WriteLine($"CH347SPI_WriteRead NOR result: prefix={prefix}; frameLength={frame.Length}; success={success}.");
                if (!success)
                    throw NativeFailure($"CH347SPI_WriteRead(NOR memory read; prefix={prefix}; frameLength={frame.Length})", index);
                return frame;
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            SpiConfiguration.Invalidate();
            transferError = ex;
        }
        finally
        {
            try
            {
                if (Ch347Native.SpiSetChipSelect(index, 0x0001, 0x0001, 0, 0, 0) is false)
                    throw NativeFailure("CH347SPI_SetChipSelect(CS1 inactive after NOR read)", index);
            }
            catch (Exception ex)
            {
                lease.BusQuarantined = true;
                SpiConfiguration.Invalidate();
                cleanupError = ex;
            }
        }

        if (transferError is not null)
        {
            if (cleanupError is not null)
                throw new AggregateException("CH347 NOR memory read failed and CS cleanup also failed; the bus is quarantined.", transferError, cleanupError);
            ExceptionDispatchInfo.Capture(transferError).Throw();
        }
        if (cleanupError is not null)
            throw new IOException("CH347 NOR memory read completed but CS cleanup failed; the bus is quarantined until disconnect.", cleanupError);
        return response!;
    }

    private static byte[] ReadNorFullDuplexFrames(NorReadCommand command, uint address, int readLength,
        Func<byte[], CancellationToken, byte[]> transfer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        _ = NorReadPlan.BuildPrefix(command, address, readLength);
        int prefixLength = command == NorReadCommand.Read03 ? 4 : 5;
        int maxPayload = MaximumSpiFullDuplexFrameBytes - prefixLength;
        var result = new byte[readLength];
        int offset = 0;
        while (offset < readLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int payloadLength = Math.Min(maxPayload, readLength - offset);
            uint frameAddress = checked(address + (uint)offset);
            byte[] prefix = NorReadPlan.BuildPrefix(command, frameAddress, payloadLength);
            byte[] frame = new byte[prefix.Length + payloadLength];
            Array.Fill(frame, (byte)0xFF);
            prefix.CopyTo(frame, 0);
            byte[] response = transfer(frame, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (response is null || response.Length != frame.Length)
                throw new IOException($"CH347SPI_WriteRead returned {response?.Length ?? 0} of {frame.Length} NOR read-frame bytes.");
            response.AsSpan(prefix.Length, payloadLength).CopyTo(result.AsSpan(offset, payloadLength));
            offset += payloadLength;
        }
        return result;
    }

    private byte[] ExecuteSpiTransfer(Guid sessionId, SpiTransferKind kind, byte[] output, int inputLength,
        SpiDebugSettings settings, CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Spi, cancellationToken);
        DeviceDescriptor expected = lease.Session!.Device;
        Ch347LibraryDiagnostics? diagnostics = Volatile.Read(ref _connectionLibraryDiagnostics);
        if (!HasSpiTransferExports(diagnostics, expected.ChipType, kind))
            throw new EntryPointNotFoundException($"The loaded CH347 DLL lacks the exports needed for SPI {kind}.");

        uint index = expected.Index;
        Exception? transferError = null;
        Exception? cleanupError = null;
        byte[]? response = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConfigureSpi(index, expected.ChipType, settings);
            cancellationToken.ThrowIfCancellationRequested();

            switch (kind)
            {
                case SpiTransferKind.Write:
                    if (!Ch347Native.SpiWrite(index, 0x80, (uint)output.Length, (uint)output.Length, output))
                        throw NativeFailure("CH347SPI_Write", index);
                    response = [];
                    break;
                case SpiTransferKind.Read:
                case SpiTransferKind.CommandRead:
                {
                    byte[] buffer = new byte[Math.Max(output.Length, inputLength)];
                    Array.Fill(buffer, settings.ReadOutputDefault);
                    output.CopyTo(buffer, 0);
                    uint received = (uint)inputLength;
                    if (!Ch347Native.SpiRead(index, 0x80, (uint)output.Length, ref received, buffer))
                        throw NativeFailure("CH347SPI_Read", index);
                    if (received != inputLength)
                        throw new IOException($"CH347SPI_Read returned {received} of {inputLength} requested bytes.");
                    response = buffer[..inputLength];
                    break;
                }
                case SpiTransferKind.FullDuplex:
                {
                    byte[] buffer = (byte[])output.Clone();
                    if (!Ch347Native.SpiWriteRead(index, 0x80, (uint)buffer.Length, buffer))
                        throw NativeFailure("CH347SPI_WriteRead", index);
                    response = buffer;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            SpiConfiguration.Invalidate();
            transferError = ex;
        }
        finally
        {
            try
            {
                ushort selected = (ushort)(settings.ChipSelect == 0 ? 0x0001 : 0x0100);
                if (!Ch347Native.SpiSetChipSelect(index, selected, SpiInactiveLevel(settings), 0, 0, 0))
                    throw NativeFailure("CH347SPI_SetChipSelect(CS inactive)", index);
            }
            catch (Exception ex)
            {
                lease.BusQuarantined = true;
                SpiConfiguration.Invalidate();
                cleanupError = ex;
            }
        }

        if (transferError is not null)
        {
            if (cleanupError is not null)
                throw new AggregateException($"CH347 SPI {kind} failed and CS cleanup also failed; the bus is quarantined.", transferError, cleanupError);
            ExceptionDispatchInfo.Capture(transferError).Throw();
        }
        if (cleanupError is not null)
            throw new IOException($"CH347 SPI {kind} completed but CS cleanup failed; the bus is quarantined until disconnect.", cleanupError);
        return response!;
    }

    private byte[] ScanI2c(Guid sessionId, I2cSpeed speed, CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.I2c, cancellationToken);
        uint index = lease.Session!.Device.Index;
        Ch347LibraryDiagnostics? diagnostics = Volatile.Read(ref _connectionLibraryDiagnostics);
        if (!HasI2cDebugExports(diagnostics, lease.Session.Device.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks I2C setup or ACK-counting stream exports.");
        if (!Ch347Native.I2cSet(index, (uint)speed))
            throw NativeFailure("CH347I2C_Set", index);

        var addresses = new List<byte>();
        for (byte address = 0x08; address <= 0x77; address++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] addressByte = [(byte)(address << 1)];
            if (!Ch347Native.StreamI2cRetAck(index, 1, addressByte, 0, null, out uint ackCount))
                throw NativeFailure($"CH347StreamI2C_RetACK(scan 0x{address:X2})", index);
            if (ackCount > 0)
                addresses.Add(address);
        }
        return addresses.ToArray();
    }

    private bool ProbeI2cAddress(Guid sessionId, byte address, I2cSpeed speed, CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.I2c, cancellationToken);
        uint index = lease.Session!.Device.Index;
        if (!HasI2cProbeExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session.Device.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks I2C setup or ACK-counting stream exports.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!Ch347Native.I2cSet(index, (uint)speed))
            throw NativeFailure("CH347I2C_Set", index);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] addressByte = [(byte)(address << 1)];
        if (!Ch347Native.StreamI2cRetAck(index, 1, addressByte, 0, null, out uint ackCount))
            throw NativeFailure($"CH347StreamI2C_RetACK(probe 0x{address:X2})", index);
        cancellationToken.ThrowIfCancellationRequested();
        return IsI2cAddressAcknowledged(ackCount);
    }

    private void WriteI2c(Guid sessionId, byte address, byte[] payload, I2cSpeed speed, CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.I2c, cancellationToken);
        uint index = lease.Session!.Device.Index;
        if (!HasI2cTransferExports(Volatile.Read(ref _connectionLibraryDiagnostics)))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks I2C setup or ACK-counting stream exports.");
        if (!Ch347Native.I2cSet(index, (uint)speed))
            throw NativeFailure("CH347I2C_Set", index);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] write = new byte[payload.Length + 1];
        write[0] = (byte)(address << 1);
        payload.CopyTo(write, 1);
        bool succeeded = Ch347Native.StreamI2cRetAck(index, (uint)write.Length, write, 0, null, out uint ackCount);
        ValidateI2cTransferResult(index, "write", (uint)write.Length, succeeded, ackCount);
    }

    private static void ValidateI2cTransferResult(uint index, string operation, uint expectedAckCount,
        bool succeeded, uint ackCount)
    {
        if (!succeeded)
            throw NativeFailure($"CH347StreamI2C_RetACK({operation})", index);
        // The DLL accepts a final-byte NACK; every transmitted address/prefix/data byte must ACK.
        if (ackCount != expectedAckCount)
            throw new IOException($"CH347StreamI2C_RetACK({operation}) acknowledged {ackCount} of {expectedAckCount} transmitted bytes.");
    }

    private static uint ExpectedI2cReadAckCount(int registerAddressLength)
        // Only slave ACKs count: a register read adds the repeated-START read address, not read-data ACKs.
        => registerAddressLength == 0 ? 1u : checked((uint)registerAddressLength + 2);

    private byte[] ReadI2c(Guid sessionId, byte address, byte[] registerAddress, int length, I2cSpeed speed,
        CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.I2c, cancellationToken);
        uint index = lease.Session!.Device.Index;
        if (!HasI2cTransferExports(Volatile.Read(ref _connectionLibraryDiagnostics)))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks I2C setup or ACK-counting stream exports.");
        if (!Ch347Native.I2cSet(index, (uint)speed))
            throw NativeFailure("CH347I2C_Set", index);
        cancellationToken.ThrowIfCancellationRequested();

        byte addressByte = (byte)((address << 1) | (registerAddress.Length == 0 ? 1 : 0));
        byte[] write = new byte[registerAddress.Length + 1];
        write[0] = addressByte;
        registerAddress.CopyTo(write, 1);
        byte[] read = new byte[length];
        bool succeeded = Ch347Native.StreamI2cRetAck(index, (uint)write.Length, write, (uint)read.Length, read,
            out uint ackCount);
        ValidateI2cTransferResult(index, "read", ExpectedI2cReadAckCount(registerAddress.Length), succeeded, ackCount);
        cancellationToken.ThrowIfCancellationRequested();
        return read;
    }

    private GpioState ReadGpio(Guid sessionId, CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Gpio, cancellationToken);
        uint index = lease.Session!.Device.Index;
        if (!HasGpioDebugExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session.Device.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks GPIO get/set exports.");
        if (!Ch347Native.GpioGet(index, out byte direction, out byte data))
            throw NativeFailure("CH347GPIO_Get", index);
        cancellationToken.ThrowIfCancellationRequested();
        return new GpioState(direction, data);
    }

    private void SetGpio(Guid sessionId, byte enableMask, byte outputMask, byte dataMask,
        CancellationToken cancellationToken)
    {
        OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Gpio, cancellationToken);
        ValidateGpioPinChange(lease, enableMask);
        uint index = lease.Session!.Device.Index;
        if (!HasGpioDebugExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session.Device.ChipType))
            throw new EntryPointNotFoundException("The loaded CH347 DLL lacks GPIO get/set exports.");
        if (!Ch347Native.GpioSet(index, enableMask, outputMask, dataMask))
            throw NativeFailure("CH347GPIO_Set", index);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private OpenLease ValidateActiveSession(Guid sessionId, DeviceFunctions function, CancellationToken cancellationToken)
    {
        if (function != DeviceFunctions.Spi) SpiConfiguration.Invalidate();
        ThrowIfDisposed();
        Ch347ConnectionSession session = Connection
            ?? throw new InvalidOperationException("CH347 is not connected.");
        DeviceDescriptor expected = session.Device;
        if (session.SessionId != sessionId || !expected.Capabilities.IsKnown || !expected.Capabilities.Available.HasFlag(function))
            throw new InvalidOperationException($"The active CH347 session does not have a confirmed {function} interface.");
        if (!Leases.TryGetValue(expected.Index, out OpenLease? lease) || !ReferenceEquals(lease.Owner, this) ||
            !ReferenceEquals(lease.Session, session))
            throw new InvalidOperationException("The active CH347 session no longer owns its native device lease.");
        if (lease.CloseFailed)
            throw new IOException("CH347 cleanup is pending after a failed close; retry Disconnect/Dispose before another transfer.");
        if (function == DeviceFunctions.Spi && lease.BusQuarantined)
            throw new IOException("The CH347 SPI bus is quarantined after failed CS cleanup; disconnect before another transfer.");
        ValidateInterruptBusConflict(lease, function);
        if (function is not (DeviceFunctions.Jtag or DeviceFunctions.Gpio))
            lease.JtagController = null;
        cancellationToken.ThrowIfCancellationRequested();
        RevalidateDevice(expected, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return lease;
    }

    private bool CanUseBus(DeviceFunctions function, Func<Ch347LibraryDiagnostics?, byte, bool> exportCheck)
    {
        if (!NativeGate.Wait(0))
            return false;
        try
        {
            Ch347ConnectionSession? session = Connection;
            return session is not null && session.Device.Capabilities.IsKnown &&
                session.Device.Capabilities.Available.HasFlag(function) &&
                Leases.TryGetValue(session.Device.Index, out OpenLease? lease) && ReferenceEquals(lease.Owner, this) &&
                ReferenceEquals(lease.Session, session) && !lease.CloseFailed && !lease.ConnectionLost &&
                (function != DeviceFunctions.Spi || !lease.BusQuarantined) &&
                (function != DeviceFunctions.Jtag || !lease.JtagQuarantined) &&
                exportCheck(Volatile.Read(ref _connectionLibraryDiagnostics), session.Device.ChipType);
        }
        finally { NativeGate.Release(); }
    }

    private static void ValidateSpiRequest(SpiTransferKind kind, int outputLength, int inputLength, SpiDebugSettings settings)
    {
        bool valid = kind switch
        {
            SpiTransferKind.Write => outputLength is > 0 and <= MaximumDebugTransferBytes && inputLength == 0,
            SpiTransferKind.Read => outputLength == 0 && inputLength is > 0 and <= MaximumDebugTransferBytes,
            SpiTransferKind.CommandRead => outputLength is > 0 and <= MaximumDebugTransferBytes && inputLength is > 0 and <= MaximumDebugTransferBytes,
            SpiTransferKind.FullDuplex => outputLength is > 0 and <= MaximumSpiFullDuplexFrameBytes && inputLength == outputLength,
            _ => false
        };
        if (!valid)
            throw new ArgumentException($"Invalid SPI {kind} transfer lengths; each transaction is limited to {(kind == SpiTransferKind.FullDuplex ? MaximumSpiFullDuplexFrameBytes : MaximumDebugTransferBytes)} bytes.");
        if (settings.Mode > 3 || settings.Clock > 7 || settings.ChipSelect > 1)
            throw new ArgumentOutOfRangeException(nameof(settings), "SPI mode must be 0..3, clock 0..7, and chip select 0..1.");
    }

    private static SpiConfig BuildSpiDebugConfig(SpiDebugSettings settings) => new()
    {
        Mode = settings.Mode,
        Clock = settings.Clock,
        ByteOrder = settings.LsbFirst ? (byte)0 : (byte)1,
        ReadOutputDefault = settings.ReadOutputDefault,
        ChipSelect = (uint)(0x80 | settings.ChipSelect),
        Cs1Polarity = settings.ChipSelect == 0 && settings.ActiveHigh ? (byte)1 : (byte)0,
        Cs2Polarity = settings.ChipSelect == 1 && settings.ActiveHigh ? (byte)1 : (byte)0,
        AutoDeactivateCs = 1,
        ActiveDelayUs = settings.ActiveDelayUs,
        DeactivateDelayUs = settings.DeactivateDelayUs,
        WriteReadIntervalUs = settings.WriteReadIntervalUs
    };

    private static void ConfigureSpi(uint index, byte chipType, SpiDebugSettings settings)
        => SpiConfiguration.Apply(index, settings, () =>
        {
            SpiConfig config = BuildSpiDebugConfig(settings);
            if (chipType == 2 && !Ch347Native.SpiSetDataBits(index, 0))
                throw NativeFailure("CH347SPI_SetDataBits(8-bit)", index);
            if (!Ch347Native.SpiInit(index, in config)) throw NativeFailure("CH347SPI_Init", index);
        });

    private static ushort SpiInactiveLevel(SpiDebugSettings settings)
        // Match the DLL's own post-transfer deassert selector; polarity is configured separately by SPI_Init.
        => settings.ChipSelect == 0 ? (ushort)0x0001 : (ushort)0x0100;

    private static void ValidateI2cAddress(byte address)
    {
        if (address > 0x7F)
            throw new ArgumentOutOfRangeException(nameof(address), "I2C addresses are 7-bit values (0..127).");
    }

    private static void ValidateI2cSpeed(I2cSpeed speed)
    {
        if (speed is not (I2cSpeed.KHz20 or I2cSpeed.KHz100 or I2cSpeed.KHz400 or I2cSpeed.KHz750))
            throw new ArgumentOutOfRangeException(nameof(speed));
    }

    private static void ValidateI2cLength(int length, bool allowEmpty = false)
    {
        if (length < (allowEmpty ? 0 : 1) || length > MaximumDebugTransferBytes)
            throw new ArgumentOutOfRangeException(nameof(length), $"I2C transfer length must be {(allowEmpty ? "0" : "1")}..{MaximumDebugTransferBytes} bytes.");
    }

    private static bool HasAllSpiDebugExports(Ch347LibraryDiagnostics? diagnostics, byte chipType)
        => HasSpiTransferExports(diagnostics, chipType, SpiTransferKind.Write) &&
            HasSpiTransferExports(diagnostics, chipType, SpiTransferKind.Read) &&
            HasSpiTransferExports(diagnostics, chipType, SpiTransferKind.FullDuplex);

    private static bool HasSpiTransferExports(Ch347LibraryDiagnostics? diagnostics, byte chipType, SpiTransferKind kind)
        => HasExport(diagnostics, "CH347SPI_Init") && HasExport(diagnostics, "CH347SPI_SetChipSelect") &&
            (chipType != 2 || HasExport(diagnostics, "CH347SPI_SetDataBits")) && kind switch
            {
                SpiTransferKind.Write => HasExport(diagnostics, "CH347SPI_Write"),
                SpiTransferKind.Read or SpiTransferKind.CommandRead => HasExport(diagnostics, "CH347SPI_Read"),
                SpiTransferKind.FullDuplex => HasExport(diagnostics, "CH347SPI_WriteRead"),
                _ => false
            };

    private static bool HasI2cTransferExports(Ch347LibraryDiagnostics? diagnostics)
        => HasExport(diagnostics, "CH347I2C_Set") && HasExport(diagnostics, "CH347StreamI2C_RetACK");

    private static bool HasI2cProbeExports(Ch347LibraryDiagnostics? diagnostics, byte _)
        => HasI2cTransferExports(diagnostics);

    private static bool HasI2cDebugExports(Ch347LibraryDiagnostics? diagnostics, byte _)
        => HasI2cTransferExports(diagnostics);

    private static bool IsI2cAddressAcknowledged(uint ackCount) => ackCount > 0;

    private static bool HasGpioDebugExports(Ch347LibraryDiagnostics? diagnostics, byte _)
        => HasExport(diagnostics, "CH347GPIO_Get") && HasExport(diagnostics, "CH347GPIO_Set");

    private static bool HasExport(Ch347LibraryDiagnostics? diagnostics, string name)
        => diagnostics is { CanOpenDevices: true } && diagnostics.OptionalExports.TryGetValue(name, out bool available) && available;

    private static bool HasNorReadExports(Ch347LibraryDiagnostics? diagnostics, byte chipType)
        => diagnostics is { CanOpenDevices: true } &&
            diagnostics.OptionalExports.TryGetValue("CH347SPI_Init", out bool init) && init &&
            diagnostics.OptionalExports.TryGetValue("CH347SPI_WriteRead", out bool writeRead) && writeRead &&
            diagnostics.OptionalExports.TryGetValue("CH347SPI_SetChipSelect", out bool setCs) && setCs &&
            (chipType != 2 || diagnostics.OptionalExports.TryGetValue("CH347SPI_SetDataBits", out bool setBits) && setBits);

    private static void RevalidateDevice(DeviceDescriptor expected, CancellationToken cancellationToken)
    {
        try
        {
            if (Leases.TryGetValue(expected.Index, out OpenLease? lease) && lease.ConnectionLost)
                throw new IOException("The CH347 connection was lost; reconnect before another operation.");
            RevalidateDeviceCore(expected, cancellationToken);
        }
        catch (IOException)
        {
            if (Leases.TryGetValue(expected.Index, out OpenLease? lease) && lease.Session?.Device == expected)
                lease.ConnectionLost = true;
            SpiConfiguration.Invalidate();
            throw;
        }
        catch { SpiConfiguration.Invalidate(); throw; }
    }

    private static void RevalidateDeviceCore(DeviceDescriptor expected, CancellationToken cancellationToken)
    {
        uint index = expected.Index;
        cancellationToken.ThrowIfCancellationRequested();
        if (!Ch347Native.GetDeviceInfo(index, out Ch347NativeDeviceInfo info))
            throw NativeFailure("CH347GetDeviceInfor(revalidate)", index);
        cancellationToken.ThrowIfCancellationRequested();
        bool same = info.Index == index &&
            SameText(info.DevicePathText, expected.DevicePath) &&
            SameText(info.DeviceIdText, expected.DeviceId) &&
            SameText(info.ProductText, expected.Product) &&
            SameText(info.ManufacturerText, expected.Manufacturer) &&
            SameText(info.FunctionDescriptionText, expected.FunctionDescription) &&
            info.ChipMode == expected.ChipMode && info.FunctionType == expected.FunctionType &&
            info.UsbClass == expected.UsbClass && info.InterfaceNumber == expected.InterfaceNumber &&
            info.UsbSpeedType == expected.UsbSpeedType && info.FirmwareVersion == expected.FirmwareVersion;
        cancellationToken.ThrowIfCancellationRequested();
        byte chipType = Ch347Native.GetChipType(index);
        cancellationToken.ThrowIfCancellationRequested();
        if (!same || chipType != expected.ChipType)
            throw new IOException($"CH347 index {index} no longer reports the physical path and interface owned by this session.");
    }

    private static bool SameText(string actual, string expected)
        => string.Equals(actual.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Pure, conservative inference for the reported interface, not all interfaces on the physical chip.</summary>
    public static DeviceCapabilities InferCapabilities(byte chipType, byte chipMode, byte functionType)
    {
        static DeviceCapabilities Unknown(string note) => new(DeviceFunctions.None, false, note);
        if (chipType is not (1 or 2))
            return Unknown(chipType == 3
                ? "CH339W enabled-interface state is not queried in P1; no usable bus capability is assumed."
                : "This chip type is not qualified by the CH347 diagnostics layer.");
        if (functionType > 3)
            return Unknown("Unknown interface function type; no usable bus capability is assumed.");

        DeviceFunctions functions = functionType switch
        {
            0 => DeviceFunctions.Uart,
            1 => DeviceFunctions.Spi | DeviceFunctions.I2c | DeviceFunctions.Gpio,
            2 => DeviceFunctions.Jtag | DeviceFunctions.I2c,
            _ => DeviceFunctions.Spi | DeviceFunctions.I2c | DeviceFunctions.Jtag | DeviceFunctions.Gpio
        };
        if (chipType == 2)
            return new(functions, true, "CH347F uses the reported function type; ChipMode=0 does not mean CH347T UART-only mode.");

        bool consistent = chipMode switch
        {
            0 => functionType == 0,
            1 or 2 => functionType is 0 or 1,
            3 => functionType is 0 or 2,
            _ => false
        };
        if (!consistent)
            return Unknown("CH347T mode and function data are inconsistent or unsupported.");
        if (chipMode == 3 && functionType == 2)
            return new(DeviceFunctions.Jtag, true, "CH347T Mode3 JTAG is inferred; I2C remains unqualified.");
        return new(functions, true, "Inferred from chip type, mode, and interface function; not a transfer or electrical qualification.");
    }

    private static async Task<T> SerializedAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await NativeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return action();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            NativeGate.Release();
        }
    }

    private OpenLease? OpenIndex(uint index, bool failIfMissing, CancellationToken cancellationToken)
    {
        SpiConfiguration.Invalidate();
        DeviceLease slot = DeviceLease.TryAcquire($"slot:ch347:{index}")
            ?? throw new IOException($"Index {index}: another application instance owns this CH347 slot; not opened.");
        var lease = new OpenLease(this, slot);
        Leases.Add(index, lease);
        nint handle;
        try
        {
            lease.NativeOpen = false;
            cancellationToken.ThrowIfCancellationRequested();
            lease.NativeOpen = true;
            handle = Ch347Native.OpenDevice(index);
        }
        catch (Exception error)
        {
            string? cleanupError = CloseIndex(index);
            if (cleanupError is not null)
                throw new AggregateException("CH347 open failed and cleanup also failed; ownership retained.",
                    error, new IOException(cleanupError));
            throw;
        }
        if (!IsInvalidHandle(handle))
            return lease;

        IOException unavailable = NativeFailure("CH347OpenDevice", index);
        lease.NativeOpen = false;
        string? releaseError = CloseIndex(index);
        if (releaseError is not null)
            throw new IOException(releaseError, unavailable);
        if (failIfMissing)
            throw unavailable;
        return null;
    }

    private void DisconnectCore()
    {
        var errors = new List<string>();
        foreach (uint index in Leases.Where(entry => ReferenceEquals(entry.Value.Owner, this))
            .Select(entry => entry.Key).ToArray())
        {
            string? error = CloseIndex(index);
            if (error is not null)
                errors.Add(error);
        }
        if (errors.Count != 0)
            throw new IOException(string.Join(Environment.NewLine, errors));
    }

    private string? CloseIndex(uint index)
    {
        SpiConfiguration.Invalidate();
        if (!Leases.TryGetValue(index, out OpenLease? lease) || !ReferenceEquals(lease.Owner, this))
            throw new InvalidOperationException($"This instance does not own CH347 index {index}.");
        lease.CloseFailed = true;
        try
        {
            StopGpioInterruptCore(lease);
            if (lease.NativeOpen)
            {
                if (!Ch347Native.CloseDevice(index))
                    return $"CH347CloseDevice({index}) failed (auxiliary LastError={Marshal.GetLastPInvokeError()}); all leases retained. Retry Disconnect/Dispose or restart the application.";
                lease.NativeOpen = false;
            }
            lease.Identity?.Dispose();
            lease.Slot.Dispose();
            Leases.Remove(index);
            if (ReferenceEquals(_connection, lease.Session))
            {
                Volatile.Write(ref _connection, null);
                Volatile.Write(ref _connectionLibraryDiagnostics, null);
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"CH347 index {index}: cleanup failed: {ex.Message}; ownership retained. Retry Disconnect/Dispose or restart the application.";
        }
    }

    private static DeviceDescriptor ReadDescriptor(uint index, OpenLease lease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Ch347Native.GetDeviceInfo(index, out Ch347NativeDeviceInfo info))
            throw NativeFailure("CH347GetDeviceInfor", index);
        if (info.Index != index)
            throw new IOException($"Index {index}: DLL returned mismatched index {info.Index}.");
        string identity = info.DevicePathText.Trim();
        if (string.IsNullOrWhiteSpace(identity))
            throw new IOException($"Index {index}: the DLL did not return a device identity path.");
        lease.Identity = DeviceLease.TryAcquire($"identity:{identity}")
            ?? throw new IOException($"Index {index}: another connection owns device identity '{identity}'.");
        cancellationToken.ThrowIfCancellationRequested();
        byte chip = Ch347Native.GetChipType(index);
        cancellationToken.ThrowIfCancellationRequested();
        DeviceVersions? versions = null;
        string? note = null;
        if (Ch347Native.GetVersion(index, out byte driver, out byte dll, out byte device, out byte versionChip))
            versions = new(driver, dll, device, versionChip);
        else
            note = $"CH347GetVersion failed (auxiliary LastError={Marshal.GetLastPInvokeError()}).";
        cancellationToken.ThrowIfCancellationRequested();

        DeviceCapabilities capabilities = InferCapabilities(chip, info.ChipMode, info.FunctionType);
        if (info.UsbClass is not (0 or 2 or 3) || (info.UsbClass == 3 && info.FunctionType != 0) ||
            (versions is not null && versions.ChipType != chip))
            capabilities = new(DeviceFunctions.None, false, "USB class or version chip type contradicts the reported interface.");
        return new DeviceDescriptor(
            index, identity, info.DeviceIdText, info.ProductText, info.ManufacturerText,
            info.FunctionDescriptionText, chip, info.ChipMode, info.FunctionType, info.UsbClass,
            info.InterfaceNumber, info.UsbSpeedType, info.FirmwareVersion, info.WriteTimeout,
            info.ReadTimeout, versions, capabilities, note);
    }

    private static bool IsInvalidHandle(nint handle) => handle == 0 || handle == -1;
    private static IOException NativeFailure(string function, uint index)
        => new($"{function}({index}) failed (auxiliary LastError={Marshal.GetLastPInvokeError()}).");
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
