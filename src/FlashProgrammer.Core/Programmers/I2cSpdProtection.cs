using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public static class I2cSpdProtection
{
    public static async Task ClearAsync(ChipEntry chip, bool adapterVoltageConfirmed, IProgrammerI2cDebugger bus,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(chip); ArgumentNullException.ThrowIfNull(bus);
        if (chip.Bus != "I2C_SPD" || chip.I2cOptions?.Protection != "spd-reversible" ||
            chip.Model is not ("AT34C02" or "AT34C04" or "M34E02" or "M34E04"))
            throw new NotSupportedException("Reversible SPD protection is not configured for this chip.");
        if (!adapterVoltageConfirmed) throw new InvalidOperationException("The external SPD adapter voltage must be confirmed.");
        if (!bus.CanDebugI2c) throw new NotSupportedException("I2C transfers are unavailable.");
        token.ThrowIfCancellationRequested();
        // NeoProgrammer 0x445BB0 uses the 8-bit address 0x66 with two FF bytes.
        await bus.WriteI2cAsync(0x33, [0xFF, 0xFF], I2cSpeed.KHz100, token).ConfigureAwait(false);
        await Task.Delay(10, token).ConfigureAwait(false);
    }
}
