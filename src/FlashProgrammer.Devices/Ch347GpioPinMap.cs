using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.Devices;

/// <summary>Package pin numbers from CH347 Datasheet v1.3, sections 4.2 and 4.3; not board header numbers.</summary>
public static class Ch347GpioPinMap
{
    private static readonly IReadOnlyList<GpioPinDescription> T = Array.AsReadOnly(new GpioPinDescription[]
    {
        new(0, 6, "CTS0 / SCK / TCK"), new(1, 7, "RTS0 / MISO / TDO"),
        new(2, 5, "DSR0 / SCS0 / TMS"), new(3, 11, "RI0 / SCL"),
        new(4, 15, "DCD0 / ACT"), new(5, 9, "DTR0 / TNOW0 / SCS1 / TRST"),
        new(6, 2, "CTS1 / MODE0"), new(7, 13, "RTS1 / MODE1")
    });
    private static readonly IReadOnlyList<GpioPinDescription> F = Array.AsReadOnly(new GpioPinDescription[]
    {
        new(0, 17, "CTS0"), new(1, 18, "RTS0"), new(2, 10, "DTR1 / TNOW1"),
        new(3, 9, "TRST"), new(4, 23, "TCK / SWDCLK"), new(5, 24, "TDO"),
        new(6, 25, "TDI"), new(7, 26, "TMS / SWDIO")
    });

    public static IReadOnlyList<GpioPinDescription> Pins(byte chipType) => chipType switch
    {
        1 => T, 2 => F, _ => Array.Empty<GpioPinDescription>()
    };

    public static byte BusMask(byte chipType, DeviceFunctions function) => (chipType, function) switch
    {
        (1, DeviceFunctions.Spi) => 0x27,
        (1, DeviceFunctions.I2c) => 0x08,
        (1, DeviceFunctions.Jtag) => 0x27,
        (2, DeviceFunctions.Jtag) => 0xF8,
        _ => 0
    };
}
