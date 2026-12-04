using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class ProgrammerChecks
{
    // All adapters here are fakes. File leases use unique fake identities, never hardware slots.
    public static async Task RunAsync()
    {
        await ChoiceAndSnapshotsAsync();
        await IdentificationGatesAsync();
        await NorReadOwnershipAsync();
        await NorRangeCheckOwnershipAsync();
        await NorRangeCheckGatesAsync();
        await NorRangeCheckEndsAsync();
        await NorRangeCheckRecoveryAsync();
        await ScanFailuresAsync();
        await ScanCleanupAndCapabilityChangeAsync();
        await OccupiedAndReleaseAsync();
        await ConcurrentAndCancellationAsync();
        await MismatchAndCloseFailureAsync();
        await DisposalAsync();
        Console.WriteLine("Programmer checks passed (offline fake adapters, ownership, cancellation and disposal).");
    }

    private static async Task ChoiceAndSnapshotsAsync()
    {
        var first = new FakeBackend("a");
        var later = new FakeBackend("z");
        ProgrammerDevice unknown = Device(first, 0) with { CapabilitiesKnown = false };
        ProgrammerDevice zero = Device(first, 1) with { Functions = ProgrammerFunctions.None };
        ProgrammerDevice selected = Device(first, 3);
        first.Devices.AddRange([Device(first, 8), zero, selected, unknown,
            selected with { Identity = "  " + selected.Identity.ToUpperInvariant() + "  " }]);
        later.Devices.Add(Device(later, 0));
        await using var manager = new ProgrammerManager([later, first]);
        ProgrammerScanResult scan = await manager.ScanAsync();
        Check(scan.Devices.Count == 5 && scan.Devices[0] == unknown,
            "scan sorts by backend/index, deduplicates normalized identities, and retains unknown capabilities");
        Check(scan.Devices is IList<ProgrammerDevice> { IsReadOnly: true } &&
            scan.Issues is IList<string> { IsReadOnly: true }, "scan lists cannot be mutated");
        first.Devices.Add(Device(first, 99));
        first.Issues.Add("later mutation");
        Check(scan.Devices.Count == 5 && scan.Issues.Count == 0, "scan is detached from mutable adapter lists");
        first.Devices.RemoveAt(first.Devices.Count - 1);
        first.Issues.Clear();

        ProgrammerConnection? connection = await manager.AutoConnectAsync();
        Check(connection?.Device == selected && first.ConnectCount == 1 && later.ConnectCount == 0,
            "auto chooses the first usable device deterministically, not constructor or scan enumeration order");
        int scans = first.ScanCount + later.ScanCount;
        Check(await manager.AutoConnectAsync() == connection && first.ConnectCount == 1 &&
            first.ScanCount + later.ScanCount == scans, "auto does not scan or reconnect while connected");
        await ExpectAsync<InvalidOperationException>(() => manager.ConnectAsync(later.Devices[0]));
        Check(manager.Current == connection && first.DisconnectCount == 0,
            "manual connect cannot replace an existing session");
        await manager.ScanAsync();
        Check(manager.Current == connection && first.ConnectCount == 1, "explicit scan preserves the current session");
        await manager.DisconnectAsync();
        Check(manager.Current is null && first.Connection is null, "disconnect releases session state");
        Check(!(await manager.ConnectAsync(unknown)).Device.CapabilitiesKnown,
            "manual lifecycle connection does not invent capabilities or initialize a bus");

        var unusable = new FakeBackend("unusable");
        unusable.Devices.AddRange([Device(unusable, 0) with { CapabilitiesKnown = false },
            Device(unusable, 1) with { Functions = ProgrammerFunctions.None }]);
        await using var noCapabilities = new ProgrammerManager([unusable]);
        Check(await noCapabilities.AutoConnectAsync() is null && unusable.ConnectCount == 0,
            "unknown and known-zero capabilities are never auto-selected");
        await using var empty = new ProgrammerManager([]);
        Check(await empty.AutoConnectAsync() is null && empty.LastScan.Devices.Count == 0,
            "no adapters is a valid disconnected state");
    }

    private static async Task IdentificationGatesAsync()
    {
        var spi = new FakeBackend("nor-id-spi");
        await using (var manager = new ProgrammerManager([spi]))
        {
            await manager.ConnectAsync(Device(spi, 0));
            Check(manager.CanReadNorJedecId, "confirmed SPI session advertises the optional NOR ID operation");
            Check((await manager.ReadNorJedecIdAsync()).SequenceEqual(new byte[] { 0xEF, 0x40, 0x17 }) &&
                spi.IdentificationCount == 1, "explicit NOR ID operation is delegated once to the owned backend");
        }

        foreach ((string id, bool known, ProgrammerFunctions functions) in new[]
        {
            ("nor-id-i2c", true, ProgrammerFunctions.I2c),
            ("nor-id-unknown", false, ProgrammerFunctions.Spi)
        })
        {
            var backend = new FakeBackend(id);
            ProgrammerDevice candidate = Device(backend, 0) with { CapabilitiesKnown = known, Functions = functions };
            await using var manager = new ProgrammerManager([backend]);
            await manager.ConnectAsync(candidate);
            Check(!manager.CanReadNorJedecId, "I2C-only or unknown session hides the NOR ID action");
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorJedecIdAsync());
            var plan = new NorReadPlan("fake-nor", new string('A', 64), 1 << 20, 0, 1, NorReadCommand.Read03);
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorToFileAsync(manager.Current!.SessionId, plan,
                Path.Combine(Path.GetTempPath(), "must-not-create-" + Guid.NewGuid().ToString("N"))));
            Check(!manager.CanReadNorMemory && backend.MemoryReadCount == 0 && backend.IdentificationCount == 0,
                "unsupported sessions never invoke an ID or memory reader");
        }
    }

    private static async Task NorReadOwnershipAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "FlashProgrammer-manager-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var backend = new FakeBackend("nor-memory");
        await using var manager = new ProgrammerManager([backend]);
        var plan = new NorReadPlan("fake-nor", new string('A', 64), 1 << 20, 0x123, 65537, NorReadCommand.Read03, 30000000);
        try
        {
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorToFileAsync(Guid.NewGuid(), plan, Path.Combine(directory, "disconnected.bin")));
            ProgrammerConnection session = await manager.ConnectAsync(Device(backend, 0));
            Check(manager.CanReadNorMemory, "SPI memory reader is advertised only for the owned session");
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorToFileAsync(Guid.NewGuid(), plan, Path.Combine(directory, "stale.bin")));
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorJedecIdAsync(expectedSessionId: Guid.NewGuid()));
            Check(backend.MemoryReadCount == 0 && backend.IdentificationCount == 0 && Directory.GetFiles(directory).Length == 0,
                "stale confirmations fail before creating output or accessing the bus");
            backend.CanReadNorMemory = false;
            Check(!manager.CanReadNorMemory, "missing optional exports hide memory reading");
            await ExpectAsync<NotSupportedException>(() => manager.ReadNorToFileAsync(session.SessionId, plan, Path.Combine(directory, "unsupported.bin")));
            backend.CanReadNorMemory = true;
            foreach (byte value in new byte[] { 0, 255 })
            {
                backend.IdResponse = [value, value, value];
                await ExpectAsync<IOException>(() => manager.ReadNorJedecIdAsync(expectedSessionId: session.SessionId));
            }
            backend.IdResponse = [0xEF, 0x40, 0x17];

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.BeforeMemoryRead = async cancellation => { entered.TrySetResult(); await release.Task.WaitAsync(cancellation); };
            Task<NorReadResult> reading = manager.ReadNorToFileAsync(session.SessionId, plan, Path.Combine(directory, "success.bin"));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task<byte[]> id = manager.ReadNorJedecIdAsync(expectedSessionId: session.SessionId);
                Task disconnect = manager.DisconnectAsync();
                using var cancellation = new CancellationTokenSource();
                Task<NorReadResult> canceled = manager.ReadNorToFileAsync(session.SessionId, plan, Path.Combine(directory, "queued.bin"), token: cancellation.Token);
                cancellation.Cancel();
                await ExpectAsync<OperationCanceledException>(() => canceled);
                Check(!id.IsCompleted && !disconnect.IsCompleted && backend.DisconnectCount == 0 && backend.MemoryReadCount == 1,
                    "whole read task excludes identification, release and canceled queued tasks");
                release.TrySetResult();
                NorReadResult result = await reading;
                await id;
                await disconnect;
                Check(result.ValidLength == plan.Length && backend.MemoryReadCount == 2 && backend.LastReadClock == 1 && !backend.ConcurrentCallObserved && manager.Current is null,
                    "one session spans every chunk and final promotion before queued release");
            }
            finally { release.TrySetResult(); await reading; }

            session = await manager.ConnectAsync(Device(backend, 0));
            backend.DisconnectFailures = 1;
            await ExpectAsync<IOException>(() => manager.DisconnectAsync());
            int reads = backend.MemoryReadCount, ids = backend.IdentificationCount;
            Check(!manager.CanReadNorMemory && !manager.CanReadNorJedecId, "pending cleanup hides every read operation");
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorToFileAsync(session.SessionId, plan, Path.Combine(directory, "retained.bin")));
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorJedecIdAsync());
            Check(backend.MemoryReadCount == reads && backend.IdentificationCount == ids, "pending cleanup never calls a reader");
            await manager.DisconnectAsync();
            session = await manager.ConnectAsync(Device(backend, 0));
            backend.ChangeSession();
            Check(!manager.CanReadNorMemory && !manager.CanReadNorJedecId, "backend session drift fails closed");
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorToFileAsync(session.SessionId, plan, Path.Combine(directory, "drift.bin")));
            await ExpectAsync<InvalidOperationException>(() => manager.ReadNorJedecIdAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task NorRangeCheckOwnershipAsync()
    {
        var backend = new FakeBackend("nor-range-check");
        await using var manager = new ProgrammerManager([backend]);
        ProgrammerConnection session = await manager.ConnectAsync(Device(backend, 0));
        const long start = 0x1000001;
        const int length = NorReadPlan.ChunkBytes + 1;
        var plan = new NorReadPlan("fake-nor", new string('A', 64), 1L << 32, start, length, NorReadCommand.Read13, 30000000);
        byte[] image = Enumerable.Range(0, length).Select(i => (byte)(start + i)).ToArray();
        using (var expected = new MemoryStream(image, writable: false))
        {
            NorRangeCheckResult match = await manager.VerifyNorAsync(session.SessionId, plan, expected);
            Check(match.IsComplete && match.DifferenceCount == 0 && backend.MemoryReadCount == 2 && backend.LastReadClock == 1,
                "manager holds the confirmed session across dedicated-13 verification chunks");
        }

        NorRangeCheckResult blank = await manager.CheckNorErasedAsync(session.SessionId,
            new NorReadPlan("fake-nor", new string('A', 64), 1L << 32, start, 4, NorReadCommand.Read13, 15000000),
            stopAtFirstDifference: true);
        Check(!blank.IsComplete && blank.BytesChecked == 1 && blank.DifferenceCount == 1 && blank.FirstDifferenceAddress == start &&
            backend.MemoryReadCount == 3 && backend.LastReadClock == 2, "manager propagates blank-check clock, opcode and address");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int blockedCalls = 0;
        backend.BeforeMemoryRead = async cancellation =>
        {
            if (Interlocked.Increment(ref blockedCalls) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
        };
        using var gatedExpected = new MemoryStream(image, writable: false);
        Task<NorRangeCheckResult> verifying = manager.VerifyNorAsync(session.SessionId, plan, gatedExpected);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task disconnect = manager.DisconnectAsync();
            using var queuedCancellation = new CancellationTokenSource();
            Task<NorRangeCheckResult> queued = manager.CheckNorErasedAsync(session.SessionId, plan,
                token: queuedCancellation.Token);
            queuedCancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => queued);
            Check(!disconnect.IsCompleted && !verifying.IsCompleted && backend.DisconnectCount == 0,
                "a full verification owns the programmer until all chunks finish");
            release.TrySetResult();
            NorRangeCheckResult finished = await verifying;
            await disconnect;
            Check(finished.IsComplete && manager.Current is null && !backend.ConcurrentCallObserved,
                "queued disconnect runs only after the range check releases its session");
        }
        finally { release.TrySetResult(); }

        session = await manager.ConnectAsync(Device(backend, 0));
        backend.BeforeMemoryRead = _ => { backend.ChangeSession(); return Task.CompletedTask; };
        NorRangeCheckException changed = await ExpectAsync<NorRangeCheckException>(() => manager.CheckNorErasedAsync(session.SessionId,
            new NorReadPlan("fake-nor", new string('A', 64), 1L << 24, 0, 2, NorReadCommand.Read03)));
        Check(backend.MemoryReadCount == 6 && changed.InnerException is InvalidOperationException &&
            changed.PartialResult.BytesChecked == 0,
            "session drift invalidates the current chunk while retaining the original cause and zero checked bytes");
        backend.BeforeMemoryRead = null;
    }

    private static async Task NorRangeCheckGatesAsync()
    {
        var plan = new NorReadPlan("fake-check-gates", new string('B', 64), 1 << 20, 0, 1, NorReadCommand.Read03);
        var backend = new FakeBackend("nor-check-gates");
        await using var manager = new ProgrammerManager([backend]);
        using var expected = new MemoryStream(new byte[] { 0 }, writable: false);

        async Task RejectBothAsync<T>(Guid sessionId) where T : Exception
        {
            int reads = backend.MemoryReadCount;
            await ExpectAsync<T>(() => manager.VerifyNorAsync(sessionId, plan, expected));
            await ExpectAsync<T>(() => manager.CheckNorErasedAsync(sessionId, plan));
            Check(backend.MemoryReadCount == reads, "rejected verification and blank check never enter the backend");
        }

        await RejectBothAsync<InvalidOperationException>(Guid.NewGuid());
        foreach ((bool known, ProgrammerFunctions functions) in new[]
        {
            (false, ProgrammerFunctions.Spi), (true, ProgrammerFunctions.I2c)
        })
        {
            ProgrammerConnection unsupported = await manager.ConnectAsync(Device(backend, 0) with
                { CapabilitiesKnown = known, Functions = functions });
            await RejectBothAsync<InvalidOperationException>(unsupported.SessionId);
            await manager.DisconnectAsync();
        }
        ProgrammerConnection session = await manager.ConnectAsync(Device(backend, 0));
        await RejectBothAsync<InvalidOperationException>(Guid.NewGuid());
        backend.CanReadNorMemory = false;
        await RejectBothAsync<NotSupportedException>(session.SessionId);
        backend.CanReadNorMemory = true;
        backend.DisconnectFailures = 1;
        await ExpectAsync<IOException>(() => manager.DisconnectAsync());
        await RejectBothAsync<InvalidOperationException>(session.SessionId);
        await manager.DisconnectAsync();
        session = await manager.ConnectAsync(Device(backend, 0));
        backend.ChangeSession();
        await RejectBothAsync<InvalidOperationException>(session.SessionId);
        await manager.DisconnectAsync();
        session = await manager.ConnectAsync(Device(backend, 0));

        // Blank checking itself must hold the same whole-operation gate as verification.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeMemoryRead = async cancellation =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellation);
        };
        var twoChunks = new NorReadPlan("fake-check-gates", new string('B', 64), 1 << 20,
            0, NorReadPlan.ChunkBytes + 1, NorReadCommand.Read03);
        Task<NorRangeCheckResult> blank = manager.CheckNorErasedAsync(session.SessionId, twoChunks);
        Task? disconnect = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            disconnect = manager.DisconnectAsync();
            Check(!disconnect.IsCompleted && !blank.IsCompleted,
                "full blank scan excludes disconnect while its chunk is active");
            release.TrySetResult();
            NorRangeCheckResult result = await blank;
            await disconnect;
            Check(result.IsComplete && result.BytesChecked == twoChunks.Length &&
                backend.MemoryReadCount == 2 && !backend.ConcurrentCallObserved && manager.Current is null,
                "full blank scan retains session ownership through all chunks before release");
        }
        finally
        {
            release.TrySetResult();
            await blank;
            if (disconnect is not null) await disconnect;
        }
    }

    private static async Task NorRangeCheckEndsAsync()
    {
        var backend = new FakeBackend("nor-check-last-address");
        await using var manager = new ProgrammerManager([backend]);
        ProgrammerConnection session = await manager.ConnectAsync(Device(backend, 0));
        foreach (NorReadCommand command in new[] { NorReadCommand.Read03, NorReadCommand.Read13 })
        {
            long limit = NorReadPlan.AddressLimit(command);
            var plan = new NorReadPlan("last-legal-byte", new string('C', 64), limit, limit - 1, 1, command);
            using var expected = new MemoryStream(new byte[] { 0xFF }, writable: false);
            NorRangeCheckResult verified = await manager.VerifyNorAsync(session.SessionId, plan, expected);
            NorRangeCheckResult erased = await manager.CheckNorErasedAsync(session.SessionId, plan);
            Check(verified.IsComplete && verified.DifferenceCount == 0 && erased.IsComplete &&
                erased.DifferenceCount == 0 && erased.BytesChecked == 1,
                "verification and all-FF blank checks compare the last legal 03/13 byte without wrapping the address");
        }
        Check(backend.MemoryReadCount == 4, "last-address checks issue exactly one read per comparison");
    }

    private static async Task NorRangeCheckRecoveryAsync()
    {
        var backend = new FakeBackend("nor-check-recovery");
        await using var manager = new ProgrammerManager([backend]);
        ProgrammerConnection session = await manager.ConnectAsync(Device(backend, 0));
        var plan = new NorReadPlan("recovery", new string('D', 64), 1024, 0, 4, NorReadCommand.Read03);
        var cause = new IOException("synthetic backend read failure");
        backend.BeforeMemoryRead = _ => throw cause;
        NorRangeCheckException failure = await ExpectAsync<NorRangeCheckException>(() =>
            manager.CheckNorErasedAsync(session.SessionId, plan));
        Check(ReferenceEquals(failure.InnerException, cause) && failure.PartialResult.BytesChecked == 0,
            "manager retains the original failure cause and compared prefix");
        backend.BeforeMemoryRead = null;
        using var expected = new MemoryStream(new byte[] { 0, 1, 2, 3 }, writable: false);
        Check((await manager.VerifyNorAsync(session.SessionId, plan, expected)).DifferenceCount == 0,
            "failed comparison releases the manager gate for a new explicitly requested check");

        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeMemoryRead = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        Task<NorRangeCheckResult> checking = manager.CheckNorErasedAsync(session.SessionId, plan, token: cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => checking);
        }
        finally { cancellation.Cancel(); }
        backend.BeforeMemoryRead = null;
        await manager.DisconnectAsync();
        Check(manager.Current is null && !backend.ConcurrentCallObserved,
            "active blank-check cancellation releases the manager gate and allows clean disconnect");
    }

    private static async Task ScanFailuresAsync()
    {
        var failed = new FakeBackend("a") { ScanError = new IOException("unavailable adapter") };
        var usable = new FakeBackend("b");
        var later = new FakeBackend("z");
        ProgrammerDevice good = Device(usable, 0);
        ProgrammerDevice alias = Device(usable, 2);
        ProgrammerDevice slot = Device(usable, 6);
        ProgrammerDevice conflict = Device(usable, 9);
        usable.Devices.AddRange([good, good, Device(usable, 1) with { Identity = " " },
            Device(usable, 4) with { BackendId = "wrong" }, alias, alias with { Index = 3 },
            slot, slot with { Identity = "another-identity" }, conflict,
            conflict with { CapabilitiesKnown = false }]);
        usable.Issues.Add("partial diagnostic");
        later.Devices.Add(Device(later, 0) with { Identity = good.Identity });
        await using var manager = new ProgrammerManager([later, failed, usable]);
        ProgrammerScanResult scan = await manager.ScanAsync();
        Check(scan.Devices.Count == 2 && scan.Devices[0] == good,
            "missing identities, identity aliases and conflicting slots/capabilities are excluded");
        Check(scan.Issues.Count >= 6 && scan.Issues.Any(issue => issue.Contains("unavailable adapter")) &&
            scan.Issues.Contains("b: partial diagnostic"), "per-adapter failures and diagnostics are preserved");
        Check((await manager.AutoConnectAsync())?.Device == good && failed.ScanCount == 2,
            "a broken adapter does not block a usable one");

        var connectFailure = new FakeBackend("c") { ConnectError = new IOException("open failed") };
        connectFailure.Devices.Add(Device(connectFailure, 0));
        var next = new FakeBackend("d");
        next.Devices.Add(Device(next, 0));
        await using var fallback = new ProgrammerManager([next, connectFailure]);
        Check((await fallback.AutoConnectAsync())?.Device.BackendId == next.Id &&
            connectFailure.DisconnectCount == 1 && fallback.LastScan.Issues.Any(issue => issue.Contains("open failed")),
            "auto cleans a failed open, records the failure, and tries another adapter");
    }

    private static async Task ScanCleanupAndCapabilityChangeAsync()
    {
        var retained = new FakeBackend("a-retained")
        {
            ScanError = new IOException("Temporary scan open could not close."),
            ScanLeavesOpen = true,
            DisconnectFailures = 1
        };
        retained.Devices.Add(Device(retained, 0));
        var next = new FakeBackend("z-next");
        next.Devices.Add(Device(next, 0));
        await using (var manager = new ProgrammerManager([retained, next]))
        {
            await ExpectAsync<AggregateException>(() => manager.AutoConnectAsync());
            Check(manager.Current is null && manager.HasOwnedAdapter && manager.RequiresCleanup && next.ConnectCount == 0,
                "failed scan close retains ownership and blocks automatic fallback");
            await ExpectAsync<InvalidOperationException>(() => manager.AutoConnectAsync());
            await manager.DisconnectAsync();
            Check(!manager.HasOwnedAdapter && !manager.RequiresCleanup && !retained.HasRetainedLease,
                "explicit disconnect retries a failed scan cleanup even without Current");
        }

        var downgraded = new FakeBackend("a-downgraded")
        {
            ReturnConnection = d => new(Guid.NewGuid(), d with { CapabilitiesKnown = false, Functions = ProgrammerFunctions.None })
        };
        downgraded.Devices.Add(Device(downgraded, 0));
        await using var fallback = new ProgrammerManager([downgraded, next]);
        Check((await fallback.AutoConnectAsync())?.Device.BackendId == next.Id && downgraded.DisconnectCount == 1 &&
            downgraded.Connection is null, "auto rechecks capabilities after open and closes an unqualified session before fallback");
    }

    private static async Task OccupiedAndReleaseAsync()
    {
        var backend = new FakeBackend("first") { UseIdentityLease = true };
        ProgrammerDevice occupied = Device(backend, 0);
        ProgrammerDevice available = Device(backend, 1);
        backend.Devices.AddRange([occupied, available]);
        using DeviceLease held = DeviceLease.TryAcquire("identity:" + occupied.Identity)
            ?? throw new Exception("Could not acquire a unique fake lease.");
        var manager = new ProgrammerManager([backend]);
        try
        {
            Check((await manager.AutoConnectAsync())?.Device == available && backend.ConnectCount == 2,
                "an occupied first slot is skipped without stealing its lease");
            Check(manager.LastScan.Issues.Any(issue => issue.Contains("occupied")), "occupied attempt is reported");
            CheckLeaseBusy(available.Identity);
            await manager.DisconnectAsync();
            using (DeviceLease released = DeviceLease.TryAcquire("identity:" + available.Identity)
                ?? throw new Exception("Disconnect did not release a fake identity lease.")) { }
            held.Dispose();
            Check((await manager.AutoConnectAsync())?.Device == occupied, "released first choice can be connected again");

            var other = new FakeBackend("other") { UseIdentityLease = true };
            other.Devices.AddRange([Device(other, 0) with { Identity = "  " + occupied.Identity.ToUpperInvariant() + "  " },
                Device(other, 1)]);
            await using var otherManager = new ProgrammerManager([other]);
            Check((await otherManager.AutoConnectAsync())?.Device.Index == 1 && manager.Current?.Device == occupied,
                "identity leases exclude another backend too, without altering its owner's session");
        }
        finally { await manager.DisposeAsync(); }
        using (DeviceLease released = DeviceLease.TryAcquire("identity:" + occupied.Identity)
            ?? throw new Exception("Disposal did not release a fake identity lease.")) { }
        await manager.DisposeAsync();
        Check(backend.DisposeCount == 1 && manager.Current is null, "successful disposal is idempotent");
        await ExpectAsync<ObjectDisposedException>(() => manager.ScanAsync());
    }

    private static async Task ConcurrentAndCancellationAsync()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend("concurrent")
        {
            BeforeScan = async token => { entered.TrySetResult(true); await release.Task.WaitAsync(token); }
        };
        backend.Devices.Add(Device(backend, 0));
        await using var manager = new ProgrammerManager([backend]);
        Task<ProgrammerScanResult> scanning = manager.ScanAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<ProgrammerConnection?>[] attempts = Enumerable.Range(0, 8).Select(_ => manager.AutoConnectAsync()).ToArray();
            using var queuedCancellation = new CancellationTokenSource();
            Task<ProgrammerScanResult> queued = manager.ScanAsync(queuedCancellation.Token);
            queuedCancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => queued);
            Check(backend.ScanCount == 1, "canceled gate waiter never calls an adapter");
            release.TrySetResult(true);
            await scanning;
            ProgrammerConnection?[] connections = await Task.WhenAll(attempts);
            Check(connections[0] is not null && connections.All(connection => connection == connections[0]) &&
                backend.ConnectCount == 1 && backend.ScanCount == 2, "concurrent auto calls create exactly one session");
            await Task.WhenAll(manager.ScanAsync(), manager.DisconnectAsync());
            Check(!backend.ConcurrentCallObserved && manager.Current is null, "scan/connect/disconnect adapter calls are serialized");
        }
        finally { release.TrySetResult(true); await scanning; }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        int calls = backend.ScanCount + backend.ConnectCount + backend.DisconnectCount;
        await ExpectAsync<OperationCanceledException>(() => manager.AutoConnectAsync(canceled.Token));
        await ExpectAsync<OperationCanceledException>(() => manager.ConnectAsync(backend.Devices[0], canceled.Token));
        await ExpectAsync<OperationCanceledException>(() => manager.DisconnectAsync(canceled.Token));
        Check(calls == backend.ScanCount + backend.ConnectCount + backend.DisconnectCount, "pre-cancellation causes no adapter calls");

        using var scanCancellation = new CancellationTokenSource();
        ProgrammerScanResult previous = manager.LastScan;
        backend.BeforeScan = _ => { scanCancellation.Cancel(); return Task.CompletedTask; };
        await ExpectAsync<OperationCanceledException>(() => manager.ScanAsync(scanCancellation.Token));
        Check(ReferenceEquals(previous, manager.LastScan), "canceled scan preserves the previous complete snapshot");
        backend.BeforeScan = null;
        using var connectCancellation = new CancellationTokenSource();
        backend.AfterOpen = () => connectCancellation.Cancel();
        await ExpectAsync<OperationCanceledException>(() => manager.ConnectAsync(backend.Devices[0], connectCancellation.Token));
        Check(manager.Current is null && backend.Connection is null && !backend.LastDisconnectToken.CanBeCanceled,
            "cancellation after opening is cleaned with CancellationToken.None");
        using var failedAttemptCancellation = new CancellationTokenSource();
        backend.AfterOpen = () => { failedAttemptCancellation.Cancel(); throw new IOException("Canceled failed open."); };
        await ExpectAsync<OperationCanceledException>(() => manager.AutoConnectAsync(failedAttemptCancellation.Token));
        Check(manager.Current is null && backend.Connection is null,
            "a failed final auto attempt cannot swallow concurrent cancellation");
        backend.AfterOpen = null;
        await manager.ConnectAsync(backend.Devices[0]);
        using var closeCancellation = new CancellationTokenSource();
        backend.BeforeDisconnect = () => closeCancellation.Cancel();
        await manager.DisconnectAsync(closeCancellation.Token);
        Check(manager.Current is null && !backend.LastDisconnectToken.CanBeCanceled,
            "cancellation after close begins cannot abandon cleanup");
    }

    private static async Task MismatchAndCloseFailureAsync()
    {
        Func<ProgrammerDevice, ProgrammerConnection>[] mismatches =
        [
            device => new(Guid.Empty, device),
            device => new(Guid.NewGuid(), device with { BackendId = "different" }),
            device => new(Guid.NewGuid(), device with { Index = device.Index + 1 }),
            device => new(Guid.NewGuid(), device with { Identity = "different" }),
            device => new(Guid.NewGuid(), device with { Identity = " " }),
            _ => new(Guid.NewGuid(), null!),
            _ => null!
        ];
        foreach (Func<ProgrammerDevice, ProgrammerConnection> mismatch in mismatches)
        {
            var backend = new FakeBackend("mismatch") { ReturnConnection = mismatch };
            ProgrammerDevice device = Device(backend, 0);
            await using var manager = new ProgrammerManager([backend]);
            await ExpectAsync<IOException>(() => manager.ConnectAsync(device));
            Check(manager.Current is null && backend.Connection is null && backend.DisconnectCount == 1 &&
                !backend.LastDisconnectToken.CanBeCanceled, "invalid returned identity/session is rejected and closed");
            backend.ReturnConnection = null;
            Check((await manager.ConnectAsync(device)).Device == device, "successful mismatch cleanup allows a later connection");
        }

        var inconsistent = new FakeBackend("inconsistent") { ReportDifferentSession = true };
        await using (var manager = new ProgrammerManager([inconsistent]))
        {
            await ExpectAsync<IOException>(() => manager.ConnectAsync(Device(inconsistent, 0)));
            Check(manager.Current is null && inconsistent.DisconnectCount == 1,
                "returned session must match the backend's recorded session");
        }

        var failedCleanup = new FakeBackend("cleanup")
        {
            ReturnConnection = device => new(Guid.NewGuid(), device with { Identity = "wrong" }),
            DisconnectFailures = 1
        };
        await using (var manager = new ProgrammerManager([failedCleanup]))
        {
            ProgrammerDevice device = Device(failedCleanup, 0);
            AggregateException error = await ExpectAsync<AggregateException>(() => manager.ConnectAsync(device));
            Check(error.InnerExceptions.Count == 2 && manager.Current is null && failedCleanup.Connection is not null,
                "failed mismatch cleanup retains ownership and both errors without publishing an invalid session");
            await ExpectAsync<InvalidOperationException>(() => manager.AutoConnectAsync());
            await ExpectAsync<InvalidOperationException>(() => manager.ConnectAsync(device));
            Check(failedCleanup.ConnectCount == 1 && failedCleanup.ScanCount == 0, "failed cleanup blocks automatic and manual replacement");
            await manager.DisconnectAsync();
            Check(manager.Current is null && !failedCleanup.LastDisconnectToken.CanBeCanceled, "explicit cleanup can release quarantined ownership");
        }

        var failedClose = new FakeBackend("close") { DisconnectFailures = 1, ForgetBeforeCloseFailure = true };
        await using (var manager = new ProgrammerManager([failedClose]))
        {
            ProgrammerConnection connection = await manager.ConnectAsync(Device(failedClose, 0));
            await ExpectAsync<IOException>(() => manager.DisconnectAsync());
            Check(manager.Current == connection, "failed close cannot erase a known session even if the adapter clears its property");
            await ExpectAsync<InvalidOperationException>(() => manager.AutoConnectAsync());
            await manager.DisconnectAsync();
            Check(manager.Current is null, "only successful cleanup clears retained session state");
        }

        var incompleteClose = new FakeBackend("incomplete-close") { KeepConnectionOnClose = true };
        await using (var manager = new ProgrammerManager([incompleteClose]))
        {
            ProgrammerConnection connection = await manager.ConnectAsync(Device(incompleteClose, 0));
            await ExpectAsync<IOException>(() => manager.DisconnectAsync());
            Check(manager.Current == connection, "reported close success must actually clear the backend session");
            incompleteClose.KeepConnectionOnClose = false;
            await manager.DisconnectAsync();
        }
    }

    private static async Task DisposalAsync()
    {
        var first = new FakeBackend("a") { DisconnectFailures = 1, DisposeFailures = 1, UseIdentityLease = true };
        var second = new FakeBackend("b") { DisposeFailures = 1 };
        var third = new FakeBackend("c");
        var manager = new ProgrammerManager([third, second, first]);
        ProgrammerDevice device = Device(first, 0);
        ProgrammerConnection connection = await manager.ConnectAsync(device);
        try
        {
            AggregateException errors = await ExpectAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
            Check(errors.InnerExceptions.Count == 3 && first.DisposeCount == 1 && second.DisposeCount == 1 && third.DisposeCount == 1,
                "all adapters are disposed despite close/disposal failures, with aggregate errors");
            Check(manager.Current == connection, "failed disposal retains a session that was not closed");
            CheckLeaseBusy(device.Identity);
            await ExpectAsync<ObjectDisposedException>(() => manager.AutoConnectAsync());
        }
        finally { await manager.DisposeAsync(); }
        Check(manager.Current is null && first.DisposeCount == 2 && second.DisposeCount == 2 && third.DisposeCount == 1 &&
            !first.LastDisconnectToken.CanBeCanceled, "retry disposes failed adapters without redisposing successful ones");
        using (DeviceLease lease = DeviceLease.TryAcquire("identity:" + device.Identity)
            ?? throw new Exception("Disposal retry did not release a fake lease.")) { }
        await manager.DisposeAsync();
        Check(first.DisposeCount == 2, "repeated successful disposal is a no-op");

        var disposeCloses = new FakeBackend("dispose-closes") { DisconnectFailures = 1 };
        var recovered = new ProgrammerManager([disposeCloses]);
        await recovered.ConnectAsync(Device(disposeCloses, 0));
        await ExpectAsync<AggregateException>(() => recovered.DisposeAsync().AsTask());
        Check(recovered.Current is null && disposeCloses.DisposeCount == 1,
            "successful adapter disposal can finish cleanup after disconnect failed");
        await recovered.DisposeAsync();
    }

    private static ProgrammerDevice Device(FakeBackend backend, uint index)
        => new(backend.Id, index, "offline-fake-" + Guid.NewGuid().ToString("N"), "Fake programmer",
            ProgrammerFunctions.Spi, true, "No hardware dependency.");

    private static void CheckLeaseBusy(string identity)
    {
        using DeviceLease? duplicate = DeviceLease.TryAcquire("identity:" + identity.Trim());
        Check(duplicate is null, "an active fake identity lease remains exclusively owned");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Programmer check failed: " + message);
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new Exception("Expected " + typeof(T).Name + ".");
    }

    private sealed class FakeBackend(string id) : IProgrammerBackend, IProgrammerNorIdReader, IProgrammerNorMemoryReader
    {
        private DeviceLease? lease;
        private int inFlight;
        public string Id => id;
        public string DisplayName => "Fake " + id;
        public ProgrammerConnection? Connection { get; private set; }
        public List<ProgrammerDevice> Devices { get; } = [];
        public List<string> Issues { get; } = [];
        public Exception? ScanError { get; set; }
        public bool ScanLeavesOpen { get; set; }
        public bool HasRetainedLease => lease is not null;
        public Exception? ConnectError { get; set; }
        public Func<CancellationToken, Task>? BeforeScan { get; set; }
        public Action? AfterOpen { get; set; }
        public Action? BeforeDisconnect { get; set; }
        public Func<ProgrammerDevice, ProgrammerConnection>? ReturnConnection { get; set; }
        public bool ReportDifferentSession { get; set; }
        public bool UseIdentityLease { get; set; }
        public bool ForgetBeforeCloseFailure { get; set; }
        public bool KeepConnectionOnClose { get; set; }
        public int DisconnectFailures { get; set; }
        public int DisposeFailures { get; set; }
        public int ScanCount { get; private set; }
        public int ConnectCount { get; private set; }
        public int DisconnectCount { get; private set; }
        public int DisposeCount { get; private set; }
        public int IdentificationCount { get; private set; }
        public int MemoryReadCount { get; private set; }
        public byte LastReadClock { get; private set; }
        public bool CanReadNorMemory { get; set; } = true;
        public byte[] IdResponse { get; set; } = [0xEF, 0x40, 0x17];
        public Func<CancellationToken, Task>? BeforeMemoryRead { get; set; }
        public void ChangeSession() => Connection = Connection! with { SessionId = Guid.NewGuid() };
        public bool ConcurrentCallObserved { get; private set; }
        public CancellationToken LastDisconnectToken { get; private set; }

        public async Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                ScanCount++;
                if (BeforeScan is not null) await BeforeScan(token);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (ScanLeavesOpen)
                    lease = DeviceLease.TryAcquire("identity:" + Devices[0].Identity)
                        ?? throw new IOException("Fake scan lease occupied.");
                if (ScanError is not null) throw ScanError;
                return new(Devices, Issues);
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }

        public async Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default)
        {
            Enter();
            try
            {
                ConnectCount++;
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (Connection is not null) throw new InvalidOperationException("Fake is already connected.");
                if (ConnectError is not null) throw ConnectError;
                if (UseIdentityLease)
                    lease = DeviceLease.TryAcquire("identity:" + device.Identity.Trim()) ?? throw new IOException("Fake identity is occupied.");
                ProgrammerConnection result = ReturnConnection is null
                    ? new(Guid.NewGuid(), device) : ReturnConnection(device);
                Connection = ReportDifferentSession && result is not null ? result with { SessionId = Guid.NewGuid() } : result;
                AfterOpen?.Invoke();
                // Intentionally allow cancellation after opening; the manager must clean this up too.
                return result!;
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }

        public async Task DisconnectAsync(CancellationToken token = default)
        {
            Enter();
            try
            {
                DisconnectCount++;
                LastDisconnectToken = token;
                BeforeDisconnect?.Invoke();
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (DisconnectFailures > 0)
                {
                    DisconnectFailures--;
                    if (ForgetBeforeCloseFailure) Connection = null;
                    throw new IOException("Fake close failed.");
                }
                if (!KeepConnectionOnClose) Release();
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }

        public async ValueTask DisposeAsync()
        {
            Enter();
            try
            {
                DisposeCount++;
                await Task.Yield();
                if (DisposeFailures > 0)
                {
                    DisposeFailures--;
                    throw new IOException("Fake disposal failed.");
                }
                Release();
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }

        public Task<string> DiagnoseAsync(CancellationToken token = default)
            => Task.FromResult("Offline fake adapter.");

        public Task<byte[]> ReadJedecIdAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            IdentificationCount++;
            return Task.FromResult(IdResponse.ToArray());
        }

        public async Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7)
        {
            Enter();
            try
            {
                NorReadPlan.BuildPrefix(command, address, length);
                token.ThrowIfCancellationRequested();
                MemoryReadCount++;
                LastReadClock = clock;
                if (BeforeMemoryRead is not null) await BeforeMemoryRead(token);
                return Enumerable.Range(0, length).Select(i => (byte)(address + i)).ToArray();
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }

        private void Enter()
        {
            if (Interlocked.Increment(ref inFlight) > 1) ConcurrentCallObserved = true;
        }

        private void Release()
        {
            lease?.Dispose();
            lease = null;
            Connection = null;
        }
    }
}
