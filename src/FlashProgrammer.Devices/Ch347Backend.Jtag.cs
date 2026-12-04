using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerJtagDebugger
{
    public bool CanDebugJtag => device.CanDebugJtag;
    public JtagTapState? JtagState => device.JtagState;

    public Task<byte> ConfigureJtagAsync(byte clock = 0, CancellationToken token = default)
        => WithJtagConnection(id => device.ConfigureJtagAsync(id, clock, token), token);

    public Task ResetJtagAsync(bool pulseTrst = false, CancellationToken token = default)
        => WithJtagConnection(id => device.ResetJtagAsync(id, pulseTrst, token), token);

    public Task MoveJtagStateAsync(JtagTapState state, CancellationToken token = default)
        => WithJtagConnection(id => device.MoveJtagStateAsync(id, state, token), token);

    public Task<JtagChainDevice[]> ScanJtagChainAsync(int maximumDevices = 16, CancellationToken token = default)
        => WithJtagConnection(id => device.ScanJtagChainAsync(id, maximumDevices, token), token);

    public Task<byte[]> ShiftJtagAsync(JtagRegister register, byte[] output, int bitLength,
        JtagTapState endState = JtagTapState.RunTestIdle, CancellationToken token = default)
        => WithJtagConnection(id => device.ShiftJtagAsync(id, register, output, bitLength, endState, token), token);

    public Task RunJtagIdleAsync(int cycles, CancellationToken token = default)
        => WithJtagConnection(id => device.RunJtagIdleAsync(id, cycles, token), token);

    private async Task<T> WithJtagConnection<T>(Func<Guid, Task<T>> operation, CancellationToken token)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            return await operation(session.SessionId).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }

    private async Task WithJtagConnection(Func<Guid, Task> operation, CancellationToken token)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection
                ?? throw new InvalidOperationException("CH347 is not connected.");
            await operation(session.SessionId).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }
}
