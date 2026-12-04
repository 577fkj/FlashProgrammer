using System.Globalization;
using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

/// <summary>Explicit CH341 x64 discovery/connection only. Never initializes a bus, pins, power, or a target.</summary>
public sealed class Ch341Backend : IProgrammerBackend
{
    // ponytail: serialize all CH341 vendor calls process-wide; use per-device gates only after DLL thread-safety qualification.
    private static readonly SemaphoreSlim NativeGate = new(1, 1);
    // Root even failed scan/connect opens until close returns normally or the process exits.
    private static readonly Dictionary<uint, OpenLease> Leases = [];
    private ProgrammerConnection? connection;
    private bool disposed;

    private sealed class OpenLease(Ch341Backend owner, uint index, DeviceLease slot, Ch341Native.Api api)
    {
        internal Ch341Backend Owner { get; } = owner;
        internal uint Index { get; } = index;
        internal DeviceLease Slot { get; } = slot;
        internal Ch341Native.Api Api { get; } = api;
        internal DeviceLease? Identity { get; set; }
        internal string? DevicePath { get; set; }
        internal bool NativeOpen { get; set; }
        internal bool CloseFailed { get; set; }
        internal ProgrammerConnection? Session { get; set; }
    }

    public string Id => "ch341";
    public string DisplayName => "CH341A (x64 parallel programmer)";
    public ProgrammerConnection? Connection => Volatile.Read(ref connection);

    public Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
        => SerializedAsync(() =>
        {
            ThrowIfDisposed();
            Ch341Native.LibraryState state = Ch341Native.Load();
            var devices = new List<ProgrammerDevice>();
            var issues = new List<string>(state.Warnings);
            if (state.Api is null)
            {
                issues.Add(state.Error ?? "CH341 library unavailable.");
                return new ProgrammerScanResult(devices.AsReadOnly(), issues.AsReadOnly());
            }
            for (uint index = 0; index < Ch341Native.IndexCount; index++)
            {
                token.ThrowIfCancellationRequested();
                if (Leases.TryGetValue(index, out OpenLease? existing))
                {
                    if (!existing.CloseFailed && existing.Session is not null)
                        devices.Add(existing.Session.Device);
                    issues.Add(existing.CloseFailed
                        ? $"Index {index}: cleanup failed; ownership retained. Its owner must retry Disconnect/Dispose."
                        : $"Index {index}: occupied by an active session, shown from cache; presence was not rechecked.");
                    continue;
                }
                OpenLease? lease = OpenIndex(index, state.Api, token, issues);
                if (lease is null) continue;
                try { devices.Add(ReadDevice(lease, token)); }
                catch (IOException error) { issues.Add(error.Message); }
                finally
                {
                    Exception? error = CloseLease(lease);
                    if (error is not null) throw error;
                }
            }
            token.ThrowIfCancellationRequested();
            return new ProgrammerScanResult(devices.AsReadOnly(), issues.AsReadOnly());
        }, token);

    public Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!StringComparer.OrdinalIgnoreCase.Equals(device.BackendId, Id))
            throw new ArgumentException("The device belongs to a different backend.", nameof(device));
        if (device.Index >= Ch341Native.IndexCount)
            throw new ArgumentOutOfRangeException(nameof(device), "CH341 device indices are 0..15.");
        ArgumentException.ThrowIfNullOrWhiteSpace(device.Identity);
        return SerializedAsync(() =>
        {
            ThrowIfDisposed();
            if (Leases.Values.Any(lease => ReferenceEquals(lease.Owner, this)))
                throw new InvalidOperationException("Disconnect this adapter's current or pending open before connecting again.");
            Ch341Native.LibraryState state = Ch341Native.Load();
            if (state.Api is null) throw new DllNotFoundException(state.Error);
            token.ThrowIfCancellationRequested();
            OpenLease lease = OpenIndex(device.Index, state.Api, token, expectedIdentity: device.Identity.Trim())!;
            try
            {
                ProgrammerDevice current = ReadDevice(lease, token, device.Identity.Trim());
                token.ThrowIfCancellationRequested();
                var session = new ProgrammerConnection(Guid.NewGuid(), current);
                lease.Session = session;
                Volatile.Write(ref connection, session);
                return session;
            }
            catch (Exception error)
            {
                CleanupAfterFailure(lease, error);
                throw;
            }
        }, token);
    }

    // Cleanup is not cancellable, including waiting for the synchronous vendor-call gate.
    public Task DisconnectAsync(CancellationToken token = default)
        => SerializedAsync(() => { DisconnectCore(); return 0; }, CancellationToken.None);

    public ValueTask DisposeAsync() => new(SerializedAsync(() =>
    {
        disposed = true;
        DisconnectCore();
        return 0;
    }, CancellationToken.None));

    public Task<string> DiagnoseAsync(CancellationToken token = default)
        => SerializedAsync(() =>
        {
            ThrowIfDisposed();
            Ch341Native.LibraryState state = Ch341Native.Load();
            var lines = new List<string>
            {
                DisplayName,
                state.Api is null ? state.Error ?? "Library unavailable." : $"Loaded: {state.Path}",
                "Required ABI: OpenDevice(uint)->HANDLE, CloseDevice(uint)->VOID, GetDeviceName(uint)->ANSI pointer.",
                "Boundary: CH341A revision 0x20 with a confirmed parallel USB identity; SPI/I2C interface detection only.",
                "No bus/target initialization or transfers. Synchronous vendor calls cannot be interrupted by cancellation.",
                "CloseDevice has no success status; normal return is the only observable close completion. Thrown cleanup retains leases."
            };
            lines.AddRange(state.Warnings);
            if (state.Api is { } api)
            {
                token.ThrowIfCancellationRequested();
                lines.Add(api.GetVersion is null ? "DLL version export unavailable." : $"DLL version: 0x{api.GetVersion():X8}");
                token.ThrowIfCancellationRequested();
                lines.Add(api.GetDrvVersion is null ? "Driver version export unavailable." : $"Driver version: 0x{api.GetDrvVersion():X8} (zero means unavailable)");
                lines.Add($"Optional exports: GetVerIC={api.GetVerIC is not null}, SetTimeout={api.SetTimeout is not null}.");
            }
            lines.Add(Connection is { } session ? $"Session: {session.SessionId}; {session.Device.Identity}" : "No active session.");
            lines.Add($"Retained opens owned by this adapter: {Leases.Values.Count(lease => ReferenceEquals(lease.Owner, this))}.");
            return string.Join(Environment.NewLine, lines);
        }, token);

    /// <summary>Pure interface qualification, not proof of wiring, voltage, chip support, or transfer availability.</summary>
    public static (ProgrammerFunctions Functions, bool Known, string Note) InferCapabilities(string? devicePath, uint? chipRevision)
        => IsParallelDevicePath(devicePath) && chipRevision == 0x20
            ? (ProgrammerFunctions.Spi | ProgrammerFunctions.I2c, true,
                "CH341A revision 0x20 on the WCH parallel interface; SPI/I2C detected, transfers and electrical compatibility unqualified.")
            : (ProgrammerFunctions.None, false,
                "CH341A revision 0x20 and a WCH parallel VID/PID device path were not both confirmed; no bus capability assumed.");

    public static bool IsParallelDevicePath(string? devicePath)
    {
        // WCH's parallel driver binds PID_5512; PID_5523/7523 are serial and are not programmers.
        // https://github.com/tomek-o/CH341A-tool/blob/master/CH341PAR/CH341PAR/CH341WDM.INF
        string[] parts = (devicePath ?? "").Trim().Split('#');
        string[] hardware = parts.Length == 4 ? parts[1].Split('&') : [];
        bool parallel = parts.Length == 4 && StringComparer.OrdinalIgnoreCase.Equals(parts[0], @"\\?\USB") &&
            parts[2].Length != 0 && Guid.TryParse(parts[3], out _) && hardware.Length is 2 or 3 &&
            (StringComparer.OrdinalIgnoreCase.Equals(hardware[0], "VID_1A86") ||
             StringComparer.OrdinalIgnoreCase.Equals(hardware[0], "VID_4348")) &&
            StringComparer.OrdinalIgnoreCase.Equals(hardware[1], "PID_5512") &&
            (hardware.Length == 2 || (hardware[2].Length == 8 && hardware[2].StartsWith("REV_", StringComparison.OrdinalIgnoreCase) &&
                ushort.TryParse(hardware[2].AsSpan(4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)));
        return parallel;
    }

    private OpenLease? OpenIndex(uint index, Ch341Native.Api api, CancellationToken token, List<string>? issues = null, string? expectedIdentity = null)
    {
        string? occupied = Leases.ContainsKey(index) ? $"Index {index}: occupied by a live or quarantined CH341 open." : null;
        DeviceLease? slot = occupied is null ? DeviceLease.TryAcquire($"slot:ch341:{index}") : null;
        if (slot is null)
        {
            string message = occupied ?? $"Index {index}: occupied by another cooperating application instance (slot lease).";
            if (issues is null) throw new IOException(message);
            issues.Add(message);
            return null;
        }
        string? identity;
        DeviceLease? identityLease = null;
        try
        {
            token.ThrowIfCancellationRequested();
            // Read-only name lookup works before open in the installed WCH DLL. Fail closed if unavailable.
            identity = ReadIdentity(api, index);
            if (identity is null)
            {
                slot.Dispose();
                if (issues is null) throw new IOException($"Index {index}: no identity available before open.");
                return null;
            }
            if (!IsParallelDevicePath(identity))
                throw new IOException($"Index {index}: not a CH341 parallel device; skipped before open.");
            if (expectedIdentity is not null && !StringComparer.OrdinalIgnoreCase.Equals(identity, expectedIdentity))
                throw new IOException($"Index {index}: identity changed since discovery; scan again.");
            identityLease = DeviceLease.TryAcquire($"identity:{identity}")
                ?? throw new IOException($"Index {index}: occupied; identity lease unavailable before open.");
        }
        catch (Exception error)
        {
            identityLease?.Dispose();
            slot.Dispose();
            if (issues is not null && error is IOException)
            {
                issues.Add(error.Message);
                return null;
            }
            throw;
        }
        var lease = new OpenLease(this, index, slot, api) { Identity = identityLease, DevicePath = identity };
        Leases.Add(index, lease);
        nint handle;
        try
        {
            token.ThrowIfCancellationRequested();
            lease.NativeOpen = true;
            handle = api.OpenDevice(index);
        }
        catch (Exception error)
        {
            CleanupAfterFailure(lease, error);
            throw;
        }
        if (handle != 0 && handle != -1) return lease;
        int lastError = Marshal.GetLastPInvokeError();
        lease.NativeOpen = false;
        Exception? cleanupError = CloseLease(lease);
        if (cleanupError is not null) throw cleanupError;
        string unavailable = $"Index {index}: unavailable (absent, driver failure, or external non-cooperating owner; the DLL does not distinguish these). Auxiliary LastError={lastError}.";
        if (issues is null) throw new IOException(unavailable);
        issues.Add(unavailable);
        return null;
    }

    private static string? ReadIdentity(Ch341Native.Api api, uint index)
    {
        nint pointer = api.GetDeviceName(index);
        if (pointer == 0) return null;
        int length = 0;
        while (length < Ch341Native.MaxDevicePathSize && Marshal.ReadByte(pointer, length) != 0) length++;
        if (length == Ch341Native.MaxDevicePathSize)
            throw new IOException($"Index {index}: device name exceeds the header's 128-byte limit.");
        string identity = (Marshal.PtrToStringAnsi(pointer, length) ?? "").Trim();
        return identity.Length == 0 ? null : identity;
    }

    private ProgrammerDevice ReadDevice(OpenLease lease, CancellationToken token, string? expectedIdentity = null)
    {
        token.ThrowIfCancellationRequested();
        string identity = ReadIdentity(lease.Api, lease.Index)
            ?? throw new IOException($"Index {lease.Index}: CH341GetDeviceName returned NULL; no identity or device row is fabricated.");
        if (!StringComparer.OrdinalIgnoreCase.Equals(identity, lease.DevicePath))
            throw new IOException($"Index {lease.Index}: identity changed during connection.");
        if (expectedIdentity is not null && !StringComparer.OrdinalIgnoreCase.Equals(identity, expectedIdentity))
            throw new IOException($"Index {lease.Index}: device identity changed since discovery. Scan again before connecting.");
        token.ThrowIfCancellationRequested();
        if (lease.Api.SetTimeout is { } timeout && !timeout(lease.Index, 500, 500))
            throw new IOException($"Index {lease.Index}: CH341SetTimeout failed (auxiliary LastError={Marshal.GetLastPInvokeError()}).");
        token.ThrowIfCancellationRequested();
        uint? revision = lease.Api.GetVerIC?.Invoke(lease.Index);
        token.ThrowIfCancellationRequested();
        if (revision == 0)
            throw new IOException($"Index {lease.Index}: CH341GetVerIC reports an invalid device; scan again.");
        var capability = InferCapabilities(identity, revision);
        return new ProgrammerDevice(Id, lease.Index, identity, capability.Known ? "CH341A parallel programmer" : "CH341 (unqualified interface)",
            capability.Functions, capability.Known,
            $"Chip revision: {(revision is uint value ? $"0x{value:X}" : "unavailable")}. {capability.Note} Lifecycle only; no bus initialized or transfers exposed.");
    }

    private Exception? CloseLease(OpenLease lease)
    {
        try
        {
            if (lease.NativeOpen)
            {
                // Header return type is VOID: never invent a BOOL result or infer success from LastError.
                lease.Api.CloseDevice(lease.Index);
                lease.NativeOpen = false;
            }
            lease.Identity?.Dispose();
            lease.Slot.Dispose();
            Leases.Remove(lease.Index);
            if (ReferenceEquals(connection, lease.Session)) Volatile.Write(ref connection, null);
            return null;
        }
        catch (Exception error)
        {
            lease.CloseFailed = true;
            return new IOException($"Index {lease.Index}: cleanup did not complete; leases retained. Retry Disconnect/Dispose on the owning adapter.", error);
        }
    }

    private void CleanupAfterFailure(OpenLease lease, Exception original)
    {
        Exception? cleanup = CloseLease(lease);
        if (cleanup is not null) throw new AggregateException("CH341 operation failed and cleanup also failed; ownership retained.", original, cleanup);
    }

    private void DisconnectCore()
    {
        var errors = new List<Exception>();
        foreach (OpenLease lease in Leases.Values.Where(lease => ReferenceEquals(lease.Owner, this)).ToArray())
        {
            Exception? error = CloseLease(lease);
            if (error is not null) errors.Add(error);
        }
        if (errors.Count != 0) throw new AggregateException("CH341 cleanup incomplete; ownership retained.", errors);
    }

    private static async Task<T> SerializedAsync<T>(Func<T> action, CancellationToken token)
    {
        await NativeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => { token.ThrowIfCancellationRequested(); return action(); }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { NativeGate.Release(); }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
