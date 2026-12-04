namespace FlashProgrammer.Core.Programmers;

public enum JtagRegister { Ir, Dr }

public enum JtagTapState
{
    TestLogicReset, RunTestIdle, SelectDrScan, CaptureDr, ShiftDr, Exit1Dr, PauseDr, Exit2Dr, UpdateDr,
    SelectIrScan, CaptureIr, ShiftIr, Exit1Ir, PauseIr, Exit2Ir, UpdateIr
}

/// <summary>Chain order starts at TDO; a null ID denotes a one-bit BYPASS register.</summary>
public sealed record JtagChainDevice(int Position, uint? IdCode);

public interface IProgrammerJtagDebugger
{
    bool CanDebugJtag { get; }
    JtagTapState? JtagState { get; }
    Task<byte> ConfigureJtagAsync(byte clock = 0, CancellationToken token = default);
    Task ResetJtagAsync(bool pulseTrst = false, CancellationToken token = default);
    Task MoveJtagStateAsync(JtagTapState state, CancellationToken token = default);
    Task<JtagChainDevice[]> ScanJtagChainAsync(int maximumDevices = 16, CancellationToken token = default);
    /// <summary>Exactly bitLength clocks, bit 0 first; both buffers contain ceil(bitLength/8) packed bytes.</summary>
    Task<byte[]> ShiftJtagAsync(JtagRegister register, byte[] output, int bitLength,
        JtagTapState endState = JtagTapState.RunTestIdle, CancellationToken token = default);
    Task RunJtagIdleAsync(int cycles, CancellationToken token = default);
}
