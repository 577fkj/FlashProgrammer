using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

/// <summary>Accessed only under NativeGate; the vendor DLL keeps process-wide SPI configuration.</summary>
internal sealed class SpiConfigurationCache
{
    private (uint Index, SpiDebugSettings Settings)? current;

    public void Apply(uint index, SpiDebugSettings settings, Action configure)
    {
        if (current is { } cached && cached.Index == index && cached.Settings == settings) return;
        current = null;
        configure();
        current = (index, settings);
    }

    public void Invalidate() => current = null;
}
