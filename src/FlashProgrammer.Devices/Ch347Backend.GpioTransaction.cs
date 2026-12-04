using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerGpioTransaction
{
    public bool CanTransactGpio => device.CanDebugGpio;

    public async Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ExecuteGpioTransactionAsync(session.SessionId, operation, token).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }
}
