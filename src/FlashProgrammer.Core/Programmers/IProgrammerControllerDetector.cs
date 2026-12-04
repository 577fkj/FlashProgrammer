namespace FlashProgrammer.Core.Programmers;

public interface IProgrammerControllerDetector
{
    Task<byte[]> DetectAvrAsync(CancellationToken token = default);
    Task<byte[]> DetectMcuAsync(CancellationToken token = default);
}
