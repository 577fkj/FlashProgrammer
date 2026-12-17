using System.Runtime.ExceptionServices;

namespace FlashProgrammer.Core.Programmers;

internal static class I2cEepromPageSelection
{
    public static async Task<long> ExecuteAsync(string? strategy, IProgrammerI2cDebugger bus, I2cSpeed speed,
        Func<Task<long>> operation)
    {
        if (strategy is null) return await operation().ConfigureAwait(false);
        long result = 0;
        Exception? failure = null;
        try { result = await operation().ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try
        {
            // SPA0 selects the lower window on every attached SPD device; both data bytes are ignored.
            await bus.WriteI2cAsync(0x36, [0, 0], speed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = failure is null ? error : failure is OperationCanceledException cancellation
                ? new OperationCanceledException(cancellation.Message, new AggregateException(cancellation, error), cancellation.CancellationToken)
                : new AggregateException(failure, error);
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }
}
