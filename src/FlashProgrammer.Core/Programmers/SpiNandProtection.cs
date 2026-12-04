namespace FlashProgrammer.Core.Programmers;

public enum SpiNandProtectionMode { None, All }

public sealed record SpiNandProtectionState(byte Protection, byte Configuration, byte Status)
{
    public bool IsUnprotected => (Protection & 0x78) == 0;
    public bool IsAllProtected => (Protection & 0x60) == 0x60 || (Protection & 0x70) == 0x50;
    public bool CanChange => (Protection & 0x83) == 0 && Configuration == 0x18 && (Status & 1) == 0;
}

/// <summary>W25N01GV Rev L §§7.1, 7.4, 8.2.4: volatile BP only; no OTP/SRP/WP-E changes.</summary>
public static class SpiNandProtection
{
    public static async Task<SpiNandProtectionState> ReadAsync(SpiNandReadProfile profile,
        IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        var bus = new SpiNandDiagnosticBus(profile, spi);
        await bus.CheckIdAsync(token).ConfigureAwait(false);
        byte status = await bus.WaitReadyAsync(token).ConfigureAwait(false);
        byte protection = await bus.FeatureAsync(0xA0, token).ConfigureAwait(false);
        byte config = await bus.FeatureAsync(0xB0, token).ConfigureAwait(false);
        return new(protection, config, status);
    }

    public static async Task<SpiNandProtectionState> SetAsync(SpiNandProgramProfile profile,
        SpiNandProtectionMode mode, byte expectedProtection, bool confirmed,
        IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!confirmed) throw new InvalidOperationException("Confirm the exact NAND volatile BP protection change.");
        var bus = new SpiNandDiagnosticBus(profile.ReadProfile, spi);
        SpiNandProtectionState before = await ReadAsync(profile.ReadProfile, spi, token).ConfigureAwait(false);
        if (before.Protection != expectedProtection) throw new InvalidOperationException("NAND A0 changed since the displayed protection state; read it again.");
        if (!before.CanChange) throw new NotSupportedException("NAND SRP/WP-E, OTP/lock or configuration state does not permit this BP-only operation.");
        byte wanted = (byte)((before.Protection & ~0x78) | (mode == SpiNandProtectionMode.All ? 0x78 : 0));
        if (wanted == before.Protection) return before;
        // WREN applies to program/erase/BBM, not volatile Write Status (§§8.2.4–8.2.5).
        await bus.SetFeatureAsync(0xA0, wanted, token).ConfigureAwait(false);
        SpiNandProtectionState after = await ReadAsync(profile.ReadProfile, spi, token).ConfigureAwait(false);
        if (after.Protection != wanted || after.Configuration != before.Configuration)
            throw new IOException("NAND BP write readback did not match, or configuration changed.");
        return after;
    }
}
