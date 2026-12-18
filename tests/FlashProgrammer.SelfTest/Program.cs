using System.Diagnostics;
using FlashProgrammer.SelfTest;

try
{
    if (args is ["--catalog"])
    {
        CatalogChecks.Run(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        return 0;
    }
    if (args is ["--detection"])
    {
        DeviceChecks.Run();
        await DebugInterfaceChecks.RunAsync();
        await DetectionChecks.RunAsync();
        Console.WriteLine("DETECTION AND SPI CONFIGURATION CHECKS PASSED");
        return 0;
    }
    if (args is ["--avr-enable"])
    {
        await AvrEnableChecks.RunAsync();
        Console.WriteLine("AVR ENABLE CHECKS PASSED");
        return 0;
    }
    if (args is ["--avr-legacy-registers"])
    {
        await AvrLegacyRegisterChecks.RunAsync();
        return 0;
    }
    if (args is ["--xtx-review-status"])
    {
        await XtxReviewStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--pending-serial-status"])
    {
        await PendingSerialStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--gigadevice-lf256-status"])
    {
        await GigaDeviceLf256StatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--gigadevice-vq64-status"])
    {
        await GigaDeviceVq64StatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--gigadevice-unresolved-status"])
    {
        await GigaDeviceUnresolvedStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--atmel-pending-status"])
    {
        await AtmelPendingStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--macronix-status"])
    {
        await MacronixStatusChecks.RunAsync();
        Console.WriteLine("MACRONIX STATUS CHECKS PASSED");
        return 0;
    }
    if (args is ["--winbond-status"])
    {
        await WinbondStatusChecks.RunAsync();
        Console.WriteLine("WINBOND STATUS CHECKS PASSED");
        return 0;
    }
    if (args is ["--xtx-status"])
    {
        await XtxStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--gigadevice-vq-status"])
    {
        await GigaDeviceVqStatusChecks.RunAsync();
        Console.WriteLine("GIGADEVICE VQ STATUS CHECKS PASSED");
        return 0;
    }
    if (args is ["--micron-status"])
    {
        await MicronStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--zbit-status"])
    {
        await ZbitStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--byte-status"])
    {
        await ByteStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--fudan-wide-status"])
    {
        await FudanWideStatusChecks.RunAsync();
        return 0;
    }
    if (args is ["--lease-child", var key]) return await LeaseProcessChecks.RunChildAsync(key);
    if (args is ["--hardware-session", var directory, var seconds])
        return await HardwareSessionChecks.RunAsync(directory, int.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
    if (args is ["--nor-smoke", var smokeDirectory])
        return await HardwareNorSmokeChecks.RunAsync(smokeDirectory);
    if (args is ["--nor-read-benchmark"])
        return await HardwareNorReadBenchmark.RunAsync();
    if (args is ["--nor-qualification", var qualificationDirectory])
        return await HardwareNorQualificationChecks.RunAsync(qualificationDirectory);
    if (args is ["--nor-qualification-full", var fullQualificationDirectory])
        return await HardwareNorQualificationChecks.RunAsync(fullQualificationDirectory, extended: true);
    if (args is ["--i2c-eeprom-read"])
    {
        await I2cEepromReadChecks.RunAsync();
        Console.WriteLine("EEPROM READ CHECKS PASSED");
        return 0;
    }
    if (args is ["--i2c-direct-address"])
    {
        await I2cDirectAddressChecks.RunAsync();
        Console.WriteLine("I2C DIRECT-ADDRESS CHECKS PASSED");
        return 0;
    }
    if (args is ["--i2c-spd"])
    {
        await I2cSpdChecks.RunAsync();
        Console.WriteLine("I2C SPD CHECKS PASSED");
        return 0;
    }
    if (args is ["--i2c-eeprom"])
    {
        await I2cEepromReadChecks.RunAsync();
        await I2cEepromProgramChecks.RunAsync();
        Console.WriteLine("EEPROM OFFLINE CHECKS PASSED — fake I2C only, no hardware accessed.");
        return 0;
    }
    if (args is ["--spi-nand"])
    {
        await SpiNandReadChecks.RunAsync();
        await SpiNandProgramChecks.RunAsync();
        await SpiNandRawProgramChecks.RunAsync();
        Console.WriteLine("SPI NAND OFFLINE CHECKS PASSED — fake SPI only, no hardware accessed.");
        return 0;
    }
    if (args is ["--jtag"])
    {
        await JtagChecks.RunAsync();
        Console.WriteLine("JTAG OFFLINE CHECKS PASSED — fake TAP only, no hardware accessed.");
        return 0;
    }
    if (args is ["--nor"])
    {
        CatalogChecks.Run(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        await NorProgramChecks.RunAsync();
        await NorAdvancedChecks.RunAsync();
        Console.WriteLine("NOR OFFLINE CHECKS PASSED — fake SPI only, no hardware accessed.");
        return 0;
    }
    if (args is ["--peripherals"])
    {
        await PeripheralChecks.RunAsync();
        Console.WriteLine("PERIPHERAL OFFLINE CHECKS PASSED — fake SPI/I2C/GPIO only, no hardware accessed.");
        return 0;
    }
    if (args is ["--serial-eeprom"])
    {
        CatalogChecks.Run(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        await SerialEepromChecks.RunAsync();
        Console.WriteLine("SERIAL EEPROM OFFLINE CHECKS PASSED — fake SPI/GPIO only, no hardware accessed.");
        return 0;
    }
    if (args.Length != 0) throw new ArgumentException("Unknown self-test arguments.");
    CatalogChecks.Run(Path.Combine(AppContext.BaseDirectory, "chips.json"));
    DeviceChecks.Run();
    await DebugInterfaceChecks.RunAsync();
    await DetectionChecks.RunAsync();
    await JtagChecks.RunAsync();
    await PeripheralChecks.RunAsync();
    Ch347AdapterChecks.Run();
    Ch341AdapterChecks.Run();
    await ProgrammerChecks.RunAsync();
    await NorReadChecks.RunAsync();
    await NorProgramChecks.RunAsync();
    await NorAdvancedChecks.RunAsync();
    await I2cEepromReadChecks.RunAsync();
    await I2cEepromProgramChecks.RunAsync();
    await SerialEepromChecks.RunAsync();
    await SpiNandReadChecks.RunAsync();
    await SpiNandProgramChecks.RunAsync();
    await SpiNandRawProgramChecks.RunAsync();
    await LeaseProcessChecks.RunAsync();
    await DocumentChecks.RunAsync();
    await IntelHexChecks.RunAsync();
    if (Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(module =>
        module.ModuleName?.StartsWith("CH347DLL", StringComparison.OrdinalIgnoreCase) == true ||
        module.ModuleName?.StartsWith("CH341DLL", StringComparison.OrdinalIgnoreCase) == true ||
        StringComparer.OrdinalIgnoreCase.Equals(module.ModuleName, "CH341DLLA64.DLL")))
        throw new InvalidOperationException("The offline suite loaded a vendor DLL.");
    Console.WriteLine("ALL OFFLINE CHECKS PASSED — no vendor DLL loaded, no hardware accessed.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}
