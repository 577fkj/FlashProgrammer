namespace FlashProgrammer.Core.Programmers;

/// <summary>Holds one connection and native bus lock for the entire operation, including caller cleanup.</summary>
public interface IProgrammerGpioTransaction
{
    bool CanTransactGpio { get; }
    Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation,
        CancellationToken token = default);
}
