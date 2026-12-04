using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerGpioInterruptDebugger, IProgrammerGpioPinMap
{
    public bool CanWatchGpioInterrupts => device.CanWatchGpioInterrupts;
    public IReadOnlyList<GpioPinDescription> GpioPins => device.Connection is { } session
        ? Ch347GpioPinMap.Pins(session.Device.ChipType) : Array.Empty<GpioPinDescription>();

    public async Task<IGpioInterruptSubscription> StartGpioInterruptsAsync(GpioInterruptSettings settings,
        CancellationToken token = default)
    {
        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Ch347ConnectionSession session = device.Connection ?? throw new InvalidOperationException("CH347 is not connected.");
            return await device.StartGpioInterruptsAsync(session.SessionId, settings, token).ConfigureAwait(false);
        }
        finally { lifecycleGate.Release(); }
    }
}
