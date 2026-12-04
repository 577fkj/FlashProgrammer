using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerControllerDetector, IProgrammerControllerAccess
{
    public bool CanAccessAvr => device.CanDebugSpi;
    public bool CanAccessMcu => device.CanDebugGpio;

    public async Task<T> ExecuteAvrAsync<T>(byte clock, Func<AvrIspSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ExecuteAvrAsync(session.SessionId, clock, operation, token).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task<T> ExecuteMcuAsync<T>(Func<N76IcpSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            MicrowirePins pins = McuPins(session);
            T result = default!;
            await ControllerDetection.DetectGpioAsync(false, pins, new McuGpio(device, session.SessionId), token,
                async (wire, cancellation) => { result = await operation(wire, cancellation).ConfigureAwait(false); }).ConfigureAwait(false);
            return result;
        }
        finally { lifecycleGate.Release(); }
    }

    private static MicrowirePins McuPins(Ch347ConnectionSession session) => session.Device.ChipType switch
    {
        1 => new(2, 0, 1, 3),
        2 => new(3, 4, 6, 5),
        _ => throw new NotSupportedException("The programmer has no fixed N76E pin mapping.")
    };
    public async Task<byte[]> DetectAvrAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.DetectAvrAsync(session.SessionId, token).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task<byte[]> DetectMcuAsync(CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            MicrowirePins pins = McuPins(session);
            return await ControllerDetection.DetectGpioAsync(false, pins, new McuGpio(device, session.SessionId), token).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    private sealed class McuGpio(Ch347Device device, Guid session) : IProgrammerGpioTransaction
    {
        public bool CanTransactGpio => device.CanDebugGpio;
        public Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation,
            CancellationToken token = default) => device.ExecuteGpioTransactionAsync(session, operation, token);
    }
}
