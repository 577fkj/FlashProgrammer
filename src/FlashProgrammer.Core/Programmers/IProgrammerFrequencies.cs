namespace FlashProgrammer.Core.Programmers;

public sealed record ProgrammerFrequency(int Hertz, byte Selector);

public interface IProgrammerFrequencies
{
    IReadOnlyList<ProgrammerFrequency> I2cFrequencies { get; }
    IReadOnlyList<ProgrammerFrequency> SpiFrequencies { get; }
}
