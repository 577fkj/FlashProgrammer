using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

/// <summary>Owns adapters and one session. Callers decide when to scan; no automatic bus initialization occurs.</summary>
public sealed class ProgrammerManager : IAsyncDisposable
{
    private readonly IProgrammerBackend[] backends;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<IProgrammerBackend> disposedBackends = new(ReferenceEqualityComparer.Instance);
    private IProgrammerBackend? activeBackend;
    private ProgrammerConnection? current;
    private ProgrammerScanResult lastScan = new(Array.AsReadOnly(Array.Empty<ProgrammerDevice>()),
        Array.AsReadOnly(Array.Empty<string>()));
    private bool cleanupRequired;
    private bool disposeRequested;

    public ProgrammerManager(IEnumerable<IProgrammerBackend> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        this.backends = backends.ToArray();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (IProgrammerBackend backend in this.backends)
        {
            ArgumentNullException.ThrowIfNull(backend);
            ArgumentException.ThrowIfNullOrWhiteSpace(backend.Id);
            if (!ids.Add(backend.Id))
                throw new ArgumentException($"Duplicate backend ID: {backend.Id}.", nameof(backends));
            if (backend.Connection is not null)
                throw new ArgumentException($"Backend {backend.Id} must be disconnected before ownership is transferred.", nameof(backends));
        }
        Array.Sort(this.backends, (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Id, right.Id));
    }

    public ProgrammerConnection? Current => Volatile.Read(ref current);
    public bool HasOwnedAdapter => Volatile.Read(ref activeBackend) is not null;
    public bool RequiresCleanup => Volatile.Read(ref cleanupRequired);
    public ProgrammerScanResult LastScan => Volatile.Read(ref lastScan);
    private bool HasSpiSession => !disposeRequested && !RequiresCleanup && Current is { } session &&
        session.Device.CapabilitiesKnown && session.Device.Functions.HasFlag(ProgrammerFunctions.Spi) &&
        Volatile.Read(ref activeBackend)?.Connection == session;
    public bool CanReadNorJedecId => HasSpiSession && Volatile.Read(ref activeBackend) is IProgrammerNorIdReader;
    public bool CanReadNorMemory => HasSpiSession &&
        Volatile.Read(ref activeBackend) is IProgrammerNorMemoryReader { CanReadNorMemory: true };

    public Task<byte[]> ReadNorJedecIdAsync(CancellationToken token = default, Guid? expectedSessionId = null)
        => LockedAsync(async () =>
        {
            RequireSpiSession(expectedSessionId);
            if (activeBackend is not IProgrammerNorIdReader reader)
                throw new NotSupportedException($"Backend {activeBackend?.Id ?? "(none)"} does not implement SPI NOR identification.");
            byte[] id = await reader.ReadJedecIdAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireSpiSession(expectedSessionId);
            if (id.Length != 3) throw new IOException("The backend returned an invalid JEDEC ID length.");
            if (id.All(b => b == 0) || id.All(b => b == 255))
                throw new IOException($"JEDEC identification failed ({Convert.ToHexString(id)}): check power, wiring and chip state.");
            return id;
        }, token);

    /// <summary>One exclusive task from validation through final file promotion; never switches sessions between chunks.</summary>
    public Task<NorReadResult> ReadNorToFileAsync(Guid expectedSessionId, NorReadPlan plan, string destination,
        IProgress<long>? progress = null, CancellationToken token = default)
        => LockedAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(plan);
            RequireSpiSession(expectedSessionId);
            if (activeBackend is not IProgrammerNorMemoryReader { CanReadNorMemory: true } reader)
                throw new NotSupportedException("The active backend does not provide bounded NOR memory reads.");
            return await NorReadFile.ReadAsync(plan, destination, (address, length, cancellation) =>
                ReadNorChunkAsync(expectedSessionId, reader, plan, address, length, cancellation), progress, token).ConfigureAwait(false);
        }, token);

    public Task<NorRangeCheckResult> VerifyNorAsync(Guid expectedSessionId, NorReadPlan plan, Stream expected,
        long expectedOffset = 0, IProgress<long>? progress = null, CancellationToken token = default)
        => LockedAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(plan);
            RequireSpiSession(expectedSessionId);
            if (activeBackend is not IProgrammerNorMemoryReader { CanReadNorMemory: true } reader)
                throw new NotSupportedException("The active backend does not provide bounded NOR memory reads.");
            return await NorRangeCheck.VerifyAsync(plan, expected, expectedOffset,
                (address, length, cancellation) => ReadNorChunkAsync(expectedSessionId, reader, plan, address, length, cancellation),
                progress, token).ConfigureAwait(false);
        }, token);

    public Task<NorRangeCheckResult> CheckNorErasedAsync(Guid expectedSessionId, NorReadPlan plan,
        bool stopAtFirstDifference = false, IProgress<long>? progress = null, CancellationToken token = default)
        => LockedAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(plan);
            RequireSpiSession(expectedSessionId);
            if (activeBackend is not IProgrammerNorMemoryReader { CanReadNorMemory: true } reader)
                throw new NotSupportedException("The active backend does not provide bounded NOR memory reads.");
            return await NorRangeCheck.CheckErasedAsync(plan,
                (address, length, cancellation) => ReadNorChunkAsync(expectedSessionId, reader, plan, address, length, cancellation),
                stopAtFirstDifference, progress, token).ConfigureAwait(false);
        }, token);

    private async Task<byte[]> ReadNorChunkAsync(Guid expectedSessionId, IProgrammerNorMemoryReader reader,
        NorReadPlan plan, uint address, int length, CancellationToken token)
    {
        RequireSpiSession(expectedSessionId);
        byte[] bytes = await reader.ReadNorMemoryAsync(plan.Command, address, length, token, plan.ClockIndex).ConfigureAwait(false);
        RequireSpiSession(expectedSessionId);
        return bytes;
    }

    private void RequireSpiSession(Guid? expectedSessionId)
    {
        if (!HasSpiSession || (expectedSessionId.HasValue && current!.SessionId != expectedSessionId.Value))
            throw new InvalidOperationException("The confirmed SPI session changed or requires cleanup; reconnect and confirm a new operation.");
    }

    public Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
        => LockedAsync(() => ScanCoreAsync(token), token);

    public Task<ProgrammerConnection?> AutoConnectAsync(CancellationToken token = default)
        => LockedAsync(async () =>
        {
            ProgrammerScanResult scan = await ScanCoreAsync(token).ConfigureAwait(false);
            if (activeBackend is not null)
                return current;

            foreach (ProgrammerDevice device in scan.Devices)
            {
                if (!device.CapabilitiesKnown || device.Functions == ProgrammerFunctions.None)
                    continue;
                token.ThrowIfCancellationRequested();
                try
                {
                    ProgrammerConnection opened = await ConnectCoreAsync(device, token).ConfigureAwait(false);
                    if (opened.Device.CapabilitiesKnown && opened.Device.Functions != ProgrammerFunctions.None)
                        return opened;
                    await DisconnectCoreAsync().ConfigureAwait(false);
                    AddIssue($"{device.BackendId}[{device.Index}]: capabilities were not confirmed after open; automatic connection skipped.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    AddIssue($"{device.BackendId}[{device.Index}]: {error.Message}");
                    // A failed close still owns the adapter; never move on to another device in that state.
                    if (activeBackend is not null)
                        throw;
                }
            }
            token.ThrowIfCancellationRequested();
            return null;
        }, token);

    public Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default)
        => LockedAsync(() => ConnectCoreAsync(device, token), token);

    public Task DisconnectAsync(CancellationToken token = default)
        => LockedAsync(async () => { await DisconnectCoreAsync().ConfigureAwait(false); return 0; }, token);

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            disposeRequested = true;
            var errors = new List<Exception>();
            try { await DisconnectCoreAsync().ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }

            foreach (IProgrammerBackend backend in backends)
            {
                if (disposedBackends.Contains(backend))
                    continue;
                try
                {
                    await backend.DisposeAsync().ConfigureAwait(false);
                    if (backend.Connection is not null)
                        throw new IOException($"Backend {backend.Id} reported disposal success but still has a session.");
                    disposedBackends.Add(backend);
                    if (ReferenceEquals(activeBackend, backend))
                        ClearConnection();
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0)
                throw new AggregateException("One or more programmer adapters could not be closed or disposed.", errors);
        }
        finally { gate.Release(); }
    }

    private async Task<ProgrammerScanResult> ScanCoreAsync(CancellationToken token)
    {
        if (activeBackend is not null)
        {
            if (cleanupRequired) throw new InvalidOperationException("Disconnect the retained adapter to retry cleanup before scanning.");
            if (activeBackend is IProgrammerConnectionMonitor monitor &&
                !await monitor.IsConnectionAliveAsync(token).ConfigureAwait(false))
                await DisconnectCoreAsync().ConfigureAwait(false);
            else
            {
                var cached = new ProgrammerScanResult(Array.AsReadOnly(current is null ? Array.Empty<ProgrammerDevice>() : [current.Device]),
                    Array.AsReadOnly(activeBackend is IProgrammerConnectionMonitor ? Array.Empty<string>() :
                        new[] { "Active session shown from cache; release it before discovering other devices." }));
                Volatile.Write(ref lastScan, cached);
                return cached;
            }
        }
        var devices = new List<ProgrammerDevice>();
        var issues = new List<string>();
        foreach (IProgrammerBackend backend in backends)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ProgrammerScanResult scan = await backend.ScanAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                issues.AddRange(scan.Issues.Select(issue => $"{backend.Id}: {issue}"));
                var candidates = new List<ProgrammerDevice>();
                foreach (ProgrammerDevice device in scan.Devices)
                {
                    if (device is null || !Same(device.BackendId, backend.Id) || string.IsNullOrWhiteSpace(device.Identity))
                    {
                        issues.Add($"{backend.Id}: skipped a device with missing or mismatched backend/identity information.");
                        continue;
                    }
                    candidates.Add(device with { BackendId = backend.Id, Identity = device.Identity.Trim() });
                }

                var ambiguousSlots = candidates.GroupBy(device => device.Index)
                    .Where(group => group.Select(device => device.Identity).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                    .Select(group => group.Key).ToHashSet();
                foreach (var group in candidates.GroupBy(device => device.Identity, StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Select(device => device.Index).Distinct().Skip(1).Any() ||
                        group.Any(device => ambiguousSlots.Contains(device.Index)) ||
                        group.Select(device => (device.CapabilitiesKnown, device.Functions)).Distinct().Skip(1).Any())
                    {
                        issues.Add($"{backend.Id}: skipped ambiguous identity '{group.Key}'.");
                        continue;
                    }
                    devices.Add(group.First());
                }
            }
            catch (Exception error)
            {
                // Scan may fail while closing a temporary open, without a publishable Connection.
                // Drain that adapter before another backend can open; retain failed cleanup for explicit retry.
                try
                {
                    await backend.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                    if (backend.Connection is not null) throw new IOException("Scan cleanup left a live session.");
                }
                catch (Exception cleanupError)
                {
                    activeBackend = backend;
                    cleanupRequired = true;
                    throw new AggregateException("Scan failed and adapter cleanup is still required.", error, cleanupError);
                }
                if (error is OperationCanceledException && token.IsCancellationRequested) throw;
                issues.Add($"{backend.Id}: scan failed: {error.Message}");
            }
        }
        token.ThrowIfCancellationRequested();
        var snapshot = new ProgrammerScanResult(Array.AsReadOnly(devices
            .OrderBy(device => device.BackendId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Index)
            .ThenBy(device => device.Identity, StringComparer.OrdinalIgnoreCase).ToArray()), issues.AsReadOnly());
        Volatile.Write(ref lastScan, snapshot);
        return snapshot;
    }

    private async Task<ProgrammerConnection> ConnectCoreAsync(ProgrammerDevice device, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrWhiteSpace(device.Identity);
        if (activeBackend is not null)
            throw new InvalidOperationException("Disconnect the current session before connecting again.");
        IProgrammerBackend backend = backends.FirstOrDefault(candidate => Same(candidate.Id, device.BackendId))
            ?? throw new ArgumentException($"Unknown backend: {device.BackendId}.", nameof(device));
        if (backend.Connection is not null)
            throw new InvalidOperationException($"Backend {backend.Id} already has a session; it will not be replaced.");
        token.ThrowIfCancellationRequested();

        activeBackend = backend;
        try
        {
            ProgrammerConnection? opened = await backend.ConnectAsync(device, token).ConfigureAwait(false);
            ProgrammerConnection? reported = backend.Connection;
            if (!Matches(opened, device) || reported is null || reported != opened)
                throw new IOException($"Backend {backend.Id} returned a mismatched device or session identity.");
            Volatile.Write(ref current, opened);
            token.ThrowIfCancellationRequested();
            return opened!;
        }
        catch (Exception error)
        {
            // Keep ownership even when no trustworthy session was returned; never publish a mismatched session.
            cleanupRequired = true;
            try { await DisconnectCoreAsync().ConfigureAwait(false); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Connection failed and its adapter could not be closed.", error, cleanupError);
            }
            throw;
        }
    }

    private async Task DisconnectCoreAsync()
    {
        if (activeBackend is null)
            return;
        // Once closing begins cancellation cannot abandon ownership halfway through cleanup.
        cleanupRequired = true;
        await activeBackend.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        if (activeBackend.Connection is not null)
            throw new IOException($"Backend {activeBackend.Id} reported close success but still has a session.");
        ClearConnection();
    }

    private void ClearConnection()
    {
        Volatile.Write(ref current, null);
        activeBackend = null;
        cleanupRequired = false;
    }

    private void AddIssue(string issue)
        => Volatile.Write(ref lastScan, new ProgrammerScanResult(lastScan.Devices,
            Array.AsReadOnly(lastScan.Issues.Append(issue).ToArray())));

    private static bool Same(string? left, string? right)
        => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    private static bool Matches(ProgrammerConnection? connection, ProgrammerDevice expected)
        => connection is not null && connection.SessionId != Guid.Empty && connection.Device is not null &&
            Same(connection.Device.BackendId, expected.BackendId) && connection.Device.Index == expected.Index &&
            !string.IsNullOrWhiteSpace(connection.Device.Identity) &&
            Same(connection.Device.Identity.Trim(), expected.Identity.Trim());

    private async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposeRequested, this);
            token.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
