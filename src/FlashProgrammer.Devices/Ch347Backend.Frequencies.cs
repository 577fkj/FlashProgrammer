using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

public sealed partial class Ch347Backend : IProgrammerFrequencies
{
    private static readonly IReadOnlyList<ProgrammerFrequency> I2cClocks = Array.AsReadOnly<ProgrammerFrequency>(
        [new(750_000, 3), new(400_000, 2), new(100_000, 1), new(20_000, 0)]);
    private static readonly IReadOnlyList<ProgrammerFrequency> SpiClocks = Array.AsReadOnly(
        Enumerable.Range(0, 8).Select(index => new ProgrammerFrequency(60_000_000 >> index, (byte)index)).ToArray());

    public IReadOnlyList<ProgrammerFrequency> I2cFrequencies => CanDebugI2c ? I2cClocks : [];
    public IReadOnlyList<ProgrammerFrequency> SpiFrequencies => CanDebugSpi ? SpiClocks : [];
}
