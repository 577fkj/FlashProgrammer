namespace FlashProgrammer.Core.Programmers;

public sealed record AvrIspSession(byte[] Signature, Func<byte[], CancellationToken, Task<byte[]>> Transfer);
public sealed record N76IcpSession(byte[] Signature, Func<byte[], CancellationToken, Task> Send,
    Func<CancellationToken, Task<byte>> Read, Func<CancellationToken, Task> Restart);

public interface IProgrammerControllerAccess
{
    bool CanAccessAvr { get; }
    bool CanAccessMcu { get; }
    Task<T> ExecuteAvrAsync<T>(byte clock, Func<AvrIspSession, CancellationToken, Task<T>> operation, CancellationToken token = default);
    Task<T> ExecuteMcuAsync<T>(Func<N76IcpSession, CancellationToken, Task<T>> operation, CancellationToken token = default);
}
