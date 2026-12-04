using System.Runtime.InteropServices;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Device
{
    public bool CanWatchGpioInterrupts => CanUseBus(DeviceFunctions.Gpio, HasGpioInterruptExports);

    public Task<IGpioInterruptSubscription> StartGpioInterruptsAsync(Guid sessionId, GpioInterruptSettings settings,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        byte mask = settings.PinMask;
        return SerializedAsync<IGpioInterruptSubscription>(() =>
        {
            OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Gpio, token);
            uint index = lease.Session!.Device.Index;
            ValidateGpioPinChange(lease, mask);
            if (!HasGpioInterruptExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session.Device.ChipType))
                throw new EntryPointNotFoundException("The loaded CH347 DLL lacks GPIO interrupt registration support.");
            if (lease.GpioInterrupt is not null) throw new InvalidOperationException("Stop the current GPIO interrupt subscription first.");
            var registration = new GpioInterruptRegistration(this, sessionId, index, mask);
            // Retain the callback before native registration, including a partially failed registration.
            lease.GpioInterrupt = registration;
            try
            {
                if (!Ch347Native.SetInterruptRoutine(index, settings.Int0?.Pin ?? 0xFF, (byte?)settings.Int0?.Edge ?? 3,
                    settings.Int1?.Pin ?? 0xFF, (byte?)settings.Int1?.Edge ?? 3, registration.Callback))
                    throw NativeFailure("CH347SetIntRoutine", index);
                token.ThrowIfCancellationRequested();
                registration.Cancellation = token.UnsafeRegister(static state => ((GpioInterruptRegistration)state!).RequestStop(), registration);
                return registration;
            }
            catch (Exception error)
            {
                try { StopGpioInterruptCore(lease); }
                catch (Exception cleanupError) { throw new AggregateException("GPIO interrupt registration and cleanup failed; ownership retained.", error, cleanupError); }
                throw;
            }
        }, token);
    }

    private Task StopGpioInterruptAsync(GpioInterruptRegistration registration)
        => SerializedAsync(() =>
        {
            if (Leases.TryGetValue(registration.Index, out OpenLease? lease) && ReferenceEquals(lease.Owner, this) &&
                lease.Session?.SessionId == registration.SessionId && ReferenceEquals(lease.GpioInterrupt, registration))
                StopGpioInterruptCore(lease);
            return 0;
        }, CancellationToken.None);

    private static void StopGpioInterruptCore(OpenLease lease)
    {
        if (lease.GpioInterrupt is not { } registration) return;
        registration.Unregister(() => Ch347Native.SetInterruptRoutine(registration.Index, 0xFF, 0xFF, 0xFF, 0xFF, null));
        lease.GpioInterrupt = null;
    }

    private static bool HasGpioInterruptExports(Ch347LibraryDiagnostics? diagnostics, byte chipType)
        => HasGpioDebugExports(diagnostics, chipType) && HasExport(diagnostics, "CH347SetIntRoutine");

    private static void ValidateInterruptBusConflict(OpenLease lease, DeviceFunctions function)
    {
        if (lease.GpioInterrupt is { } registration &&
            (registration.PinMask & Ch347GpioPinMap.BusMask(lease.Session!.Device.ChipType, function)) != 0)
            throw new InvalidOperationException($"Stop GPIO interrupts before using the overlapping {function} pins.");
    }

    private static void ValidateGpioPinChange(OpenLease lease, byte enableMask)
    {
        if (lease.GpioInterrupt is { } registration && (registration.PinMask & enableMask) != 0)
            throw new InvalidOperationException("Stop GPIO interrupts before changing the selected pins.");
        if (lease.JtagController is not null &&
            (enableMask & Ch347GpioPinMap.BusMask(lease.Session!.Device.ChipType, DeviceFunctions.Jtag)) != 0)
            throw new InvalidOperationException("The selected GPIO pins are in use by the configured JTAG interface.");
    }

    private sealed class GpioInterruptRegistration : IGpioInterruptSubscription
    {
        private readonly Ch347Device owner;
        private readonly GpioInterruptBuffer buffer;
        public Guid SessionId { get; }
        public uint Index { get; }
        public byte PinMask { get; }
        public long DroppedEvents => buffer.DroppedEvents;
        public Ch347Native.GpioInterruptCallback Callback { get; }
        public CancellationTokenRegistration Cancellation;

        public GpioInterruptRegistration(Ch347Device owner, Guid sessionId, uint index, byte pinMask)
        {
            this.owner = owner;
            SessionId = sessionId;
            Index = index;
            PinMask = pinMask;
            buffer = new GpioInterruptBuffer(sessionId);
            Callback = OnInterrupt;
        }

        private void OnInterrupt(nint status)
        {
            // Never call user code or take NativeGate on the DLL's worker thread.
            try
            {
                byte[] raw = new byte[8];
                Marshal.Copy(status, raw, 0, raw.Length);
                buffer.Publish(raw);
            }
            catch (Exception error) { buffer.Complete(error); RequestStop(); }
        }

        public IAsyncEnumerable<GpioInterruptEvent> ReadEventsAsync(CancellationToken token = default)
            => buffer.ReadEventsAsync(token);

        public ValueTask DisposeAsync() => new(owner.StopGpioInterruptAsync(this));

        public void Unregister(Func<bool> unregister)
        {
            // SetIntRoutine(NULL) waits for its previous worker to exit; retain this delegate on failure.
            if (!unregister()) throw NativeFailure("CH347SetIntRoutine(unregister)", Index);
            Cancellation.Dispose();
            buffer.Complete();
        }

        public void RequestStop() => _ = StopAfterCancellationAsync();
        private async Task StopAfterCancellationAsync()
        {
            try { await owner.StopGpioInterruptAsync(this).ConfigureAwait(false); }
            catch (Exception error) { buffer.Complete(error); }
        }
    }
}
