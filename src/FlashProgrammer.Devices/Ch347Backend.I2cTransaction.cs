using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerI2cTransactionDebugger
{
    public bool CanDebugI2cTransactions => device.CanDebugI2c;

    public async Task<I2cTransactionResult> ExecuteI2cTransactionAsync(byte address, byte[] output, int inputLength,
        I2cReadBoundary boundary = I2cReadBoundary.RepeatedStart, I2cSpeed speed = I2cSpeed.KHz100,
        CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.ExecuteI2cTransactionAsync(session.SessionId, address, output, inputLength, boundary, speed, token)
                .ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }
}
