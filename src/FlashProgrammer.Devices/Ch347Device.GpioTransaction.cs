using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Device
{
    public Task<T> ExecuteGpioTransactionAsync<T>(Guid sessionId,
        Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return SerializedAsync(() =>
        {
            OpenLease lease = ValidateActiveSession(sessionId, DeviceFunctions.Gpio, token);
            uint index = lease.Session!.Device.Index;
            if (!HasGpioDebugExports(Volatile.Read(ref _connectionLibraryDiagnostics), lease.Session.Device.ChipType))
                throw new EntryPointNotFoundException("The loaded CH347 DLL lacks GPIO get/set exports.");
            using var view = new LockedGpioView(
                () =>
                {
                    if (!Ch347Native.GpioGet(index, out byte direction, out byte data)) throw NativeFailure("CH347GPIO_Get", index);
                    return new GpioState(direction, data);
                },
                (enable, direction, data) =>
                {
                    ValidateGpioPinChange(lease, enable);
                    if (!Ch347Native.GpioSet(index, enable, direction, data)) throw NativeFailure("CH347GPIO_Set", index);
                });
            // SerializedAsync runs on a worker and retains NativeGate through all asynchronous caller cleanup.
            return operation(view, token).GetAwaiter().GetResult();
        }, token);
    }

    private sealed class LockedGpioView(Func<GpioState> read, Action<byte, byte, byte> write) : IProgrammerGpioDebugger, IDisposable
    {
        private readonly object gate = new();
        private bool active = true;
        public bool CanDebugGpio { get { lock (gate) return active; } }

        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            lock (gate)
            {
                if (!active) throw new ObjectDisposedException(nameof(LockedGpioView));
                token.ThrowIfCancellationRequested();
                return Task.FromResult(read());
            }
        }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            lock (gate)
            {
                if (!active) throw new ObjectDisposedException(nameof(LockedGpioView));
                token.ThrowIfCancellationRequested();
                write(enableMask, outputMask, dataMask);
                return Task.CompletedTask;
            }
        }
        public void Dispose() { lock (gate) active = false; }
    }
}
